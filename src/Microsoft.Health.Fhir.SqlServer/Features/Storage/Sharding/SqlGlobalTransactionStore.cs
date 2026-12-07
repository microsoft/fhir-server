// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// SQL Server implementation of <see cref="IGlobalTransactionStore"/> backed by Control DB stored procedures
    /// (<c>dbo.BeginGlobalTransaction</c>, <c>dbo.RenewGlobalTransactionLease</c>, <c>dbo.CompleteGlobalTransaction</c>,
    /// <c>dbo.MarkGlobalTransactionFinalized</c>, <c>dbo.GetGlobalTransactionVisibility</c>,
    /// <c>dbo.GetUnfinalizedGlobalTransactions</c>, and <c>dbo.PurgeFinalizedGlobalTransactions</c>).
    /// </summary>
    public sealed class SqlGlobalTransactionStore : IGlobalTransactionStore
    {
        private readonly ISqlRetryService _controlSqlRetryService;
        private readonly IAppLevelTxPatchVerifier _patchVerifier;
        private readonly ILogger<SqlGlobalTransactionStore> _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="SqlGlobalTransactionStore"/> class.
        /// </summary>
        /// <param name="controlSqlRetryService">The Control DB SQL retry service.</param>
        /// <param name="patchVerifier">The AppLevelTx patch verifier.</param>
        /// <param name="logger">The logger.</param>
        public SqlGlobalTransactionStore(
            ISqlRetryService controlSqlRetryService,
            IAppLevelTxPatchVerifier patchVerifier,
            ILogger<SqlGlobalTransactionStore> logger)
        {
            _controlSqlRetryService = EnsureArg.IsNotNull(controlSqlRetryService, nameof(controlSqlRetryService));
            _patchVerifier = EnsureArg.IsNotNull(patchVerifier, nameof(patchVerifier));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        /// <inheritdoc />
        public async Task<GlobalTransactionAllocation> BeginTransactionAsync(
            int resourceCount,
            IReadOnlyList<int> shardIds,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            EnsureArg.IsGt(resourceCount, 0, nameof(resourceCount));
            EnsureArg.IsNotNull(shardIds, nameof(shardIds));
            EnsureArg.IsGt(shardIds.Count, 0, nameof(shardIds));

            await _patchVerifier.EnsureControlDbPatchedAsync(cancellationToken);

            int leaseSeconds = Math.Max(1, (int)Math.Ceiling(leaseDuration.TotalSeconds));
            string shardIdsCsv = FormatShardIdsCsv(shardIds);

            await using var cmd = new SqlCommand
            {
                CommandText = "dbo.BeginGlobalTransaction",
                CommandType = CommandType.StoredProcedure,
            };
            cmd.Parameters.Add(new SqlParameter("@Count", SqlDbType.Int) { Value = resourceCount });
            cmd.Parameters.Add(new SqlParameter("@ShardCount", SqlDbType.Int) { Value = shardIds.Count });
            cmd.Parameters.Add(new SqlParameter("@ShardIds", SqlDbType.VarChar, 1000) { Value = (object)shardIdsCsv ?? DBNull.Value });
            cmd.Parameters.Add(new SqlParameter("@LeaseSeconds", SqlDbType.Int) { Value = leaseSeconds });

            var transactionIdParam = new SqlParameter("@TransactionId", SqlDbType.BigInt)
            {
                Direction = ParameterDirection.Output,
            };
            cmd.Parameters.Add(transactionIdParam);

            var sequenceRangeFirstValueParam = new SqlParameter("@SequenceRangeFirstValue", SqlDbType.Int)
            {
                Direction = ParameterDirection.Output,
            };
            cmd.Parameters.Add(sequenceRangeFirstValueParam);

            await cmd.ExecuteNonQueryAsync(_controlSqlRetryService, _logger, cancellationToken);

            long transactionId = (long)transactionIdParam.Value;
            int sequenceRangeFirstValue = sequenceRangeFirstValueParam.Value is int seq ? seq : 0;
            return new GlobalTransactionAllocation(transactionId, sequenceRangeFirstValue);
        }

        /// <inheritdoc />
        public async Task RenewLeaseAsync(long transactionId, TimeSpan leaseDuration, CancellationToken cancellationToken)
        {
            await _patchVerifier.EnsureControlDbPatchedAsync(cancellationToken);

            int leaseSeconds = Math.Max(1, (int)Math.Ceiling(leaseDuration.TotalSeconds));

            await using var cmd = new SqlCommand
            {
                CommandText = "dbo.RenewGlobalTransactionLease",
                CommandType = CommandType.StoredProcedure,
            };
            cmd.Parameters.Add(new SqlParameter("@TransactionId", SqlDbType.BigInt) { Value = transactionId });
            cmd.Parameters.Add(new SqlParameter("@LeaseSeconds", SqlDbType.Int) { Value = leaseSeconds });

            await cmd.ExecuteNonQueryAsync(_controlSqlRetryService, _logger, cancellationToken);
        }

        /// <inheritdoc />
        public Task<bool> CommitTransactionAsync(long transactionId, CancellationToken cancellationToken)
        {
            return CompleteTransactionAsync(transactionId, isCommitted: true, failureReason: null, cancellationToken);
        }

        /// <inheritdoc />
        public async Task AbortTransactionAsync(long transactionId, string failureReason, CancellationToken cancellationToken)
        {
            await CompleteTransactionAsync(transactionId, isCommitted: false, failureReason, cancellationToken);
        }

        /// <inheritdoc />
        public async Task MarkTransactionFinalizedAsync(long transactionId, CancellationToken cancellationToken)
        {
            await _patchVerifier.EnsureControlDbPatchedAsync(cancellationToken);

            await using var cmd = new SqlCommand
            {
                CommandText = "dbo.MarkGlobalTransactionFinalized",
                CommandType = CommandType.StoredProcedure,
            };
            cmd.Parameters.Add(new SqlParameter("@TransactionId", SqlDbType.BigInt) { Value = transactionId });

            await cmd.ExecuteNonQueryAsync(_controlSqlRetryService, _logger, cancellationToken);
        }

        /// <inheritdoc />
        public async Task<GlobalTransactionVisibilitySnapshot> GetVisibilityAsync(CancellationToken cancellationToken)
        {
            await _patchVerifier.EnsureControlDbPatchedAsync(cancellationToken);

            long boundaryTransactionId = long.MaxValue;

            await _controlSqlRetryService.ExecuteSql(
                async (connection, ct, _) =>
                {
                    boundaryTransactionId = long.MaxValue;

                    await using var cmd = connection.CreateCommand();
                    cmd.CommandText = "dbo.GetGlobalTransactionVisibility";
                    cmd.CommandType = CommandType.StoredProcedure;

                    await using SqlDataReader reader = await cmd.ExecuteReaderAsync(ct);

                    if (await reader.ReadAsync(ct) && !await reader.IsDBNullAsync(0, ct))
                    {
                        boundaryTransactionId = reader.GetInt64(0);
                    }
                },
                _logger,
                cancellationToken);

            return new GlobalTransactionVisibilitySnapshot(boundaryTransactionId);
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<UnfinalizedGlobalTransaction>> GetUnfinalizedTransactionsAsync(int maxCount, CancellationToken cancellationToken)
        {
            EnsureArg.IsGt(maxCount, 0, nameof(maxCount));

            await _patchVerifier.EnsureControlDbPatchedAsync(cancellationToken);

            var results = new List<UnfinalizedGlobalTransaction>();

            await _controlSqlRetryService.ExecuteSql(
                async (connection, ct, _) =>
                {
                    results.Clear();

                    await using var cmd = connection.CreateCommand();
                    cmd.CommandText = "dbo.GetUnfinalizedGlobalTransactions";
                    cmd.CommandType = CommandType.StoredProcedure;
                    cmd.Parameters.Add(new SqlParameter("@MaxCount", SqlDbType.Int) { Value = maxCount });

                    await using SqlDataReader reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        long txId = reader.GetInt64(0);
                        byte state = reader.GetByte(1);
                        string shardIdsCsv = await reader.IsDBNullAsync(2, ct) ? null : reader.GetString(2);

                        results.Add(new UnfinalizedGlobalTransaction(
                            txId,
                            isCommitted: state == 1,
                            ParseShardIdsCsv(shardIdsCsv)));
                    }
                },
                _logger,
                cancellationToken);

            return results;
        }

        /// <inheritdoc />
        public async Task<int> PurgeFinalizedTransactionsAsync(TimeSpan retention, int batchSize, CancellationToken cancellationToken)
        {
            EnsureArg.IsGt(batchSize, 0, nameof(batchSize));

            await _patchVerifier.EnsureControlDbPatchedAsync(cancellationToken);

            int retentionMinutes = Math.Max(0, (int)Math.Floor(retention.TotalMinutes));

            await using var cmd = new SqlCommand
            {
                CommandText = "dbo.PurgeFinalizedGlobalTransactions",
                CommandType = CommandType.StoredProcedure,
            };
            cmd.Parameters.Add(new SqlParameter("@RetentionMinutes", SqlDbType.Int) { Value = retentionMinutes });
            cmd.Parameters.Add(new SqlParameter("@BatchSize", SqlDbType.Int) { Value = batchSize });

            var deletedCountParam = new SqlParameter("@DeletedCount", SqlDbType.Int)
            {
                Direction = ParameterDirection.Output,
            };
            cmd.Parameters.Add(deletedCountParam);

            await cmd.ExecuteNonQueryAsync(_controlSqlRetryService, _logger, cancellationToken);
            return deletedCountParam.Value is int count ? count : 0;
        }

        private async Task<bool> CompleteTransactionAsync(long transactionId, bool isCommitted, string failureReason, CancellationToken cancellationToken)
        {
            await _patchVerifier.EnsureControlDbPatchedAsync(cancellationToken);

            await using var cmd = new SqlCommand
            {
                CommandText = "dbo.CompleteGlobalTransaction",
                CommandType = CommandType.StoredProcedure,
            };
            cmd.Parameters.Add(new SqlParameter("@TransactionId", SqlDbType.BigInt) { Value = transactionId });
            cmd.Parameters.Add(new SqlParameter("@State", SqlDbType.TinyInt) { Value = (byte)(isCommitted ? 1 : 2) });

            if (!string.IsNullOrEmpty(failureReason))
            {
                string truncated = failureReason.Length > 1000 ? failureReason.Substring(0, 1000) : failureReason;
                cmd.Parameters.Add(new SqlParameter("@FailureReason", SqlDbType.NVarChar, 1000) { Value = truncated });
            }

            var canFinalizeNowParam = new SqlParameter("@CanFinalizeNow", SqlDbType.Bit)
            {
                Direction = ParameterDirection.Output,
            };
            cmd.Parameters.Add(canFinalizeNowParam);

            await cmd.ExecuteNonQueryAsync(_controlSqlRetryService, _logger, cancellationToken);
            return canFinalizeNowParam.Value is bool canFinalize && canFinalize;
        }

        internal static string FormatShardIdsCsv(IReadOnlyList<int> shardIds)
        {
            if (shardIds == null || shardIds.Count == 0)
            {
                return null;
            }

            string csv = string.Join(",", shardIds.Distinct().OrderBy(id => id).Select(id => id.ToString(CultureInfo.InvariantCulture)));
            return csv.Length <= 1000 ? csv : null;
        }

        internal static IReadOnlyList<int> ParseShardIdsCsv(string csv)
        {
            if (string.IsNullOrWhiteSpace(csv))
            {
                return Array.Empty<int>();
            }

            string[] parts = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var parsed = new List<int>(parts.Length);
            foreach (string part in parts)
            {
                if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int shardId) && shardId >= 0)
                {
                    parsed.Add(shardId);
                }
            }

            return parsed;
        }
    }
}
