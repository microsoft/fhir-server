// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Default Branch 0 <see cref="IShardedMergeCoordinator"/> that dispatches per-shard operations
    /// independently in parallel via <see cref="Task.WhenAll{TResult}(IEnumerable{Task{TResult}})"/> with no cross-shard transaction.
    /// </summary>
    public sealed class ParallelIndependentShardMergeCoordinator : IShardedMergeCoordinator
    {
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

            var tasks = new Task<TResult>[shardBatches.Count];
            for (int i = 0; i < shardBatches.Count; i++)
            {
                ShardBatch<TItem> batch = shardBatches[i];
                tasks[i] = shardOperation(
                    batch,
                    new ShardMergeContext(batch.ShardId),
                    cancellationToken);
            }

            return await Task.WhenAll(tasks);
        }
    }
}
