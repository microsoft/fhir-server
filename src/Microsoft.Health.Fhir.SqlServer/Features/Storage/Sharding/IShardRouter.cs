// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Deterministically maps FHIR resource identifiers to SQL Server shard identifiers.
    /// </summary>
    public interface IShardRouter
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
        /// Computes a deterministic zero-based shard identifier in <c>[0, ShardCount)</c> for the given <paramref name="resourceId"/>.
        /// </summary>
        /// <param name="resourceId">The FHIR resource ID.</param>
        /// <returns>A zero-based shard index.</returns>
        int GetShardId(string resourceId);
    }
}
