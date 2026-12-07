// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// SQL Server implementation of <see cref="IGlobalTransactionStore"/> backed by Control DB stored procedures
    /// (<c>dbo.BeginGlobalTransaction</c>, <c>dbo.CompleteGlobalTransaction</c>, <c>dbo.GetGlobalTransactionVisibility</c>).
    /// </summary>
    public sealed class SqlGlobalTransactionStore : IGlobalTransactionStore
    {
        private readonly ISqlRetryService _controlSqlRetryService;
        private readonly ILogger<SqlGlobalTransactionStore> _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="SqlGlobalTransactionStore"/> class.
        /// </summary>
        /// <param name="controlSqlRetryService">The Control DB SQL retry service.</param>
        /// <param name="logger">The logger.</param>
        public SqlGlobalTransactionStore(
            ISqlRetryService controlSqlRetryService,
            ILogger<SqlGlobalTransactionStore> logger)
        {
            _controlSqlRetryService = EnsureArg.IsNotNull(controlSqlRetryService, nameof(controlSqlRetryService));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        /// <inheritdoc />
        public async Task<long> BeginTransactionAsync(int shardCount, TimeSpan leaseDuration, CancellationToken cancellationToken)
        {
            EnsureArg.IsGt(shardCount, 0, nameof(shardCount));
            int leaseSeconds = Math.Max(1, (int)Math.Ceiling(leaseDuration.TotalSeconds));

            await using var cmd = new SqlCommand
            {
                CommandText = "dbo.BeginGlobalTransaction",
                CommandType = CommandType.StoredProcedure,
            };
            cmd.Parameters.AddWithValue("@ShardCount", shardCount);
            cmd.Parameters.AddWithValue("@LeaseSeconds", leaseSeconds);

            var transactionIdParam = new SqlParameter("@TransactionId", SqlDbType.BigInt)
            {
                Direction = ParameterDirection.Output,
            };
            cmd.Parameters.Add(transactionIdParam);

            await cmd.ExecuteNonQueryAsync(_controlSqlRetryService, _logger, cancellationToken);
            return (long)transactionIdParam.Value;
        }

        /// <inheritdoc />
        public Task CommitTransactionAsync(long transactionId, CancellationToken cancellationToken)
        {
            return CompleteTransactionAsync(transactionId, isCommitted: true, failureReason: null, cancellationToken);
        }

        /// <inheritdoc />
        public Task AbortTransactionAsync(long transactionId, string failureReason, CancellationToken cancellationToken)
        {
            return CompleteTransactionAsync(transactionId, isCommitted: false, failureReason, cancellationToken);
        }

        /// <inheritdoc />
        public async Task<GlobalTransactionVisibilitySnapshot> GetVisibilityAsync(CancellationToken cancellationToken)
        {
            long boundaryTransactionId = long.MaxValue;
            var abortedIds = new List<long>();

            await _controlSqlRetryService.ExecuteSql(
                async (connection, ct, _) =>
                {
                    boundaryTransactionId = long.MaxValue;
                    abortedIds.Clear();

                    await using var cmd = connection.CreateCommand();
                    cmd.CommandText = "dbo.GetGlobalTransactionVisibility";
                    cmd.CommandType = CommandType.StoredProcedure;

                    await using SqlDataReader reader = await cmd.ExecuteReaderAsync(ct);

                    if (await reader.ReadAsync(ct) && !await reader.IsDBNullAsync(0, ct))
                    {
                        boundaryTransactionId = reader.GetInt64(0);
                    }

                    if (await reader.NextResultAsync(ct))
                    {
                        while (await reader.ReadAsync(ct))
                        {
                            abortedIds.Add(reader.GetInt64(0));
                        }
                    }
                },
                _logger,
                cancellationToken);

            return new GlobalTransactionVisibilitySnapshot(boundaryTransactionId, abortedIds);
        }

        private async Task CompleteTransactionAsync(long transactionId, bool isCommitted, string failureReason, CancellationToken cancellationToken)
        {
            await using var cmd = new SqlCommand
            {
                CommandText = "dbo.CompleteGlobalTransaction",
                CommandType = CommandType.StoredProcedure,
            };
            cmd.Parameters.AddWithValue("@TransactionId", transactionId);
            cmd.Parameters.AddWithValue("@State", (byte)(isCommitted ? 1 : 2));

            if (!string.IsNullOrEmpty(failureReason))
            {
                string truncated = failureReason.Length > 1000 ? failureReason.Substring(0, 1000) : failureReason;
                cmd.Parameters.AddWithValue("@FailureReason", truncated);
            }

            await cmd.ExecuteNonQueryAsync(_controlSqlRetryService, _logger, cancellationToken);
        }
    }
}
