// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Branch 2 <see cref="IShardedMergeCoordinator"/> implementing application-level cross-shard transactions:
    /// allocates one global <c>TransactionId</c> in the Control DB, writes all touched shards independently in parallel
    /// (no 2PC locks), then marks the global transaction <c>Committed</c> on full success or <c>Aborted</c> on any failure.
    /// </summary>
    public sealed class AppLevelTransactionShardMergeCoordinator : IShardedMergeCoordinator
    {
        private readonly IGlobalTransactionStore _globalTransactionStore;
        private readonly SqlServerShardingConfiguration _configuration;
        private readonly ILogger<AppLevelTransactionShardMergeCoordinator> _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="AppLevelTransactionShardMergeCoordinator"/> class.
        /// </summary>
        /// <param name="globalTransactionStore">The Control DB global transaction store.</param>
        /// <param name="shardingConfiguration">The sharding configuration.</param>
        /// <param name="logger">The logger.</param>
        public AppLevelTransactionShardMergeCoordinator(
            IGlobalTransactionStore globalTransactionStore,
            IOptions<SqlServerShardingConfiguration> shardingConfiguration,
            ILogger<AppLevelTransactionShardMergeCoordinator> logger)
        {
            _globalTransactionStore = EnsureArg.IsNotNull(globalTransactionStore, nameof(globalTransactionStore));
            _configuration = EnsureArg.IsNotNull(shardingConfiguration?.Value, nameof(shardingConfiguration));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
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

            TimeSpan leaseDuration = TimeSpan.FromSeconds(_configuration.GlobalTransactionLeaseSeconds);
            long globalTransactionId = await _globalTransactionStore.BeginTransactionAsync(
                shardBatches.Count,
                leaseDuration,
                cancellationToken);

            try
            {
                TResult[] results;
                if (shardBatches.Count == 1)
                {
                    ShardBatch<TItem> singleBatch = shardBatches[0];
                    TResult singleResult = await shardOperation(
                        singleBatch,
                        new ShardMergeContext(singleBatch.ShardId, externalTransactionId: globalTransactionId, enlistInAmbientTransaction: false),
                        cancellationToken);
                    results = new[] { singleResult };
                }
                else
                {
                    var tasks = new Task<TResult>[shardBatches.Count];
                    for (int i = 0; i < shardBatches.Count; i++)
                    {
                        ShardBatch<TItem> batch = shardBatches[i];
                        tasks[i] = shardOperation(
                            batch,
                            new ShardMergeContext(batch.ShardId, externalTransactionId: globalTransactionId, enlistInAmbientTransaction: false),
                            cancellationToken);
                    }

                    results = await Task.WhenAll(tasks);
                }

                await _globalTransactionStore.CommitTransactionAsync(globalTransactionId, cancellationToken);
                return results;
            }
            catch (Exception ex)
            {
                await TryAbortTransactionAsync(globalTransactionId, ex.Message);
                throw;
            }
        }

        private async Task TryAbortTransactionAsync(long globalTransactionId, string failureReason)
        {
            try
            {
                await _globalTransactionStore.AbortTransactionAsync(globalTransactionId, failureReason, CancellationToken.None);
            }
            catch (Exception abortEx)
            {
                _logger.LogWarning(
                    abortEx,
                    "Failed to mark global transaction {GlobalTransactionId} as Aborted after shard write failure.",
                    globalTransactionId);
            }
        }
    }
}
