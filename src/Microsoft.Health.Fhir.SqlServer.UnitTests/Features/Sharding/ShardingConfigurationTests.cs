// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    public class ShardingConfigurationTests
    {
        [Fact]
        public void GivenShardingDisabled_WhenValidating_ThenNothingIsRequired()
        {
            new ShardingConfiguration().Validate();
        }

        [Fact]
        public void GivenAValidConfiguration_WhenValidating_ThenItPasses()
        {
            ShardingConfiguration configuration = Create(Shard(1), Shard(0));

            configuration.Validate();

            Assert.Equal(new short[] { 0, 1 }, ToIds(configuration.OrderShardsById()));
        }

        [Fact]
        public void GivenNoShards_WhenValidating_ThenItThrows()
        {
            Assert.Throws<InvalidOperationException>(() => Create().Validate());
        }

        [Fact]
        public void GivenDuplicateShardIds_WhenValidating_ThenItThrows()
        {
            Assert.Throws<InvalidOperationException>(() => Create(Shard(0), Shard(0)).Validate());
        }

        [Fact]
        public void GivenANegativeShardId_WhenValidating_ThenItThrows()
        {
            Assert.Throws<InvalidOperationException>(() => Create(Shard(-1)).Validate());
        }

        [Fact]
        public void GivenAShardWithoutAConnectionString_WhenValidating_ThenItThrows()
        {
            Assert.Throws<InvalidOperationException>(() => Create(new ShardConfiguration { Id = 0, ConnectionString = " " }).Validate());
        }

        [Fact]
        public void GivenAnOrphanCleanupGracePeriodWithinTheTransactionTimeoutAndRefreshThreshold_WhenValidating_ThenItThrows()
        {
            ShardingConfiguration configuration = Create(Shard(0));
            configuration.OrphanCleanupGracePeriodSeconds = configuration.CrossShardTransactionTimeoutSeconds + ShardingConfiguration.RoutingRowRefreshSeconds;

            Assert.Throws<InvalidOperationException>(() => configuration.Validate());

            configuration.OrphanCleanupGracePeriodSeconds++;
            configuration.Validate();
        }

        [Theory]
        [InlineData(SqlRetryService.MinimumMaxPoolSize - 1, false)]
        [InlineData(SqlRetryService.MinimumMaxPoolSize, true)]
        [InlineData(SqlRetryService.MaxPoolSizeLimit - 1, true)]
        [InlineData(SqlRetryService.MaxPoolSizeLimit, false)]
        public void GivenAShardMaxPoolSize_WhenValidating_ThenItMustBeAUsablePoolSize(int maxPoolSize, bool valid)
        {
            ShardingConfiguration configuration = Create(Shard(0));
            configuration.ShardMaxPoolSize = maxPoolSize;

            Exception exception = Record.Exception(() => configuration.Validate());

            Assert.Equal(valid, exception == null);
        }

        [Fact]
        public void GivenMoreShardsThanBuckets_WhenValidating_ThenItThrows()
        {
            ShardingConfiguration configuration = Create(Shard(0), Shard(1));
            configuration.BucketCount = 1;

            Assert.Throws<InvalidOperationException>(() => configuration.Validate());
        }

        [Fact]
        public void GivenAnInvalidBucketCount_WhenValidating_ThenItThrows()
        {
            ShardingConfiguration configuration = Create(Shard(0));
            configuration.BucketCount = 0;

            Assert.Throws<ArgumentOutOfRangeException>(() => configuration.Validate());
        }

        [Fact]
        public void GivenATypeThatIsReplicatedAndRuled_WhenValidating_ThenItThrows()
        {
            ShardingConfiguration configuration = Create(Shard(0));
            configuration.PlacementRules = new Dictionary<string, string> { { "Organization", "partOf" } };

            Assert.Throws<InvalidOperationException>(() => configuration.Validate());
        }

        private static ShardingConfiguration Create(params ShardConfiguration[] shards)
        {
            var configuration = new ShardingConfiguration { Enabled = true };
            foreach (ShardConfiguration shard in shards)
            {
                configuration.Shards.Add(shard);
            }

            return configuration;
        }

        private static ShardConfiguration Shard(short id) => new ShardConfiguration { Id = id, ConnectionString = $"Server=s{id};" };

        private static short[] ToIds(IReadOnlyList<ShardConfiguration> shards)
        {
            var ids = new short[shards.Count];
            for (int i = 0; i < shards.Count; i++)
            {
                ids[i] = shards[i].Id;
            }

            return ids;
        }
    }
}
