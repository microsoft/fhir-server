// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Provides the request-scoped stores of the shards and the catalog.
    /// </summary>
    internal interface IShardStoreProvider
    {
        /// <summary>
        /// Gets the store of the catalog database.
        /// </summary>
        IShardStore Catalog { get; }

        /// <summary>
        /// Gets the store of a shard.
        /// </summary>
        /// <param name="shardId">The shard id.</param>
        /// <returns>The store.</returns>
        IShardStore GetShard(short shardId);
    }
}
