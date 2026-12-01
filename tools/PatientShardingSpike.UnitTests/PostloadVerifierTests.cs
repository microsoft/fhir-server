// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.UnitTests
{
    public class PostloadVerifierTests
    {
        [Theory]
        [InlineData("https://fhir.example.org/Patient/p1/_history/1", "Patient", "p1")]
        [InlineData("https://fhir.example.org/base/Observation/o-2/_history/3", "Observation", "o-2")]
        [InlineData("Encounter/e1/_history/2", "Encounter", "e1")]
        [InlineData("Encounter/e1", "Encounter", "e1")]
        public void GivenATransactionEntryLocation_WhenParsed_ThenTypeAndIdAreReturnedWithoutHistory(string location, string type, string id)
        {
            (string actualType, string actualId) = PostloadVerifier.ParseLocation(location);

            Assert.Equal(type, actualType);
            Assert.Equal(id, actualId);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(10)]
        [InlineData(7)]
        public void GivenAShardCount_WhenOrphanCheckBucketRangesAreComputed_ThenTheyPartitionTheBucketsExactlyAsTheDefaultMap(int shards)
        {
            int next = 0;
            for (int shard = 0; shard < shards; shard++)
            {
                (short lo, short hi) = OrphanChecker.BucketRange(shard, shards);

                Assert.Equal(next, lo);
                Assert.Equal(shard, PlacementHash.ShardForBucket(lo, shards));
                Assert.Equal(shard, PlacementHash.ShardForBucket(hi, shards));
                if (hi + 1 < PlacementHash.BucketCount)
                {
                    Assert.Equal(shard + 1, PlacementHash.ShardForBucket(hi + 1, shards));
                }

                next = hi + 1;
            }

            Assert.Equal(PlacementHash.BucketCount, next);
        }
    }
}
