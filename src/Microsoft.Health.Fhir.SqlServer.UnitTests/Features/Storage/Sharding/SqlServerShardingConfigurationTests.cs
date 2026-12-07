// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Transactions;
using Microsoft.Extensions.Configuration;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class SqlServerShardingConfigurationTests
    {
        [Fact]
        public void GivenDefaultConfiguration_WhenInspected_ThenShardingIsDisabledWithSingleShard()
        {
            // Arrange & Act
            var config = new SqlServerShardingConfiguration();

            // Assert
            Assert.False(config.Enabled);
            Assert.Equal(1, config.ShardCount);
            Assert.Equal(1, config.EffectiveShardCount);
            Assert.False(config.UseSeparateShardConnections);
            Assert.Empty(config.ShardConnectionStrings);
            Assert.Null(config.ShardConnectionStringTemplate);
            Assert.Equal(ShardTransactionMode.None, config.TransactionMode);
            Assert.Equal(TimeSpan.FromMinutes(5), config.ElasticTransactionTimeout);
            Assert.Equal(Elastic2PCShardExecutionMode.Sequential, config.Elastic2PCShardExecution);
        }

        [Fact]
        public void GivenShardingDisabled_WhenResolvingShardConnectionString_ThenReturnsFallbackForShardZeroAndThrowsForOthers()
        {
            // Arrange
            const string controlConnectionString = "Server=ctrl.database.windows.net;Database=fhir_ctrl;";
            var config = new SqlServerShardingConfiguration
            {
                Enabled = false,
                ShardCount = 8,
                ShardConnectionStringTemplate = "Server=s.database.windows.net;Database=shard_{0:D3};",
            };

            // Act
            string resolved = config.GetShardConnectionString(0, controlConnectionString);

            // Assert
            Assert.Equal(controlConnectionString, resolved);
            Assert.Throws<ArgumentOutOfRangeException>(() => config.GetShardConnectionString(1, controlConnectionString));
            Assert.Throws<ArgumentOutOfRangeException>(() => config.GetShardConnectionString(-1, controlConnectionString));
        }

        [Fact]
        public void GivenExplicitShardConnectionStrings_WhenResolving_ThenReturnsMatchingShardConnectionString()
        {
            // Arrange
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 3,
                ShardConnectionStringTemplate = "Server=ignored;Database=ignored_{0};",
            };
            config.ShardConnectionStrings.Add("Server=s0;Database=db0;");
            config.ShardConnectionStrings.Add("Server=s1;Database=db1;");
            config.ShardConnectionStrings.Add("Server=s2;Database=db2;");

            // Act & Assert
            Assert.True(config.UseSeparateShardConnections);
            Assert.Equal("Server=s0;Database=db0;", config.GetShardConnectionString(0));
            Assert.Equal("Server=s1;Database=db1;", config.GetShardConnectionString(1));
            Assert.Equal("Server=s2;Database=db2;", config.GetShardConnectionString(2));
            Assert.Throws<ArgumentOutOfRangeException>(() => config.GetShardConnectionString(3));
        }

        [Fact]
        public void GivenShardConnectionStringTemplate_WhenResolvingAcross32Shards_ThenFormatsEachShardId()
        {
            // Arrange
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 32,
                ShardConnectionStringTemplate = "Server=sql.database.windows.net;Database=shard_{0:D3};Encrypt=True;",
            };

            // Act & Assert
            Assert.True(config.UseSeparateShardConnections);
            Assert.Equal("Server=sql.database.windows.net;Database=shard_000;Encrypt=True;", config.GetShardConnectionString(0));
            Assert.Equal("Server=sql.database.windows.net;Database=shard_007;Encrypt=True;", config.GetShardConnectionString(7));
            Assert.Equal("Server=sql.database.windows.net;Database=shard_031;Encrypt=True;", config.GetShardConnectionString(31));
        }

        [Fact]
        public void GivenShardingEnabledWithNoSeparateConnections_WhenResolvingWithFallback_ThenReturnsFallbackConnectionString()
        {
            // Arrange
            const string controlConnectionString = "Server=ctrl;Database=fhir;";
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 1,
            };

            // Act
            string resolved = config.GetShardConnectionString(0, controlConnectionString);

            // Assert
            Assert.False(config.UseSeparateShardConnections);
            Assert.Equal(controlConnectionString, resolved);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-2)]
        public void GivenShardingEnabledWithInvalidShardCount_WhenValidating_ThenThrowsInvalidOperationException(int shardCount)
        {
            // Arrange
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
            };

            // Act & Assert
            Assert.Throws<InvalidOperationException>(() => config.Validate());
        }

        [Fact]
        public void GivenFewerExplicitConnectionStringsThanShardCount_WhenValidating_ThenThrowsInvalidOperationException()
        {
            // Arrange
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 4,
            };
            config.ShardConnectionStrings.Add("Server=s0;Database=db0;");
            config.ShardConnectionStrings.Add("Server=s1;Database=db1;");

            // Act & Assert
            Assert.Throws<InvalidOperationException>(() => config.Validate());
        }

        [Fact]
        public void GivenWhitespaceExplicitConnectionString_WhenValidating_ThenThrowsInvalidOperationException()
        {
            // Arrange
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 2,
            };
            config.ShardConnectionStrings.Add("Server=s0;Database=db0;");
            config.ShardConnectionStrings.Add("   ");

            // Act & Assert
            Assert.Throws<InvalidOperationException>(() => config.Validate());
        }

        [Fact]
        public void GivenConfigurationSection_WhenBound_ThenPopulatesAllProperties()
        {
            // Arrange
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["SqlServer:Sharding:Enabled"] = "true",
                    ["SqlServer:Sharding:ShardCount"] = "2",
                    ["SqlServer:Sharding:ShardConnectionStrings:0"] = "Server=s0;Database=shard_000;",
                    ["SqlServer:Sharding:ShardConnectionStrings:1"] = "Server=s1;Database=shard_001;",
                    ["SqlServer:Sharding:ShardConnectionStringTemplate"] = "Server=s;Database=shard_{0:D3};",
                    ["SqlServer:Sharding:TransactionMode"] = "Elastic2PC",
                    ["SqlServer:Sharding:Elastic2PCShardExecution"] = "Parallel",
                    ["SqlServer:Sharding:ElasticTransactionTimeout"] = "00:02:30",
                })
                .Build();
            var config = new SqlServerShardingConfiguration();

            // Act
            configuration.GetSection(SqlServerShardingConfiguration.SectionName).Bind(config);

            // Assert
            Assert.True(config.Enabled);
            Assert.Equal(2, config.ShardCount);
            Assert.Equal(2, config.ShardConnectionStrings.Count);
            Assert.Equal("Server=s0;Database=shard_000;", config.GetShardConnectionString(0));
            Assert.Equal("Server=s1;Database=shard_001;", config.GetShardConnectionString(1));
            Assert.Equal("Server=s;Database=shard_{0:D3};", config.ShardConnectionStringTemplate);
            Assert.Equal(ShardTransactionMode.Elastic2PC, config.TransactionMode);
            Assert.Equal(Elastic2PCShardExecutionMode.Parallel, config.Elastic2PCShardExecution);
            Assert.Equal(TimeSpan.FromSeconds(150), config.ElasticTransactionTimeout);
        }

        [Fact]
        public void GivenNonPositiveElasticTransactionTimeout_WhenValidating_ThenThrowsInvalidOperationException()
        {
            // Arrange
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 2,
                TransactionMode = ShardTransactionMode.Elastic2PC,
                ElasticTransactionTimeout = TimeSpan.Zero,
            };

            // Act & Assert
            Assert.Throws<InvalidOperationException>(() => config.Validate());
        }

        [Fact]
        public void GivenElasticTransactionTimeoutExceedingMaximumTimeout_WhenValidating_ThenThrowsInvalidOperationException()
        {
            // Arrange
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 2,
                TransactionMode = ShardTransactionMode.Elastic2PC,
                ElasticTransactionTimeout = TransactionManager.MaximumTimeout + TimeSpan.FromMinutes(1),
            };

            // Act & Assert
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => config.Validate());
            Assert.Contains("MaximumTimeout", ex.Message);
        }

        [Fact]
        public void GivenUndefinedTransactionMode_WhenValidating_ThenThrowsInvalidOperationException()
        {
            // Arrange
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 2,
                TransactionMode = (ShardTransactionMode)999,
            };

            // Act & Assert
            Assert.Throws<InvalidOperationException>(() => config.Validate());
        }

        [Fact]
        public void GivenUndefinedElastic2PCShardExecution_WhenValidating_ThenThrowsInvalidOperationException()
        {
            // Arrange
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 2,
                TransactionMode = ShardTransactionMode.Elastic2PC,
                Elastic2PCShardExecution = (Elastic2PCShardExecutionMode)999,
            };

            // Act & Assert
            Assert.Throws<InvalidOperationException>(() => config.Validate());
        }
    }
}
