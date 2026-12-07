// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Default Branch 0 <see cref="IShardedMergeCoordinator"/> that dispatches per-shard operations
    /// independently in parallel with no cross-shard transaction.
    /// When a shard fails, the other shards stop retrying (calls already running are allowed to finish),
    /// all shards are awaited, and a <see cref="ShardedOperationException{TResult}"/> reports which shards committed.
    /// </summary>
    public sealed class ParallelIndependentShardMergeCoordinator : IShardedMergeCoordinator
    {
        /// <inheritdoc />
        public bool SupportsMultiShardAtomicTransactions => false;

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

            if (shardBatches.Count == 1)
            {
                ShardBatch<TItem> singleBatch = shardBatches[0];
                TResult singleResult = await shardOperation(
                    singleBatch,
                    new ShardMergeContext(singleBatch.ShardId),
                    cancellationToken);

                return new[] { singleResult };
            }

            using var retryCancellationSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var results = new TResult[shardBatches.Count];
            var failures = new Exception[shardBatches.Count];
            Exception primaryFailure = null;

            var tasks = new Task[shardBatches.Count];
            for (int i = 0; i < shardBatches.Count; i++)
            {
                tasks[i] = RunShardAsync(i);
            }

            await Task.WhenAll(tasks);

            if (primaryFailure == null)
            {
                return results;
            }

            if (primaryFailure is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                // Request cancellation keeps its usual exception type.
                ExceptionDispatchInfo.Throw(primaryFailure);
            }

            var completedResults = new Dictionary<int, TResult>();
            var failedShards = new Dictionary<int, Exception>();
            for (int i = 0; i < shardBatches.Count; i++)
            {
                if (failures[i] == null)
                {
                    completedResults.Add(shardBatches[i].ShardId, results[i]);
                }
                else
                {
                    failedShards.Add(shardBatches[i].ShardId, failures[i]);
                }
            }

            throw new ShardedOperationException<TResult>(completedResults, failedShards, primaryFailure);

            async Task RunShardAsync(int index)
            {
                ShardBatch<TItem> batch = shardBatches[index];
                try
                {
                    results[index] = await shardOperation(
                        batch,
                        new ShardMergeContext(batch.ShardId, retryCancellationToken: retryCancellationSource.Token),
                        cancellationToken);
                }
                catch (Exception ex)
                {
                    failures[index] = ex;
                    if (Interlocked.CompareExchange(ref primaryFailure, ex, null) == null)
                    {
                        // First failure: stop sibling retries. Committed shards stay committed.
                        await retryCancellationSource.CancelAsync();
                    }
                }
            }
        }
    }
}
