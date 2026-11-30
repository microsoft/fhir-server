// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Fhir.Core.Messages.Storage;
using Microsoft.Health.Fhir.Core.Registration;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    public class ShardRuntimeTests
    {
        [Fact]
        public void GivenShardingIsDisabled_WhenRegistering_ThenNoServicesAreAdded()
        {
            var services = new ServiceCollection();
            IFhirServerBuilder builder = Substitute.For<IFhirServerBuilder>();
            builder.Services.Returns(services);
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["SqlServer:Sharding:Enabled"] = "false",
                    ["SqlServer:Sharding:Shards:0:Id"] = "0",
                    ["SqlServer:Sharding:Shards:0:ConnectionString"] = "Server=shard0",
                })
                .Build();

            builder.AddSqlServerSharding(configuration);

            Assert.Empty(services);
        }

        [Fact]
        public void GivenShardingIsEnabled_WhenRegistering_ThenTheCatalogConnectionStringReplacesTheSqlConnectionString()
        {
            var services = new ServiceCollection();
            services.AddOptions();
            services.Configure<SqlServerDataStoreConfiguration>(c => c.ConnectionString = "Server=original");
            IFhirServerBuilder builder = Substitute.For<IFhirServerBuilder>();
            builder.Services.Returns(services);
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["SqlServer:Sharding:Enabled"] = "true",
                    ["SqlServer:Sharding:CatalogConnectionString"] = "Server=catalog",
                    ["SqlServer:Sharding:Shards:0:Id"] = "0",
                    ["SqlServer:Sharding:Shards:0:ConnectionString"] = "Server=shard0",
                })
                .Build();

            builder.AddSqlServerSharding(configuration);

            using ServiceProvider provider = services.BuildServiceProvider();
            Assert.Equal("Server=catalog", provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<SqlServerDataStoreConfiguration>>().Value.ConnectionString);
            Assert.Single(provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<ShardingConfiguration>>().Value.Shards);
        }

        [Fact]
        public void GivenCatalogSettings_WhenCloningForAShard_ThenTheConnectionChangesAndDatabaseCreationIsDisabled()
        {
#pragma warning disable CS0618 // Type or member is obsolete
            var catalog = new SqlServerDataStoreConfiguration
            {
                ConnectionString = "Server=catalog",
                Initialize = true,
                AllowDatabaseCreation = true,
                CommandTimeout = TimeSpan.FromSeconds(123),
                MaxPoolSize = 77,
            };

            SqlServerDataStoreConfiguration shard = ShardContextProvider.CloneForShard(catalog, "Server=shard3");

            Assert.Equal("Server=shard3", shard.ConnectionString);
            Assert.True(shard.Initialize);
            Assert.False(shard.AllowDatabaseCreation);
            Assert.Equal(TimeSpan.FromSeconds(123), shard.CommandTimeout);
            Assert.Equal(77, shard.MaxPoolSize);
            Assert.Equal("Server=catalog", catalog.ConnectionString);
#pragma warning restore CS0618 // Type or member is obsolete
        }

        [Fact]
        public void GivenAStringId_WhenBuildingTheMergeDocument_ThenItMatchesTheMergeDictionariesShape()
        {
            string json = ShardDictionarySynchronizer.BuildStringIdDocument("System", "http://loinc.org", 42);

            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement entry = Assert.Single(document.RootElement.GetProperty("System").EnumerateArray());
            Assert.Equal(42, entry.GetProperty("Id").GetInt32());
            Assert.Equal("http://loinc.org", entry.GetProperty("Value").GetString());
        }

        [Fact]
        public async Task GivenShardingIsNotReady_WhenWaitingPastTheTimeout_ThenServiceUnavailableIsThrown()
        {
            var readiness = new ShardReadiness();

            await Assert.ThrowsAsync<ServiceUnavailableException>(() => readiness.EnsureReadyAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None));
        }

        [Fact]
        public async Task GivenAWaitingRequest_WhenShardingBecomesReady_ThenTheWaitCompletes()
        {
            var readiness = new ShardReadiness();

            Task wait = readiness.EnsureReadyAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.False(wait.IsCompleted);
            readiness.SetReady();

            await wait;
            Assert.True(readiness.IsReady);
        }

        [Fact]
        public async Task GivenTheCatalogModelIsInitialized_WhenNotified_ThenCatalogInitializedCompletes()
        {
            var readiness = new ShardReadiness();

            await readiness.HandleAsync(new StorageInitializedNotification(), CancellationToken.None);

            Assert.True(readiness.CatalogInitialized.IsCompletedSuccessfully);
            Assert.False(readiness.IsReady);
        }
    }
}
