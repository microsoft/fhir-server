// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class Sha256ShardRouterTests
    {
        public static TheoryData<string, int, int> GoldenShardAssignments => new()
        {
            // Pinned values. If any of these change, data already written to shards would be routed to the wrong shard.
            { "123", 2, 0 },
            { "123", 4, 2 },
            { "123", 8, 6 },
            { "123", 32, 6 },
            { "patient-0001", 2, 0 },
            { "patient-0001", 4, 0 },
            { "patient-0001", 32, 0 },
            { "a1b2c3d4-e5f6-4789-abcd-ef0123456789", 2, 0 },
            { "a1b2c3d4-e5f6-4789-abcd-ef0123456789", 4, 2 },
            { "a1b2c3d4-e5f6-4789-abcd-ef0123456789", 32, 2 },
            { "ZZZ", 2, 1 },
            { "ZZZ", 4, 1 },
            { "ZZZ", 32, 17 },
            { "patient-\u00fcml\u00e4ut", 2, 1 },
            { "patient-\u00fcml\u00e4ut", 4, 3 },
            { "patient-\u00fcml\u00e4ut", 32, 27 },
            { new string('f', 64), 2, 1 },
            { new string('f', 64), 4, 3 },
            { new string('f', 64), 32, 31 },
            { new string('x', 300), 2, 1 }, // Heap path (> 256 UTF-8 bytes)
            { new string('x', 300), 4, 1 },
            { new string('x', 300), 32, 13 },
        };

        [Fact]
        public void GivenShardingDisabled_WhenRoutingAnyResourceId_ThenAlwaysReturnsShardZero()
        {
            // Arrange
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration
            {
                Enabled = false,
                ShardCount = 16,
            }));

            // Act & Assert
            Assert.False(router.IsEnabled);
            Assert.Equal(1, router.ShardCount);
            Assert.Equal(0, router.GetShardId("patient-1"));
            Assert.Equal(0, router.GetShardId("observation-99999"));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(4)]
        [InlineData(8)]
        [InlineData(12)]
        [InlineData(32)]
        public void GivenEnabledRouter_WhenRoutingResourceIds_ThenShardIdIsDeterministicAndWithinBounds(int shardCount)
        {
            // Arrange
            var options = Options.Create(new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
            });
            var router1 = new Sha256ShardRouter(options);
            var router2 = new Sha256ShardRouter(options);
            string[] ids =
            {
                "123",
                "patient-0001",
                "a1b2c3d4-e5f6-4789-abcd-ef0123456789",
                new string('x', 300), // Exercises heap path (> 256 UTF-8 bytes)
            };

            // Act & Assert
            foreach (string id in ids)
            {
                int first = router1.GetShardId(id);
                int second = router1.GetShardId(id);
                int fromSeparateInstance = router2.GetShardId(id);

                Assert.InRange(first, 0, shardCount - 1);
                Assert.Equal(first, second);
                Assert.Equal(first, fromSeparateInstance);
            }
        }

        [Theory]
        [MemberData(nameof(GoldenShardAssignments))]
        public void GivenPinnedResourceId_WhenRouted_ThenMatchesGoldenShardId(string resourceId, int shardCount, int expectedShardId)
        {
            // Arrange
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
            }));

            // Act
            int shardId = router.GetShardId(resourceId);

            // Assert
            Assert.Equal(expectedShardId, shardId);
        }

        [Theory]
        [InlineData(8)]
        [InlineData(32)]
        public void GivenManySequentialResourceIds_WhenRouted_ThenDistributesUniformlyAcrossAllShards(int shardCount)
        {
            // Arrange
            const int totalResources = 10000;
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
            }));
            var counts = new int[shardCount];

            // Act
            for (int i = 0; i < totalResources; i++)
            {
                int shardId = router.GetShardId(string.Format(CultureInfo.InvariantCulture, "patient-{0:D6}", i));
                counts[shardId]++;
            }

            // Assert
            double expectedPerShard = (double)totalResources / shardCount;
            for (int shardId = 0; shardId < shardCount; shardId++)
            {
                Assert.InRange(counts[shardId], expectedPerShard * 0.7, expectedPerShard * 1.3);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void GivenNullOrEmptyResourceId_WhenRouting_ThenThrowsArgumentException(string resourceId)
        {
            // Arrange
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 4,
            }));

            // Act & Assert
            Assert.ThrowsAny<ArgumentException>(() => router.GetShardId(resourceId));
        }
    }
}
