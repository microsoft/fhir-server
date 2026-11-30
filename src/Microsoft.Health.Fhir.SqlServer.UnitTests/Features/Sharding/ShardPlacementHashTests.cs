// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    public class ShardPlacementHashTests
    {
        // Golden vectors computed independently with the Python xxhash package: xxh64_intdigest(UTF8(key), seed=0).
        // Offline data loaders must produce the same values.
        [Theory]
        [InlineData("", 17241709254077376921UL, 10649)]
        [InlineData("a", 15154266338359012955UL, 11867)]
        [InlineData("123", 4353148100880623749UL, 10373)]
        [InlineData("example", 16640137846744947806UL, 7262)]
        [InlineData("Patient/123", 11591526511927689617UL, 401)]
        [InlineData("Observation/obs-1", 41886377718584798UL, 5598)]
        [InlineData("Organization/org-1", 12310530816787823250UL, 14994)]
        [InlineData("pat-\u00e9\u00e8", 3791468412374668669UL, 5501)]
        [InlineData("\U0001F600", 10386911163046198144UL, 15232)]
        [InlineData("PAT-1", 776626897162911838UL, 94)]
        [InlineData("pat-1", 12181053253757169610UL, 12234)]
        public void GivenAKey_WhenHashed_ThenTheGoldenVectorIsReturned(string key, ulong expectedHash, short expectedBucket)
        {
            Assert.Equal(expectedHash, ShardPlacementHash.Hash(key));
            Assert.Equal(expectedBucket, ShardPlacementHash.GetBucket(key));
        }

        [Theory]
        [InlineData('x', 64, 12209647633310896494UL, 4462)]
        [InlineData('y', 200, 16103514290154737919UL, 4351)]
        public void GivenALongKey_WhenHashed_ThenTheGoldenVectorIsReturned(char character, int length, ulong expectedHash, short expectedBucket)
        {
            string key = new string(character, length);

            Assert.Equal(expectedHash, ShardPlacementHash.Hash(key));
            Assert.Equal(expectedBucket, ShardPlacementHash.GetBucket(key));
        }

        [Fact]
        public void GivenAPatientId_WhenGettingItsBucket_ThenTheIdAloneIsHashed()
        {
            Assert.Equal(ShardPlacementHash.GetBucket("123"), ShardPlacementHash.GetPatientBucket("123"));
        }

        [Fact]
        public void GivenAHashedResource_WhenGettingItsBucket_ThenTypeSlashIdIsHashed()
        {
            Assert.Equal((short)401, ShardPlacementHash.GetResourceBucket("Patient", "123"));
        }

        [Fact]
        public void GivenIdsDifferingOnlyInCase_WhenHashed_ThenTheBucketsDiffer()
        {
            Assert.NotEqual(ShardPlacementHash.GetPatientBucket("PAT-1"), ShardPlacementHash.GetPatientBucket("pat-1"));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(7)]
        [InlineData(ShardPlacementHash.MaxBucketCount)]
        public void GivenABucketCount_WhenGettingBuckets_ThenTheyAreInRange(int bucketCount)
        {
            for (int i = 0; i < 1000; i++)
            {
                short bucket = ShardPlacementHash.GetBucket($"id-{i}", bucketCount);
                Assert.InRange(bucket, 0, bucketCount - 1);
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(ShardPlacementHash.MaxBucketCount + 1)]
        public void GivenAnInvalidBucketCount_WhenGettingABucket_ThenItThrows(int bucketCount)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => ShardPlacementHash.GetBucket("a", bucketCount));
        }
    }
}
