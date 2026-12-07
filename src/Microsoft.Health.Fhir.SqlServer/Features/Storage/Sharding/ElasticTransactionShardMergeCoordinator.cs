// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Branch 1 <see cref="IShardedMergeCoordinator"/> that wraps multi-shard write batches in an ambient
    /// .NET <see cref="TransactionScope"/> (Azure SQL Elastic Transactions / 2PC).
    /// Single-shard batches execute locally without creating a <see cref="TransactionScope"/> so they incur
    /// zero distributed transaction promotion overhead.
    /// </summary>
    public sealed class ElasticTransactionShardMergeCoordinator : IShardedMergeCoordinator
    {
        private readonly TimeSpan _transactionTimeout;
        private readonly ILogger<ElasticTransactionShardMergeCoordinator> _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="ElasticTransactionShardMergeCoordinator"/> class.
        /// </summary>
        /// <param name="shardingConfiguration">The sharding configuration specifying the elastic transaction timeout.</param>
        /// <param name="logger">The logger.</param>
        public ElasticTransactionShardMergeCoordinator(
            IOptions<SqlServerShardingConfiguration> shardingConfiguration,
            ILogger<ElasticTransactionShardMergeCoordinator> logger)
        {
            SqlServerShardingConfiguration config = EnsureArg.IsNotNull(shardingConfiguration?.Value, nameof(shardingConfiguration));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));

            if (config.ElasticTransactionTimeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(shardingConfiguration),
                    config.ElasticTransactionTimeout,
                    "ElasticTransactionTimeout must be greater than zero.");
            }

            _transactionTimeout = config.ElasticTransactionTimeout;
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<TResult>> ExecuteAsync<TItem, TResult>(
            IReadOnlyList<ShardBatch<TItem>> shardBatches,
            Func<ShardBatch<TItem>, ShardMergeContext, CancellationToken, Task<TResult>> shardOperation,
            CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(shardBatches, nameof(shardBatches));
            EnsureArg.IsNotNull(shardOperation, nameof(shardOperation));

            if (shardBatches.Count == 0)
            {
                return Array.Empty<TResult>();
            }

            // Single-shard batches stay strictly local without opening a TransactionScope (no 2PC promotion).
            if (shardBatches.Count == 1)
            {
                ShardBatch<TItem> singleBatch = shardBatches[0];
                TResult singleResult = await shardOperation(
                    singleBatch,
                    new ShardMergeContext(singleBatch.ShardId, externalTransactionId: null, enlistInAmbientTransaction: false),
                    cancellationToken);

                return new[] { singleResult };
            }

            var transactionOptions = new TransactionOptions
            {
                IsolationLevel = IsolationLevel.ReadCommitted,
                Timeout = _transactionTimeout,
            };

            // Execute shards sequentially in deterministic ascending ShardId order inside a single TransactionScope:
            // Microsoft.Data.SqlClient does not support concurrent enlistment on the same ambient Transaction.Current,
            // and consistent shard ordering avoids cross-shard deadlocks.
            using var scope = new TransactionScope(
                TransactionScopeOption.Required,
                transactionOptions,
                TransactionScopeAsyncFlowOption.Enabled);

            var results = new TResult[shardBatches.Count];

            for (int i = 0; i < shardBatches.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                ShardBatch<TItem> batch = shardBatches[i];
                results[i] = await shardOperation(
                    batch,
                    new ShardMergeContext(batch.ShardId, externalTransactionId: null, enlistInAmbientTransaction: true),
                    cancellationToken);
            }

            scope.Complete();

            _logger.LogDebug(
                "Completed Elastic 2PC transaction across {ShardCount} shards.",
                shardBatches.Count);

            return results;
        }
    }
}
