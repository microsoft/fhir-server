// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.SqlServer;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Resolves per-shard SQL connection builders and retry services while keeping the control database
    /// (<c>SqlServer:ConnectionString</c>) dedicated to shared metadata and job queue coordination.
    /// Internal because it exposes the internal <see cref="SqlStoreClient"/>.
    /// </summary>
    internal interface IShardSqlClientFactory
    {
        /// <summary>
        /// Gets a value indicating whether horizontal sharding is enabled.
        /// </summary>
        bool IsEnabled { get; }

        /// <summary>
        /// Gets the active number of shards.
        /// </summary>
        int ShardCount { get; }

        /// <summary>
        /// Gets the <see cref="ISqlConnectionBuilder"/> targeting the specified zero-based shard.
        /// </summary>
        /// <param name="shardId">The zero-based shard identifier.</param>
        /// <returns>The shard's SQL connection builder.</returns>
        ISqlConnectionBuilder GetConnectionBuilder(int shardId);

        /// <summary>
        /// Gets the <see cref="ISqlRetryService"/> targeting the specified zero-based shard.
        /// </summary>
        /// <param name="shardId">The zero-based shard identifier.</param>
        /// <returns>The shard's SQL retry service.</returns>
        ISqlRetryService GetSqlRetryService(int shardId);

        /// <summary>
        /// Gets the cached <see cref="SqlStoreClient"/> targeting the specified zero-based shard.
        /// </summary>
        /// <param name="shardId">The zero-based shard identifier.</param>
        /// <returns>The shard's store client.</returns>
        SqlStoreClient GetStoreClient(int shardId);
    }
}
