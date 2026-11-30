// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.UnitTests
{
    public class PlacementHashTests
    {
        // Expected buckets come from an independent XXH64 implementation (Python xxhash, seed 0) modulo 16384.
        [Theory]
        [InlineData("", 10649)]
        [InlineData("abc", 2457)]
        [InlineData("example", 7262)]
        [InlineData("Patient/example", 1409)]
        [InlineData("Organization/1", 4591)]
        [InlineData("8f1b2c3d-0000-4000-8000-00000000abcd", 6210)]
        [InlineData("PATIENT-1", 11273)]
        [InlineData("patient-1", 7461)]
        public void GivenAKey_WhenBucketIsComputed_ThenItMatchesXxHash64ModBucketCount(string key, short expected)
        {
            Assert.Equal(expected, PlacementHash.ComputeBucket(key));
        }

        [Fact]
        public void GivenAResource_WhenBucketIsComputed_ThenTheKeyIsTypeSlashId()
        {
            Assert.Equal((short)4591, PlacementHash.BucketForResource("Organization", "1"));
            Assert.Equal((short)7262, PlacementHash.BucketForPatient("example"));
        }

        [Theory]
        [InlineData(0, 10, 0)]
        [InlineData(1638, 10, 0)]
        [InlineData(1639, 10, 1)]
        [InlineData(10649, 10, 6)]
        [InlineData(16383, 10, 9)]
        [InlineData(8191, 2, 0)]
        [InlineData(8192, 2, 1)]
        [InlineData(16383, 1, 0)]
        public void GivenABucket_WhenMappedToShards_ThenTheDefaultMapIsBucketTimesNDivBucketCount(int bucket, int shards, short expected)
        {
            Assert.Equal(expected, PlacementHash.ShardForBucket(bucket, shards));
        }
    }
}
