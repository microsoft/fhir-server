// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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

                ulong expectedHash = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
                int expectedShard = (int)(expectedHash % (ulong)shardCount);

                Assert.InRange(first, 0, shardCount - 1);
                Assert.Equal(expectedShard, first);
                Assert.Equal(first, second);
                Assert.Equal(first, fromSeparateInstance);
            }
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
