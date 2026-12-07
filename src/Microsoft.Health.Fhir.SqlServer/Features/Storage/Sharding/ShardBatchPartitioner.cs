// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using EnsureThat;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Partitions item batches by target shard while preserving relative ordering within each shard.
    /// </summary>
    public static class ShardBatchPartitioner
    {
        /// <summary>
        /// Partitions <paramref name="items"/> into per-shard batches ordered by ascending shard ID.
        /// Relative item order within each shard is preserved.
        /// </summary>
        /// <typeparam name="T">The item type.</typeparam>
        /// <param name="items">The items to partition.</param>
        /// <param name="resourceIdSelector">Extracts the FHIR resource ID used for shard routing.</param>
        /// <param name="shardRouter">The shard router.</param>
        /// <returns>The non-empty per-shard batches ordered by shard ID.</returns>
        public static IReadOnlyList<ShardBatch<T>> Partition<T>(
            IReadOnlyList<T> items,
            Func<T, string> resourceIdSelector,
            IShardRouter shardRouter)
        {
            EnsureArg.IsNotNull(items, nameof(items));
            EnsureArg.IsNotNull(resourceIdSelector, nameof(resourceIdSelector));
            EnsureArg.IsNotNull(shardRouter, nameof(shardRouter));

            if (items.Count == 0)
            {
                return Array.Empty<ShardBatch<T>>();
            }

            if (items.Count == 1)
            {
                int singleShardId = shardRouter.GetShardId(resourceIdSelector(items[0]));
                return new[] { new ShardBatch<T>(singleShardId, items) };
            }

            var buckets = new SortedDictionary<int, List<T>>();
            for (int i = 0; i < items.Count; i++)
            {
                T item = items[i];
                int shardId = shardRouter.GetShardId(resourceIdSelector(item));
                if (!buckets.TryGetValue(shardId, out List<T> bucket))
                {
                    bucket = new List<T>();
                    buckets[shardId] = bucket;
                }

                bucket.Add(item);
            }

            var result = new List<ShardBatch<T>>(buckets.Count);
            foreach (KeyValuePair<int, List<T>> entry in buckets)
            {
                result.Add(new ShardBatch<T>(entry.Key, entry.Value));
            }

            return result;
        }
    }
}
