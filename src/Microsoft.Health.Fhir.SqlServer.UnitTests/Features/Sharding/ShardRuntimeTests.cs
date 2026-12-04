// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Medino;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Messages.CapabilityStatement;
using Microsoft.Health.Fhir.Core.Messages.Reindex;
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
        public void GivenShardingIsEnabled_WhenRegistering_ThenOperationsThatNeedSurrogateIdRangesAreTurnedOff()
        {
            var operations = new OperationsConfiguration();
            operations.Export.Enabled = true;
            operations.Reindex.Enabled = true;
            operations.BulkUpdate.Enabled = true;
            operations.BulkDelete.Enabled = true;
            operations.Import.Enabled = true;

            var services = new ServiceCollection();
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(operations));
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(operations.Export));
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(operations.Reindex));
            IFhirServerBuilder builder = Substitute.For<IFhirServerBuilder>();
            builder.Services.Returns(services);
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["SqlServer:Sharding:Enabled"] = "true",
                    ["SqlServer:Sharding:Shards:0:Id"] = "0",
                    ["SqlServer:Sharding:Shards:0:ConnectionString"] = "Server=shard0",
                })
                .Build();

            builder.AddSqlServerSharding(configuration);

            using ServiceProvider provider = services.BuildServiceProvider();
            OperationsConfiguration registered = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<OperationsConfiguration>>().Value;
            Assert.False(registered.Export.Enabled);
            Assert.True(registered.Reindex.Enabled);
            Assert.False(registered.BulkUpdate.Enabled);
            Assert.False(provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<ExportJobConfiguration>>().Value.Enabled);
            Assert.True(provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<ReindexJobConfiguration>>().Value.Enabled);
            Assert.True(registered.BulkDelete.Enabled);
            Assert.True(registered.Import.Enabled);
            Assert.Equal(
                new[] { "export", "reindex (bulk jobs)", "bulk-update" },
                provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<ShardingConfiguration>>().Value.DisabledOperations);
        }

        [Fact]
        public async Task GivenShardingIsEnabled_WhenABulkReindexJobIsRequested_ThenItIsRejectedWithoutReachingTheHandler()
        {
            var operations = new OperationsConfiguration();
            operations.Reindex.Enabled = true;
            var services = new ServiceCollection();
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(operations));
            IFhirServerBuilder builder = Substitute.For<IFhirServerBuilder>();
            builder.Services.Returns(services);
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["SqlServer:Sharding:Enabled"] = "true",
                    ["SqlServer:Sharding:Shards:0:Id"] = "0",
                    ["SqlServer:Sharding:Shards:0:ConnectionString"] = "Server=shard0",
                })
                .Build();
            builder.AddSqlServerSharding(configuration);
            using ServiceProvider provider = services.BuildServiceProvider();
            IPipelineBehavior<CreateReindexRequest, CreateReindexResponse> behavior = Assert.Single(provider.GetServices<IPipelineBehavior<CreateReindexRequest, CreateReindexResponse>>());
            bool nextCalled = false;

            await Assert.ThrowsAsync<RequestNotValidException>(() => behavior.HandleAsync(
                new CreateReindexRequest(Array.Empty<string>(), Array.Empty<string>()),
                () =>
                {
                    nextCalled = true;
                    return Task.FromResult<CreateReindexResponse>(null);
                },
                CancellationToken.None));

            Assert.False(nextCalled);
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

            Assert.Equal(25, ShardContextProvider.CloneForShard(catalog, "Server=shard3", 25).MaxPoolSize);
            Assert.Equal(77, catalog.MaxPoolSize);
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

        [Fact]
        public async Task GivenShardingBecameReady_WhenRefreshingTheCapabilityStatement_ThenInstantiatesIsRebuiltUnderABackgroundContext()
        {
            var mediator = Substitute.For<IMediator>();
            var contextAccessor = new FhirRequestContextAccessor();
            IFhirRequestContext contextAtPublish = null;
            mediator.PublishAsync(Arg.Any<RebuildCapabilityStatement>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    contextAtPublish = contextAccessor.RequestContext;
                    return Task.CompletedTask;
                });

            await ShardStartupService.RefreshCapabilityStatementAsync(mediator, contextAccessor, NullLogger.Instance, CancellationToken.None);

            await mediator.Received(1).PublishAsync(Arg.Is<RebuildCapabilityStatement>(n => n.Part == RebuildPart.Instantiates), Arg.Any<CancellationToken>());
            Assert.NotNull(contextAtPublish);
            Assert.True(contextAtPublish.IsBackgroundTask);
        }

        [Fact]
        public async Task GivenTheRebuildFails_WhenRefreshingTheCapabilityStatement_ThenStartupIsNotFailed()
        {
            var mediator = Substitute.For<IMediator>();
            mediator.PublishAsync(Arg.Any<RebuildCapabilityStatement>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new InvalidOperationException("search failed")));

            Exception ex = await Record.ExceptionAsync(() => ShardStartupService.RefreshCapabilityStatementAsync(
                mediator, new FhirRequestContextAccessor(), NullLogger.Instance, CancellationToken.None));

            Assert.Null(ex);
        }
    }
}
