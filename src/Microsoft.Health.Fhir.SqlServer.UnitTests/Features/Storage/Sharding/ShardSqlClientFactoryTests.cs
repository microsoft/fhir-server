// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Registration;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class ShardSqlClientFactoryTests
    {
        [Fact]
        public void GivenShardingDisabled_WhenResolvingClients_ThenDelegatesToControlDbServices()
        {
            // Arrange
            ISqlConnectionBuilder controlBuilder = Substitute.For<ISqlConnectionBuilder>();
            ISqlRetryService controlRetry = Substitute.For<ISqlRetryService>();
            var factory = CreateFactory(
                new SqlServerShardingConfiguration { Enabled = false, ShardCount = 4 },
                new SqlServerDataStoreConfiguration { ConnectionString = "Server=ctrl;Database=fhir_ctrl;" },
                controlBuilder,
                controlRetry);

            // Act & Assert
            Assert.False(factory.IsEnabled);
            Assert.Equal(1, factory.ShardCount);
            Assert.Same(controlBuilder, factory.GetConnectionBuilder(0));
            Assert.Same(controlRetry, factory.GetSqlRetryService(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => factory.GetConnectionBuilder(1));
            Assert.Throws<ArgumentOutOfRangeException>(() => factory.GetSqlRetryService(-1));
        }

        [Fact]
        public void GivenShardingEnabledWithTemplate_WhenResolvingClients_ThenCreatesAndCachesDistinctPerShardClients()
        {
            // Arrange
            ISqlConnectionBuilder controlBuilder = Substitute.For<ISqlConnectionBuilder>();
            ISqlRetryService controlRetry = Substitute.For<ISqlRetryService>();
            var shardingConfig = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 4,
                ShardConnectionStringTemplate = "Server=sql.database.windows.net;Database=shard_{0:D3};Encrypt=True;",
            };
            var baseSqlConfig = new SqlServerDataStoreConfiguration
            {
                ConnectionString = "Server=sql.database.windows.net;Database=fhir_ctrl;Encrypt=True;",
                CommandTimeout = TimeSpan.FromSeconds(120),
                StatementTimeout = TimeSpan.FromMinutes(5),
                MaxPoolSize = 200,
            };

            var factory = CreateFactory(shardingConfig, baseSqlConfig, controlBuilder, controlRetry);

            // Act
            ISqlConnectionBuilder shard0Builder = factory.GetConnectionBuilder(0);
            ISqlConnectionBuilder shard1Builder = factory.GetConnectionBuilder(1);
            ISqlConnectionBuilder shard3Builder = factory.GetConnectionBuilder(3);
            ISqlRetryService shard0Retry = factory.GetSqlRetryService(0);
            ISqlRetryService shard1Retry = factory.GetSqlRetryService(1);
            SqlStoreClient shard0Store = factory.GetStoreClient(0);
            SqlStoreClient shard1Store = factory.GetStoreClient(1);

            // Assert
            Assert.True(factory.IsEnabled);
            Assert.Equal(4, factory.ShardCount);

            Assert.NotSame(controlBuilder, shard0Builder);
            Assert.NotSame(shard0Builder, shard1Builder);
            Assert.Same(shard0Builder, factory.GetConnectionBuilder(0));

            Assert.Equal("shard_000", shard0Builder.DefaultDatabase);
            Assert.Equal("shard_001", shard1Builder.DefaultDatabase);
            Assert.Equal("shard_003", shard3Builder.DefaultDatabase);

            Assert.NotSame(controlRetry, shard0Retry);
            Assert.NotSame(shard0Retry, shard1Retry);
            Assert.Same(shard0Retry, factory.GetSqlRetryService(0));

            Assert.NotSame(shard0Store, shard1Store);
            Assert.Same(shard0Store, factory.GetStoreClient(0));

            Assert.Throws<ArgumentOutOfRangeException>(() => factory.GetConnectionBuilder(4));
        }

        [Fact]
        public void GivenControlDbConfiguration_WhenClonedForShard_ThenCopiesAuthTimeoutsAndPoolSettingsWithoutAutoInitialize()
        {
            // Arrange
            var source = new SqlServerDataStoreConfiguration
            {
                ConnectionString = "Server=ctrl;Database=fhir_ctrl;",
                Initialize = true,
                AllowDatabaseCreation = true,
                CommandTimeout = TimeSpan.FromSeconds(95),
                StatementTimeout = TimeSpan.FromMinutes(7),
                MaxPoolSize = 350,
                Region = "westus2",
            };
#pragma warning disable CS0618
            source.AuthenticationType = SqlServerAuthenticationType.ManagedIdentity;
            source.ManagedIdentityClientId = "11111111-2222-3333-4444-555555555555";
#pragma warning restore CS0618

            // Act
            SqlServerDataStoreConfiguration cloned = ShardSqlClientFactory.CloneConfigurationForShard(
                source,
                "Server=shard;Database=shard_002;");

            // Assert
            Assert.Equal("Server=shard;Database=shard_002;", cloned.ConnectionString);
            Assert.False(cloned.Initialize);
            Assert.False(cloned.AllowDatabaseCreation);
            Assert.Equal(TimeSpan.FromSeconds(95), cloned.CommandTimeout);
            Assert.Equal(TimeSpan.FromMinutes(7), cloned.StatementTimeout);
            Assert.Equal(350, cloned.MaxPoolSize);
            Assert.Equal("westus2", cloned.Region);
#pragma warning disable CS0618
            Assert.Equal(SqlServerAuthenticationType.ManagedIdentity, cloned.AuthenticationType);
            Assert.Equal("11111111-2222-3333-4444-555555555555", cloned.ManagedIdentityClientId);
#pragma warning restore CS0618
        }

        [Fact]
        public void GivenAddSqlServerRegistration_WhenShardingConfiguredInIConfiguration_ThenResolvesShardingServices()
        {
            // Arrange
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["SqlServer:ConnectionString"] = "Server=ctrl;Database=fhir_ctrl;Encrypt=True;",
                    ["SqlServer:Sharding:Enabled"] = "true",
                    ["SqlServer:Sharding:ShardCount"] = "2",
                    ["SqlServer:Sharding:ShardConnectionStringTemplate"] = "Server=shard;Database=shard_{0:D3};Encrypt=True;",
                })
                .Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging();
            services.Configure<CoreFeatureConfiguration>(_ => { });
            services.Configure<SqlRetryServiceOptions>(_ => { });

            IFhirServerBuilder fhirServerBuilder = Substitute.For<IFhirServerBuilder>();
            fhirServerBuilder.Services.Returns(services);

            // Act
            fhirServerBuilder.AddSqlServer(cfg => configuration.GetSection(SqlServerDataStoreConfiguration.SectionName).Bind(cfg));
            using ServiceProvider provider = services.BuildServiceProvider();

            var shardingOptions = provider.GetRequiredService<IOptions<SqlServerShardingConfiguration>>().Value;
            var router = provider.GetRequiredService<IShardRouter>();
            var factory = provider.GetRequiredService<IShardSqlClientFactory>();
            var coordinator = provider.GetRequiredService<IShardedMergeCoordinator>();

            // Assert
            Assert.True(shardingOptions.Enabled);
            Assert.Equal(2, shardingOptions.ShardCount);
            Assert.IsType<Sha256ShardRouter>(router);
            Assert.True(router.IsEnabled);
            Assert.Equal(2, router.ShardCount);
            Assert.IsType<ShardSqlClientFactory>(factory);
            Assert.Equal("shard_000", factory.GetConnectionBuilder(0).DefaultDatabase);
            Assert.Equal("shard_001", factory.GetConnectionBuilder(1).DefaultDatabase);
            Assert.IsType<ParallelIndependentShardMergeCoordinator>(coordinator);
        }

        [Fact]
        public void GivenAddSqlServerRegistration_WhenElastic2PCConfigured_ThenResolvesElasticTransactionShardMergeCoordinator()
        {
            // Arrange
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["SqlServer:ConnectionString"] = "Server=ctrl;Database=fhir_ctrl;Encrypt=True;",
                    ["SqlServer:Sharding:Enabled"] = "true",
                    ["SqlServer:Sharding:ShardCount"] = "2",
                    ["SqlServer:Sharding:TransactionMode"] = "Elastic2PC",
                    ["SqlServer:Sharding:ShardConnectionStringTemplate"] = "Server=shard;Database=shard_{0:D3};Encrypt=True;",
                })
                .Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging();
            services.Configure<CoreFeatureConfiguration>(_ => { });
            services.Configure<SqlRetryServiceOptions>(_ => { });

            IFhirServerBuilder fhirServerBuilder = Substitute.For<IFhirServerBuilder>();
            fhirServerBuilder.Services.Returns(services);

            // Act
            fhirServerBuilder.AddSqlServer(cfg => configuration.GetSection(SqlServerDataStoreConfiguration.SectionName).Bind(cfg));
            using ServiceProvider provider = services.BuildServiceProvider();

            var coordinator = provider.GetRequiredService<IShardedMergeCoordinator>();

            // Assert
            Assert.IsType<ElasticTransactionShardMergeCoordinator>(coordinator);
        }

        [Fact]
        public void GivenAddSqlServerRegistration_WhenShardingDisabledWithElastic2PCMode_ThenResolvesDefaultCoordinator()
        {
            // Arrange
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["SqlServer:ConnectionString"] = "Server=ctrl;Database=fhir_ctrl;Encrypt=True;",
                    ["SqlServer:Sharding:Enabled"] = "false",
                    ["SqlServer:Sharding:TransactionMode"] = "Elastic2PC",
                })
                .Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging();
            services.Configure<CoreFeatureConfiguration>(_ => { });
            services.Configure<SqlRetryServiceOptions>(_ => { });

            IFhirServerBuilder fhirServerBuilder = Substitute.For<IFhirServerBuilder>();
            fhirServerBuilder.Services.Returns(services);

            // Act
            fhirServerBuilder.AddSqlServer(cfg => configuration.GetSection(SqlServerDataStoreConfiguration.SectionName).Bind(cfg));
            using ServiceProvider provider = services.BuildServiceProvider();

            var coordinator = provider.GetRequiredService<IShardedMergeCoordinator>();

            // Assert
            Assert.IsType<ParallelIndependentShardMergeCoordinator>(coordinator);
        }

        [Fact]
        public void GivenConnectionStringWithEnlistFalse_WhenEnsuringEnlistEnabled_ThenSetsEnlistToTrue()
        {
            // Arrange
            const string disabledEnlist = "Server=shard;Database=shard_000;Enlist=false;";
            const string defaultEnlist = "Server=shard;Database=shard_001;";

            // Act
            string updated = ShardSqlClientFactory.EnsureEnlistEnabled(disabledEnlist);
            string untouched = ShardSqlClientFactory.EnsureEnlistEnabled(defaultEnlist);

            // Assert
            var parsed = new SqlConnectionStringBuilder(updated);
            Assert.True(parsed.Enlist);
            Assert.Equal("shard_000", parsed.InitialCatalog);
            Assert.Equal(defaultEnlist, untouched);
        }

        private static ShardSqlClientFactory CreateFactory(
            SqlServerShardingConfiguration shardingConfig,
            SqlServerDataStoreConfiguration baseSqlConfig,
            ISqlConnectionBuilder controlBuilder,
            ISqlRetryService controlRetry)
        {
            SqlRetryLogicBaseProvider retryProvider = SqlConfigurableRetryFactory.CreateFixedRetryProvider(new SqlClientRetryOptions().Settings);
            return new ShardSqlClientFactory(
                Options.Create(shardingConfig),
                Options.Create(baseSqlConfig),
                Options.Create(new SqlRetryServiceOptions()),
                new SqlRetryServiceDelegateOptions(),
                Options.Create(new CoreFeatureConfiguration()),
                controlBuilder,
                controlRetry,
                retryProvider,
                new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max),
                NullLoggerFactory.Instance);
        }
    }
}
