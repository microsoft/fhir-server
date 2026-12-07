// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Coordinates execution of shard-partitioned merge or import batches across multiple SQL Server shards.
    /// </summary>
    public interface IShardedMergeCoordinator
    {
        /// <summary>
        /// Executes <paramref name="shardOperation"/> for each shard batch and returns the per-shard results
        /// in the same order as <paramref name="shardBatches"/>.
        /// </summary>
        /// <typeparam name="TItem">The type of items contained in each shard batch.</typeparam>
        /// <typeparam name="TResult">The result type returned by each shard operation.</typeparam>
        /// <param name="shardBatches">The non-overlapping per-shard item batches.</param>
        /// <param name="shardOperation">The delegate to invoke for each shard batch.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The ordered list of per-shard results.</returns>
        Task<IReadOnlyList<TResult>> ExecuteAsync<TItem, TResult>(
            IReadOnlyList<ShardBatch<TItem>> shardBatches,
            Func<ShardBatch<TItem>, ShardMergeContext, CancellationToken, Task<TResult>> shardOperation,
            CancellationToken cancellationToken);
    }
}
