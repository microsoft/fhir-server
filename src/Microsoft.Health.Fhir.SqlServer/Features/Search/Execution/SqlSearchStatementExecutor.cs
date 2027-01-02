// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

internal sealed class SqlSearchStatementExecutor(ISqlRetryService retry, ILogger<SqlSearchStatementExecutor> logger) : ISearchStatementExecutor
{
    /// <inheritdoc/>
    public async Task<T> ExecuteAsync<T>(
        Func<PhysicalShape, SearchStatement> compile,
        Func<DbDataReader, ResultShape, CancellationToken, Task<T>> read,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<SqlException, bool> shouldNotRetry = null)
    {
        T result = default;
        await retry.ExecuteSql(
            async (connection, token, previous) =>
            {
                var statement = compile(previous?.Number == 8623 ? PhysicalShape.KeyJoin : PhysicalShape.SemiJoin);
                using var command = connection.CreateCommand();
#pragma warning disable CA2100 // SearchSqlEmitter binds request values as parameters, not SQL fragments.
                command.CommandText = statement.Text;
#pragma warning restore CA2100
                command.CommandTimeout = (int)timeout.TotalSeconds;
                foreach (var parameter in statement.Parameters)
                {
                    command.Parameters.Add(((ICloneable)parameter).Clone());
                }

                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
                result = await read(reader, statement.Result, token);
                await reader.NextResultAsync(token);
            },
            logger,
            cancellationToken,
            true,
            shouldNotRetry: shouldNotRetry);
        return result;
    }
}
