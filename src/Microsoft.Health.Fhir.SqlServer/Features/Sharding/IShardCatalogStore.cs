// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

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
    }
}
