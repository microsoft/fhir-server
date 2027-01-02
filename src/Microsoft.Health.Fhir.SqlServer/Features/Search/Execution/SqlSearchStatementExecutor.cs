// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

internal sealed class SqlSearchStatementExecutor(ISqlRetryService retry, ILogger<SqlSearchStatementExecutor> logger) : ISearchStatementExecutor
{
    private readonly QueryStoreDiagnostics _diagnostics = new(retry, logger);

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
                var statement = compile(previous?.Number == SqlErrorCodes.QueryProcessorNoQueryPlan ? PhysicalShape.KeyJoin : PhysicalShape.SemiJoin);
                using var command = connection.CreateCommand();
                command.CommandTimeout = (int)timeout.TotalSeconds;
                command.CommandType = statement.CommandType;
#pragma warning disable CA2100 // SearchSqlEmitter binds request values as parameters, not SQL fragments.
                command.CommandText = statement.Text;
#pragma warning restore CA2100
                foreach (var parameter in statement.Parameters)
                {
                    command.Parameters.Add(((ICloneable)parameter).Clone());
                }

                if (statement.ShapeHash != null)
                {
                    EnableTimeAndIoMessageLogging(command, connection);
                    UseCustomQuery(command, connection, statement);
                }

                SearchCommandLog.Write(command, retry, logger);
                var started = DateTime.UtcNow;
                var stopwatch = Stopwatch.StartNew();
                try
                {
                    await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
                    result = await read(reader, statement.Result, token);

                    // Advancing past the last result set delivers the informational messages.
                    await reader.NextResultAsync(token);
                }
                catch (SqlException exception)
                {
                    var id = Guid.NewGuid().ToString();
                    await retry.TryLogEvent($"Search-{id}", "Error", command.CommandText, started, token);
                    await retry.TryLogEvent($"Search-{id}", "Error", exception.ToString(), started, token);
                    throw;
                }
                finally
                {
                    _diagnostics.ReportIfLongRunning(command.CommandText, command.CommandType == CommandType.StoredProcedure, stopwatch.ElapsedMilliseconds);
                }
            },
            logger,
            cancellationToken,
            true,
            shouldNotRetry: shouldNotRetry);
        return result;
    }

    private void UseCustomQuery(SqlCommand command, SqlConnection connection, SearchStatement statement)
    {
        var hash = CustomQueries.HashVersion + statement.ShapeHash;
        logger.LogInformation("SQL Search Service query hash: {QueryHash}", hash);
        logger.LogInformation("Query.SearchParamIds={SearchParamIds}", string.Join(",", statement.SearchParamIds));
        var procedure = CustomQueries.CheckQueryHash(connection, hash, logger);
        if (string.IsNullOrEmpty(procedure))
        {
            return;
        }

        logger.LogInformation("SQL Search Service, custom Query identified by hash {QueryHash}, {CustomQuery}", hash, procedure);
#pragma warning disable CA2100 // The name comes from sys.objects.
        command.CommandText = procedure;
#pragma warning restore CA2100
        command.CommandType = CommandType.StoredProcedure;
    }

    [Conditional("DEBUG")]
    private void EnableTimeAndIoMessageLogging(SqlCommand command, SqlConnection connection)
    {
#pragma warning disable CA2100 // A constant prefix is added to the emitted statement.
        command.CommandText = "SET STATISTICS IO ON;\nSET STATISTICS TIME ON;\n\n" + command.CommandText;
#pragma warning restore CA2100
        connection.InfoMessage += (sender, args) => logger.LogInformation("SQL message: {Message}", args.Message);
    }
}
