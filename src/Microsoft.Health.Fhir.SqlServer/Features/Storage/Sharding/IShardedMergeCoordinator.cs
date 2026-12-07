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
        /// Gets a value indicating whether this coordinator provides atomic multi-shard transaction semantics
        /// (for example, application-level visibility boundary in Branch 2). When <c>false</c>, transaction bundles
        /// that touch more than one shard are rejected before writing.
        /// </summary>
        bool SupportsMultiShardAtomicTransactions { get; }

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
        /// <exception cref="ShardedOperationException{TResult}">
        /// Thrown when more than one shard batch was dispatched and at least one failed. It lists the shards that
        /// completed (and committed) and the shards that failed. A single-batch call rethrows the shard's own exception.
        /// </exception>
        Task<IReadOnlyList<TResult>> ExecuteAsync<TItem, TResult>(
            IReadOnlyList<ShardBatch<TItem>> shardBatches,
            Func<ShardBatch<TItem>, ShardMergeContext, CancellationToken, Task<TResult>> shardOperation,
            CancellationToken cancellationToken);
    }
}
