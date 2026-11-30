// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Provides the shard databases.
    /// </summary>
    internal interface IShardContextProvider
    {
        /// <summary>
        /// Gets the shards ordered by id.
        /// </summary>
        IReadOnlyList<ShardContext> Shards { get; }

        /// <summary>
        /// Gets a shard by id.
        /// </summary>
        /// <param name="shardId">The shard id.</param>
        /// <returns>The shard.</returns>
        ShardContext GetShard(short shardId);

        /// <summary>
        /// Creates a request scope for a shard.
        /// </summary>
        /// <param name="shardId">The shard id.</param>
        /// <param name="services">The request services used to build the shard's data store and search service.</param>
        /// <returns>The scope.</returns>
        ShardScope CreateScope(short shardId, IServiceProvider services);
    }
}
