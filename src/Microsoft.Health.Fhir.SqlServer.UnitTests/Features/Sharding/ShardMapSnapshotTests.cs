// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    public class ShardMapSnapshotTests
    {
        [Fact]
        public void GivenOneShard_WhenCreatingTheDefaultMap_ThenItOwnsEveryBucket()
        {
            ShardMapSnapshot map = ShardMapSnapshot.CreateDefault(new short[] { 5 });

            Assert.All(map.EnumerateEntries(), e => Assert.Equal(5, e.ShardId));
            Assert.Equal(ShardPlacementHash.DefaultBucketCount, map.BucketCount);
        }

        [Theory]
        [InlineData(3, 0, 0)]
        [InlineData(3, 5461, 0)]
        [InlineData(3, 5462, 1)]
        [InlineData(3, 10922, 1)]
        [InlineData(3, 10923, 2)]
        [InlineData(3, 16383, 2)]
        [InlineData(10, 1638, 0)]
        [InlineData(10, 1639, 1)]
        [InlineData(10, 16383, 9)]
        public void GivenNShards_WhenCreatingTheDefaultMap_ThenBucketsFormContiguousRanges(int shardCount, short bucket, short expectedShardId)
        {
            ShardMapSnapshot map = ShardMapSnapshot.CreateDefault(Enumerable.Range(0, shardCount).Select(i => (short)i));

            Assert.Equal(expectedShardId, map.GetShardId(bucket));
            Assert.Equal(bucket * shardCount / ShardPlacementHash.DefaultBucketCount, ShardMapSnapshot.GetDefaultShardOrdinal(bucket, shardCount));
        }

        [Fact]
        public void GivenUnorderedShardIds_WhenCreatingTheDefaultMap_ThenOrdinalsFollowAscendingIds()
        {
            ShardMapSnapshot map = ShardMapSnapshot.CreateDefault(new short[] { 30, 10, 20 }, mapVersion: 4);

            Assert.Equal(new short[] { 10, 20, 30 }, map.ShardIds);
            Assert.Equal(10, map.GetShardId(0));
            Assert.Equal(30, map.GetShardId(16383));
            Assert.Equal(4, map.MapVersion);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(16384)]
        public void GivenABucketOutsideTheMap_WhenGettingItsShard_ThenItThrows(short bucket)
        {
            ShardMapSnapshot map = ShardMapSnapshot.CreateDefault(new short[] { 0, 1 });

            Assert.Throws<ArgumentOutOfRangeException>(() => map.GetShardId(bucket));
        }

        [Fact]
        public void GivenNoShards_WhenCreatingTheDefaultMap_ThenItThrows()
        {
            Assert.Throws<ArgumentException>(() => ShardMapSnapshot.CreateDefault(Array.Empty<short>()));
        }
    }
}
