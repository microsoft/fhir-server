// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Data;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// SQL Server implementation of <see cref="IShardTransactionFinalizer"/> backed by the shard-patched
    /// <c>dbo.FinalizeGlobalTransaction</c> stored procedure.
    /// </summary>
    internal sealed class SqlShardTransactionFinalizer : IShardTransactionFinalizer
    {
        private readonly IShardSqlClientFactory _shardSqlClientFactory;
        private readonly IAppLevelTxPatchVerifier _patchVerifier;
        private readonly ILogger<SqlShardTransactionFinalizer> _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="SqlShardTransactionFinalizer"/> class.
        /// </summary>
        /// <param name="shardSqlClientFactory">The shard SQL client factory.</param>
        /// <param name="patchVerifier">The AppLevelTx patch verifier.</param>
        /// <param name="logger">The logger.</param>
        public SqlShardTransactionFinalizer(
            IShardSqlClientFactory shardSqlClientFactory,
            IAppLevelTxPatchVerifier patchVerifier,
            ILogger<SqlShardTransactionFinalizer> logger)
        {
            _shardSqlClientFactory = EnsureArg.IsNotNull(shardSqlClientFactory, nameof(shardSqlClientFactory));
            _patchVerifier = EnsureArg.IsNotNull(patchVerifier, nameof(patchVerifier));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        /// <inheritdoc />
        public async Task FinalizeShardTransactionAsync(int shardId, long transactionId, bool committed, CancellationToken cancellationToken)
        {
            EnsureArg.IsGte(shardId, 0, nameof(shardId));

            await _patchVerifier.EnsureShardPatchedAsync(shardId, cancellationToken);

            ISqlRetryService shardRetryService = _shardSqlClientFactory.GetSqlRetryService(shardId);

            await using var cmd = new SqlCommand
            {
                CommandText = "dbo.FinalizeGlobalTransaction",
                CommandType = CommandType.StoredProcedure,
            };
            cmd.Parameters.Add(new SqlParameter("@TransactionId", SqlDbType.BigInt) { Value = transactionId });
            cmd.Parameters.Add(new SqlParameter("@Committed", SqlDbType.Bit) { Value = committed });

            var affectedRowsParam = new SqlParameter("@AffectedRows", SqlDbType.Int)
            {
                Direction = ParameterDirection.Output,
            };
            cmd.Parameters.Add(affectedRowsParam);

            await cmd.ExecuteNonQueryAsync(shardRetryService, _logger, cancellationToken);
        }
    }
}
