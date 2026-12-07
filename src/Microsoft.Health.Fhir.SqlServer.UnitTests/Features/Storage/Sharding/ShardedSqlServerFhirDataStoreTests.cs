// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Medino;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Extensions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    [Collection(Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.ModelInfoProviderSerialCollection.Name)]
    public class ShardedSqlServerFhirDataStoreTests : IClassFixture<ModelInfoProviderFixture>
    {
        [Fact]
        public async Task GivenShardingDisabled_WhenGettingAndDeletingResource_ThenOnlyControlDbIsCalled()
        {
            // Arrange
            ISqlRetryService controlRetry = CreateMockRetryService();
            IShardSqlClientFactory shardFactory = Substitute.For<IShardSqlClientFactory>();
            IShardedMergeCoordinator coordinator = Substitute.For<IShardedMergeCoordinator>();
            var disabledRouter = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration { Enabled = false, ShardCount = 4 }));

            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, disabledRouter, shardFactory, coordinator);
            var key = new ResourceKey("Patient", "patient-123");

            // Act
            await dataStore.GetAsync(key, CancellationToken.None);
            await dataStore.HardDeleteAsync(key, keepCurrentVersion: false, allowPartialSuccess: false, CancellationToken.None);

            // Assert
            await controlRetry.Received(1).ExecuteReaderAsync(
                Arg.Is<SqlCommand>(c => c.CommandText == "dbo.GetResources"),
                Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>());

            await controlRetry.Received(1).ExecuteSql(
                Arg.Is<SqlCommand>(c => c.CommandText == "dbo.HardDeleteResource"),
                Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>());

            shardFactory.DidNotReceive().GetSqlRetryService(Arg.Any<int>());
            await coordinator.DidNotReceive().ExecuteAsync(
                Arg.Any<IReadOnlyList<ShardBatch<ResourceWrapperOperation>>>(),
                Arg.Any<Func<ShardBatch<ResourceWrapperOperation>, ShardMergeContext, CancellationToken, Task<MergeOutcome>>>(),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenShardingEnabled_WhenGettingAndHardDeletingSingleResource_ThenRoutesOnlyToOwningShard()
        {
            // Arrange
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration { Enabled = true, ShardCount = 4 }));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, 4).Select(_ => CreateMockRetryService()).ToArray();
            IShardSqlClientFactory shardFactory = CreateMockShardFactory(shardRetries);

            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, shardFactory, new ParallelIndependentShardMergeCoordinator());
            var key = new ResourceKey("Patient", "patient-route-test");
            int expectedShard = router.GetShardId(key.Id);

            // Act
            await dataStore.GetAsync(key, CancellationToken.None);
            await dataStore.HardDeleteAsync(key, keepCurrentVersion: true, allowPartialSuccess: false, CancellationToken.None);

            // Assert
            await shardRetries[expectedShard].Received(1).ExecuteReaderAsync(
                Arg.Is<SqlCommand>(c => c.CommandText == "dbo.GetResources"),
                Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>());

            await shardRetries[expectedShard].Received(1).ExecuteSql(
                Arg.Is<SqlCommand>(c => c.CommandText == "dbo.HardDeleteResource"),
                Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>());

            await controlRetry.DidNotReceive().ExecuteReaderAsync(
                Arg.Is<SqlCommand>(c => c.CommandText == "dbo.GetResources"),
                Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>());

            for (int i = 0; i < shardRetries.Length; i++)
            {
                if (i == expectedShard)
                {
                    continue;
                }

                await shardRetries[i].DidNotReceive().ExecuteReaderAsync(
                    Arg.Any<SqlCommand>(),
                    Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>());
            }
        }

        [Fact]
        public async Task GivenShardingEnabled_WhenMergingMultiShardBatch_ThenPartitionsAndDispatchesToEachTouchedShardInParallel()
        {
            // Arrange
            const int shardCount = 4;
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration { Enabled = true, ShardCount = shardCount }));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(i => CreateMockRetryService(baseTransactionId: (i + 1) * 100000L)).ToArray();
            IShardSqlClientFactory shardFactory = CreateMockShardFactory(shardRetries);

            var observedBatches = new ConcurrentBag<(int ShardId, int Count)>();
            var innerCoordinator = new ParallelIndependentShardMergeCoordinator();
            IShardedMergeCoordinator spyCoordinator = Substitute.For<IShardedMergeCoordinator>();
            spyCoordinator.ExecuteAsync(
                    Arg.Any<IReadOnlyList<ShardBatch<ResourceWrapperOperation>>>(),
                    Arg.Any<Func<ShardBatch<ResourceWrapperOperation>, ShardMergeContext, CancellationToken, Task<MergeOutcome>>>(),
                    Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var batches = callInfo.ArgAt<IReadOnlyList<ShardBatch<ResourceWrapperOperation>>>(0);
                    foreach (var b in batches)
                    {
                        observedBatches.Add((b.ShardId, b.Items.Count));
                    }

                    var op = callInfo.ArgAt<Func<ShardBatch<ResourceWrapperOperation>, ShardMergeContext, CancellationToken, Task<MergeOutcome>>>(1);
                    var ct = callInfo.ArgAt<CancellationToken>(2);
                    return innerCoordinator.ExecuteAsync(batches, op, ct);
                });

            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, shardFactory, spyCoordinator);

            // Pick one resource ID guaranteed to land on each of the 4 shards.
            List<string> resourceIds = FindResourceIdsForAllShards(router, shardCount);
            List<ResourceWrapperOperation> operations = resourceIds
                .Select(id => CreateResourceWrapperOperation(id))
                .ToList();

            // Act
            MergeOutcome outcome = await dataStore.MergeAsync(operations, CancellationToken.None);

            // Assert
            Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
            Assert.Equal(shardCount, outcome.Count);
            Assert.Equal(shardCount, observedBatches.Count);

            for (int shardId = 0; shardId < shardCount; shardId++)
            {
                await shardRetries[shardId].Received(1).ExecuteSql(
                    Arg.Is<SqlCommand>(c => c.CommandText == "dbo.MergeResourcesBeginTransaction"),
                    Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>(),
                    Arg.Any<bool>(),
                    Arg.Any<string>());

                await shardRetries[shardId].Received(1).ExecuteSql(
                    Arg.Is<SqlCommand>(c => c.CommandText == "dbo.MergeResources"),
                    Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>(),
                    Arg.Any<bool>(),
                    Arg.Any<string>());
            }

            // Control DB must NOT receive shard resource merges.
            await controlRetry.DidNotReceive().ExecuteSql(
                Arg.Is<SqlCommand>(c => c.CommandText == "dbo.MergeResources"),
                Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>());
        }

        [Fact]
        public async Task GivenShardingEnabled_WhenImportingResourcesAcrossShards_ThenPartitionsAndWritesEachShardIndependently()
        {
            // Arrange
            const int shardCount = 4;
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration { Enabled = true, ShardCount = shardCount }));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(i => CreateMockRetryService(baseTransactionId: (i + 1) * 200000L)).ToArray();
            IShardSqlClientFactory shardFactory = CreateMockShardFactory(shardRetries);
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, shardFactory, new ParallelIndependentShardMergeCoordinator());

            List<string> resourceIds = FindResourceIdsForAllShards(router, shardCount);
            List<ImportResource> importResources = resourceIds
                .Select((id, idx) => new ImportResource(idx, idx * 100, 100, keepLastUpdated: false, keepVersion: false, isDeleted: false, CreateResourceWrapper(id)))
                .ToList();

            // Act
            (IReadOnlyList<string> errors, long? databaseMilliseconds, IReadOnlyList<OverlongReferenceIdCount> overlongRefIds) =
                await dataStore.ImportResourcesAsync(importResources, ImportMode.InitialLoad, allowNegativeVersions: false, eventualConsistency: true, CancellationToken.None);

            // Assert
            Assert.Empty(errors);
            Assert.NotNull(databaseMilliseconds);
            Assert.Empty(overlongRefIds);

            for (int shardId = 0; shardId < shardCount; shardId++)
            {
                await shardRetries[shardId].Received(1).ExecuteSql(
                    Arg.Is<SqlCommand>(c => c.CommandText == "dbo.MergeResources"),
                    Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>(),
                    Arg.Any<bool>(),
                    Arg.Any<string>());
            }

            await controlRetry.DidNotReceive().ExecuteSql(
                Arg.Is<SqlCommand>(c => c.CommandText == "dbo.MergeResources"),
                Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>());
        }

        private static List<string> FindResourceIdsForAllShards(IShardRouter router, int shardCount)
        {
            var byShard = new Dictionary<int, string>();
            int candidate = 0;
            while (byShard.Count < shardCount)
            {
                string id = $"patient-{candidate++}";
                int shardId = router.GetShardId(id);
                byShard.TryAdd(shardId, id);
            }

            return Enumerable.Range(0, shardCount).Select(s => byShard[s]).ToList();
        }

        private static IShardSqlClientFactory CreateMockShardFactory(ISqlRetryService[] shardRetries)
        {
            IShardSqlClientFactory factory = Substitute.For<IShardSqlClientFactory>();
            factory.IsEnabled.Returns(true);
            factory.ShardCount.Returns(shardRetries.Length);
            factory.GetSqlRetryService(Arg.Any<int>()).Returns(callInfo => shardRetries[callInfo.Arg<int>()]);
            return factory;
        }

        private static ISqlRetryService CreateMockRetryService(long baseTransactionId = 10000L)
        {
            ISqlRetryService retryService = Substitute.For<ISqlRetryService>();

            retryService.ExecuteReaderAsync(
                    Arg.Any<SqlCommand>(),
                    Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>())
                .Returns(Task.FromResult<IReadOnlyList<ResourceWrapper>>(Array.Empty<ResourceWrapper>()));

            retryService.ExecuteSql(
                    Arg.Any<SqlCommand>(),
                    Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>(),
                    Arg.Any<bool>(),
                    Arg.Any<string>())
                .Returns(callInfo =>
                {
                    SqlCommand cmd = callInfo.ArgAt<SqlCommand>(0);
                    if (cmd.CommandText == "dbo.MergeResourcesBeginTransaction")
                    {
                        cmd.Parameters["@TransactionId"].Value = baseTransactionId;
                        cmd.Parameters["@SequenceRangeFirstValue"].Value = 0;
                    }

                    return Task.CompletedTask;
                });

            return retryService;
        }

        private static SqlServerFhirDataStore CreateDataStore(
            ISqlRetryService controlSqlRetryService,
            IShardRouter shardRouter,
            IShardSqlClientFactory shardSqlClientFactory,
            IShardedMergeCoordinator shardedMergeCoordinator)
        {
            var schemaInformation = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max)
            {
                Current = SchemaVersionConstants.Max,
            };

            SqlServerFhirModel model = CreateInitializedModel(schemaInformation, controlSqlRetryService);
            var storeClient = new SqlStoreClient(controlSqlRetryService, NullLogger<SqlStoreClient>.Instance, schemaInformation);

            ISqlConnectionBuilder connectionBuilder = Substitute.For<ISqlConnectionBuilder>();
            SqlRetryLogicBaseProvider retryProvider = SqlConfigurableRetryFactory.CreateFixedRetryProvider(new SqlClientRetryOptions().Settings);
            var sqlConfig = Options.Create(new SqlServerDataStoreConfiguration { ConnectionString = "Server=ctrl;Database=fhir_ctrl;" });
            var sqlTransactionHandler = new SqlTransactionHandler();
            var connectionWrapperFactory = new SqlConnectionWrapperFactory(sqlTransactionHandler, connectionBuilder, retryProvider, sqlConfig);

            var requestContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            var bundleOrchestrator = Substitute.For<IBundleOrchestrator>();
            var importErrorSerializer = Substitute.For<IImportErrorSerializer>();
            var resourceWrapperFactory = Substitute.For<IResourceWrapperFactory>();

            return new SqlServerFhirDataStore(
                model,
                new SearchParameterToSearchValueTypeMap(),
                Options.Create(new CoreFeatureConfiguration()),
                bundleOrchestrator,
                controlSqlRetryService,
                connectionWrapperFactory,
                sqlTransactionHandler,
                new CompressedRawResourceConverter(),
                NullLogger<SqlServerFhirDataStore>.Instance,
                schemaInformation,
                ModelInfoProvider.Instance,
                requestContextAccessor,
                importErrorSerializer,
                storeClient,
                resourceWrapperFactory,
                shardRouter,
                shardSqlClientFactory,
                shardedMergeCoordinator);
        }

        private static SqlServerFhirModel CreateInitializedModel(SchemaInformation schemaInformation, ISqlRetryService sqlRetryService)
        {
            ISearchParameterDefinitionManager searchParamManager = Substitute.For<ISearchParameterDefinitionManager>();
            ISearchParameterStatusDataStore statusStore = Substitute.For<ISearchParameterStatusDataStore>();
            FilebasedSearchParameterStatusDataStore.Resolver resolver = () => statusStore;
            var sqlTransactionHandler = new SqlTransactionHandler();
            ISqlConnectionBuilder connectionBuilder = Substitute.For<ISqlConnectionBuilder>();
            SqlRetryLogicBaseProvider retryProvider = SqlConfigurableRetryFactory.CreateFixedRetryProvider(new SqlClientRetryOptions().Settings);
            var sqlConfig = Options.Create(new SqlServerDataStoreConfiguration { ConnectionString = "Server=ctrl;Database=fhir_ctrl;" });
            var factory = new SqlConnectionWrapperFactory(sqlTransactionHandler, connectionBuilder, retryProvider, sqlConfig);

            var model = new SqlServerFhirModel(
                schemaInformation,
                searchParamManager,
                resolver,
                Options.Create(new SecurityConfiguration()),
                factory.CreateMockScopeProvider(),
                Substitute.For<IMediator>(),
                sqlRetryService,
                ResourceIdPolicy.Standard,
                NullLogger<SqlServerFhirModel>.Instance);

            // Populate minimal lookup dictionaries via reflection to mark model initialized without live SQL.
            typeof(SqlServerFhirModel).GetField("_highestInitializedVersion", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(model, SchemaVersionConstants.Max);
            typeof(SqlServerFhirModel).GetField("_resourceTypeToId", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(model, new Dictionary<string, short>(StringComparer.Ordinal) { ["Patient"] = 1 });
            typeof(SqlServerFhirModel).GetField("_resourceTypeIdToTypeName", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(model, new Dictionary<short, string> { [1] = "Patient" });
            typeof(SqlServerFhirModel).GetField("_searchParamUriToId", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(model, new Dictionary<Uri, short>
                {
                    [SearchParameterNames.IdUri] = 1,
                    [SearchParameterNames.LastUpdatedUri] = 2,
                });
            typeof(SqlServerFhirModel).GetField("_claimNameToId", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(model, new Dictionary<string, byte>(StringComparer.Ordinal));
            typeof(SqlServerFhirModel).GetField("_compartmentTypeToId", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(model, new Dictionary<string, byte>());

            return model;
        }

        private static ResourceWrapper CreateResourceWrapper(string resourceId)
        {
            string json = $"{{\"resourceType\":\"Patient\",\"id\":\"{resourceId}\",\"meta\":{{\"versionId\":\"1\",\"lastUpdated\":\"2026-01-01T00:00:00.000+00:00\"}}}}";
            return new ResourceWrapper(
                resourceId,
                "1",
                "Patient",
                new RawResource(json, FhirResourceFormat.Json, isMetaSet: true),
                new ResourceRequest("PUT"),
                DateTimeOffset.UtcNow,
                deleted: false,
                searchIndices: Array.Empty<SearchIndexEntry>(),
                compartmentIndices: null,
                lastModifiedClaims: Array.Empty<KeyValuePair<string, string>>());
        }

        private static ResourceWrapperOperation CreateResourceWrapperOperation(string resourceId)
        {
            return new ResourceWrapperOperation(
                CreateResourceWrapper(resourceId),
                allowCreate: true,
                keepHistory: false,
                weakETag: null,
                requireETagOnUpdate: false,
                keepVersion: false,
                bundleResourceContext: null);
        }
    }
}
