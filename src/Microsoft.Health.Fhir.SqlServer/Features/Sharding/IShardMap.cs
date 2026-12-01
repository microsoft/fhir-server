// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// The cached bucket-to-shard map.
    /// </summary>
    public interface IShardMap
    {
        /// <summary>
        /// Gets the current map. Throws if the map hasn't been loaded.
        /// </summary>
        ShardMapSnapshot Current { get; }

        /// <summary>
        /// Gets the map, refreshing it from the catalog when the refresh interval has elapsed.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The map.</returns>
        Task<ShardMapSnapshot> GetAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Reloads the map from the catalog now.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The map.</returns>
        Task<ShardMapSnapshot> RefreshAsync(CancellationToken cancellationToken);
    }
}
