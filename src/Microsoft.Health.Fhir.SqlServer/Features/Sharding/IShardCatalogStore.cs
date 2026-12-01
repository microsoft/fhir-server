// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Data access to the sharding catalog database.
    /// </summary>
    public interface IShardCatalogStore
    {
        /// <summary>
        /// Reads the shard map.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The map, or <c>null</c> when the catalog has no map yet.</returns>
        Task<ShardMapSnapshot> ReadShardMapAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Creates the default shard map when the catalog has none. Fails if a map exists with different counts.
        /// </summary>
        /// <param name="bucketCount">The number of buckets.</param>
        /// <param name="shardCount">The number of shards.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task.</returns>
        Task InitializeShardMapAsync(int bucketCount, int shardCount, CancellationToken cancellationToken);

        /// <summary>
        /// Reads every dictionary (resource types, search parameters, systems and so on) as the JSON document that
        /// <c>dbo.MergeDictionaries</c> accepts.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The JSON document.</returns>
        Task<string> GetDictionariesAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Records a replica copy that failed, so the repair worker re-applies it. Re-enqueueing an entry makes it due now.
        /// </summary>
        /// <param name="resourceTypeId">The resource type id.</param>
        /// <param name="resourceId">The resource id.</param>
        /// <param name="shardId">The shard whose copy failed.</param>
        /// <param name="error">The error, or <c>null</c>.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task.</returns>
        Task EnqueueReplicaRepairAsync(short resourceTypeId, string resourceId, short shardId, string error, CancellationToken cancellationToken);

        /// <summary>
        /// Leases due replica repairs, so other workers skip them until the lease expires.
        /// </summary>
        /// <param name="count">The maximum number of entries.</param>
        /// <param name="leaseSeconds">The base lease, doubled on each attempt.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The leased entries.</returns>
        Task<IReadOnlyList<ReplicaRepairEntry>> DequeueReplicaRepairsAsync(int count, int leaseSeconds, CancellationToken cancellationToken);

        /// <summary>
        /// Deletes a repaired entry.
        /// </summary>
        /// <param name="resourceTypeId">The resource type id.</param>
        /// <param name="resourceId">The resource id.</param>
        /// <param name="shardId">The shard.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task.</returns>
        Task DeleteReplicaRepairAsync(short resourceTypeId, string resourceId, short shardId, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the size and age of the replica repair backlog.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The statistics.</returns>
        Task<ReplicaRepairStats> GetReplicaRepairStatsAsync(CancellationToken cancellationToken);
    }
}
