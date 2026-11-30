// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------
using Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PerfTester.UnitTests
{
    public class ShardPlacementTests
    {
        [Fact]
        public void GivenAPatientId_WhenPlaced_ThenTheShardIsDeterministicAndInRange()
        {
            for (int i = 0; i < 1000; i++)
            {
                string id = Guid.NewGuid().ToString();

                int shard = ShardPlacement.GetShard(id, 10);

                Assert.Equal(shard, ShardPlacement.GetShard(id, 10));
                Assert.InRange(shard, 0, 9);
                Assert.Equal(shard, ShardPlacement.GetShardForBucket(ShardPlacement.GetBucket(id), 10));
            }
        }

        [Fact]
        public void GivenManyPatientIds_WhenPlaced_ThenEveryShardGetsRoughlyAnEqualShare()
        {
            var counts = new int[10];

            for (int i = 0; i < 20000; i++)
            {
                counts[ShardPlacement.GetShard($"patient-{i}", 10)]++;
            }

            Assert.All(counts, c => Assert.InRange(c, 1600, 2400));
        }

        [Theory]
        [InlineData(0, 10, 0)]
        [InlineData(1638, 10, 0)]
        [InlineData(1639, 10, 1)]
        [InlineData(16383, 10, 9)]
        [InlineData(16383, 1, 0)]
        public void GivenABucket_WhenMappedToAShard_ThenTheRangeSplitMatchesTheContract(int bucket, int shardCount, int expected)
        {
            Assert.Equal(expected, ShardPlacement.GetShardForBucket(bucket, shardCount));
        }

        [Theory]
        [InlineData(-1, 10)]
        [InlineData(16384, 10)]
        [InlineData(0, 0)]
        public void GivenAnOutOfRangeBucketOrShardCount_WhenMapped_ThenItThrows(int bucket, int shardCount)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => ShardPlacement.GetShardForBucket(bucket, shardCount));
        }
    }
}
