// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

namespace Microsoft.Health.Fhir.Tests.Integration.Persistence
{
    /// <summary>
    /// Runs search statements and remembers the last compiled one, so a test can name a custom query after it.
    /// </summary>
    internal sealed class RecordingSearchStatementExecutor(ISearchStatementExecutor inner) : ISearchStatementExecutor
    {
        /// <summary>Gets the most recent statement the search compiled. Stored procedure calls are not recorded.</summary>
        internal SearchStatement MostRecentStatement { get; private set; }

        internal PhysicalShape? ForcedShape { get; set; }

        /// <summary>Gets the hash in the name of the custom query procedure that replaces the most recent statement.</summary>
        internal string MostRecentSqlHash => CustomQueries.HashVersion + MostRecentStatement.ShapeHash;

        /// <inheritdoc/>
        public Task<T> ExecuteAsync<T>(
            Func<PhysicalShape, SearchStatement> compile,
            Func<DbDataReader, ResultShape, CancellationToken, Task<T>> read,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            Func<SqlException, bool> shouldNotRetry = null)
        {
            return inner.ExecuteAsync(
                shape =>
                {
                    SearchStatement statement = compile(ForcedShape ?? shape);
                    if (statement.ShapeHash != null)
                    {
                        MostRecentStatement = statement;
                    }

                    return statement;
                },
                read,
                timeout,
                cancellationToken,
                shouldNotRetry);
        }
    }
}
