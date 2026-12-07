// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using EnsureThat;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Represents a batch of items assigned to a single shard.
    /// </summary>
    /// <typeparam name="T">The type of items in the batch.</typeparam>
    public sealed class ShardBatch<T>
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ShardBatch{T}"/> class.
        /// </summary>
        /// <param name="shardId">The zero-based shard identifier.</param>
        /// <param name="items">The items routed to <paramref name="shardId"/>, in their original relative order.</param>
        public ShardBatch(int shardId, IReadOnlyList<T> items)
        {
            EnsureArg.IsGte(shardId, 0, nameof(shardId));
            ShardId = shardId;
            Items = EnsureArg.IsNotNull(items, nameof(items));
        }

        /// <summary>
        /// Gets the zero-based shard identifier.
        /// </summary>
        public int ShardId { get; }

        /// <summary>
        /// Gets the items routed to this shard.
        /// </summary>
        public IReadOnlyList<T> Items { get; }
    }
}
