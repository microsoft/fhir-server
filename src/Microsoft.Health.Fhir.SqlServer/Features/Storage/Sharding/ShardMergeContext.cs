// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Threading;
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
        /// <param name="surrogateIdOffset">Zero-based offset within the global transaction's reserved surrogate ID range assigned to this shard batch.</param>
        /// <param name="globalResourceCount">Total number of resources reserved across all shards for <paramref name="externalTransactionId"/>.</param>
        /// <param name="retryCancellationToken">Optional token that stops retries and retry delays (but not in-flight SQL calls) once a sibling shard has failed.</param>
        public ShardMergeContext(
            int shardId,
            long? externalTransactionId = null,
            bool enlistInAmbientTransaction = false,
            int surrogateIdOffset = 0,
            int globalResourceCount = 0,
            CancellationToken retryCancellationToken = default)
        {
            EnsureArg.IsGte(shardId, 0, nameof(shardId));
            EnsureArg.IsGte(surrogateIdOffset, 0, nameof(surrogateIdOffset));
            EnsureArg.IsGte(globalResourceCount, 0, nameof(globalResourceCount));

            ShardId = shardId;
            ExternalTransactionId = externalTransactionId;
            EnlistInAmbientTransaction = enlistInAmbientTransaction;
            RetryCancellationToken = retryCancellationToken;
            SurrogateIdOffset = surrogateIdOffset;
            GlobalResourceCount = globalResourceCount;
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

        /// <summary>
        /// Gets a token that is cancelled when the request is cancelled or a sibling shard fails.
        /// Shard writes use it only to stop retrying; SQL calls already running are allowed to finish so a shard is never
        /// left half-written by a cancellation.
        /// </summary>
        public CancellationToken RetryCancellationToken { get; }

        /// <summary>
        /// Gets the zero-based offset within the global transaction's reserved surrogate ID range assigned to this shard batch.
        /// </summary>
        public int SurrogateIdOffset { get; }

        /// <summary>
        /// Gets the total number of resources reserved across all shards for <see cref="ExternalTransactionId"/>.
        /// </summary>
        public int GlobalResourceCount { get; }
    }
}
