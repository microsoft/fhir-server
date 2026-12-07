// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using EnsureThat;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Execution context supplied by an <see cref="IShardedMergeCoordinator"/> to each per-shard merge delegate.
    /// Provides clean extension points for cross-shard transaction modes (for example, Elastic 2PC or application-level
    /// global transaction IDs) while imposing zero overhead in independent-shard mode.
    /// </summary>
    public sealed class ShardMergeContext
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ShardMergeContext"/> class.
        /// </summary>
        /// <param name="shardId">The zero-based target shard identifier.</param>
        /// <param name="externalTransactionId">Optional coordinator-allocated global transaction ID (<c>null</c> when each shard allocates its own transaction).</param>
        /// <param name="enlistInAmbientTransaction">Whether the shard write should enlist in an ambient transaction scope.</param>
        public ShardMergeContext(int shardId, long? externalTransactionId = null, bool enlistInAmbientTransaction = false)
        {
            EnsureArg.IsGte(shardId, 0, nameof(shardId));

            ShardId = shardId;
            ExternalTransactionId = externalTransactionId;
            EnlistInAmbientTransaction = enlistInAmbientTransaction;
        }

        /// <summary>
        /// Gets the zero-based target shard identifier.
        /// </summary>
        public int ShardId { get; }

        /// <summary>
        /// Gets an optional coordinator-supplied global transaction ID (<c>null</c> in Branch 0).
        /// </summary>
        public long? ExternalTransactionId { get; }

        /// <summary>
        /// Gets a value indicating whether the shard write should enlist in an ambient transaction (<c>false</c> in Branch 0).
        /// </summary>
        public bool EnlistInAmbientTransaction { get; }
    }
}
