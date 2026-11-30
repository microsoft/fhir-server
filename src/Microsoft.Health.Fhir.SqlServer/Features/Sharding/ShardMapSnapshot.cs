// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// An immutable bucket-to-shard map at one map version.
    /// </summary>
    public sealed class ShardMapSnapshot
    {
        private readonly short[] _bucketToShard;

        /// <summary>
        /// Initializes a new instance of the <see cref="ShardMapSnapshot"/> class.
        /// </summary>
        /// <param name="mapVersion">The map version.</param>
        /// <param name="bucketToShard">The shard id of each bucket, indexed by bucket.</param>
        public ShardMapSnapshot(int mapVersion, short[] bucketToShard)
        {
            ArgumentNullException.ThrowIfNull(bucketToShard);
            ShardPlacementHash.ValidateBucketCount(bucketToShard.Length);

            MapVersion = mapVersion;
            _bucketToShard = bucketToShard;
            ShardIds = bucketToShard.Distinct().OrderBy(id => id).ToArray();
        }

        /// <summary>
        /// Gets the map version.
        /// </summary>
        public int MapVersion { get; }

        /// <summary>
        /// Gets the number of buckets.
        /// </summary>
        public int BucketCount => _bucketToShard.Length;

        /// <summary>
        /// Gets the ids of the shards that own at least one bucket, ascending.
        /// </summary>
        public IReadOnlyList<short> ShardIds { get; }

        /// <summary>
        /// Creates the default map: contiguous bucket ranges, <c>shard ordinal = bucket * N / bucketCount</c>.
        /// </summary>
        /// <param name="shardIds">The shard ids; ordinals follow ascending id order.</param>
        /// <param name="bucketCount">The number of buckets.</param>
        /// <param name="mapVersion">The map version.</param>
        /// <returns>The map.</returns>
        public static ShardMapSnapshot CreateDefault(IEnumerable<short> shardIds, int bucketCount = ShardPlacementHash.DefaultBucketCount, int mapVersion = 1)
        {
            ArgumentNullException.ThrowIfNull(shardIds);
            ShardPlacementHash.ValidateBucketCount(bucketCount);

            short[] ordered = shardIds.Distinct().OrderBy(id => id).ToArray();
            if (ordered.Length == 0 || ordered.Length > bucketCount)
            {
                throw new ArgumentException("There must be between 1 and bucketCount shards.", nameof(shardIds));
            }

            var map = new short[bucketCount];
            for (int bucket = 0; bucket < bucketCount; bucket++)
            {
                map[bucket] = ordered[GetDefaultShardOrdinal((short)bucket, ordered.Length, bucketCount)];
            }

            return new ShardMapSnapshot(mapVersion, map);
        }

        /// <summary>
        /// Gets the default shard ordinal of a bucket: <c>bucket * shardCount / bucketCount</c>.
        /// </summary>
        /// <param name="bucket">The bucket.</param>
        /// <param name="shardCount">The number of shards.</param>
        /// <param name="bucketCount">The number of buckets.</param>
        /// <returns>The zero-based shard ordinal.</returns>
        public static int GetDefaultShardOrdinal(short bucket, int shardCount, int bucketCount = ShardPlacementHash.DefaultBucketCount)
            => (int)((long)bucket * shardCount / bucketCount);

        /// <summary>
        /// Gets the shard that owns a bucket.
        /// </summary>
        /// <param name="bucket">The bucket.</param>
        /// <returns>The shard id.</returns>
        public short GetShardId(short bucket)
        {
            if (bucket < 0 || bucket >= _bucketToShard.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(bucket), bucket, "The bucket is outside the map.");
            }

            return _bucketToShard[bucket];
        }

        /// <summary>
        /// Gets the bucket-to-shard entries.
        /// </summary>
        /// <returns>The entries, ordered by bucket.</returns>
        public IEnumerable<(short Bucket, short ShardId)> EnumerateEntries()
        {
            for (int bucket = 0; bucket < _bucketToShard.Length; bucket++)
            {
                yield return ((short)bucket, _bucketToShard[bucket]);
            }
        }
    }
}
