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
using System.Transactions;
using Medino;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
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

        [Fact]
        public async Task GivenShardingEnabled_WhenMergingSearchParameterWithPendingStatus_ThenResourceAndStatusGoToControlDb()
        {
            // Arrange
            const int shardCount = 4;
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration { Enabled = true, ShardCount = shardCount }));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(_ => CreateMockRetryService()).ToArray();
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, CreateMockShardFactory(shardRetries), new ParallelIndependentShardMergeCoordinator());

            ResourceWrapperOperation searchParameter = CreateResourceWrapperOperation("custom-sp", "SearchParameter");
            searchParameter.PendingSearchParameterStatus = new ResourceSearchParameterStatus
            {
                Uri = new Uri("http://example.org/fhir/SearchParameter/custom-sp"),
                Status = SearchParameterStatus.Supported,
                LastUpdated = DateTimeOffset.UtcNow,
            };
            ResourceWrapperOperation patient = CreateResourceWrapperOperation("patient-with-sp");
            int patientShard = router.GetShardId(patient.Wrapper.ResourceId);

            // Act
            MergeOutcome outcome = await dataStore.MergeAsync(new[] { searchParameter, patient }, CancellationToken.None);

            // Assert
            Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
            Assert.Equal(2, outcome.Count);
            Assert.Equal(1, CountCommands(controlRetry, "dbo.MergeResourcesAndSearchParams"));
            Assert.Equal(0, CountCommands(controlRetry, "dbo.MergeResources"));
            Assert.Equal(1, CountCommands(shardRetries[patientShard], "dbo.MergeResources"));
            Assert.All(shardRetries, retry => Assert.Equal(0, CountCommands(retry, "dbo.MergeResourcesAndSearchParams")));
        }

        [Fact]
        public async Task GivenShardingEnabled_WhenGettingAndHardDeletingSearchParameter_ThenOnlyControlDbIsCalled()
        {
            // Arrange
            const int shardCount = 4;
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration { Enabled = true, ShardCount = shardCount }));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(_ => CreateMockRetryService()).ToArray();
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, CreateMockShardFactory(shardRetries), new ParallelIndependentShardMergeCoordinator());
            var key = new ResourceKey("SearchParameter", "custom-sp");

            // Act
            await dataStore.GetAsync(key, CancellationToken.None);
            await dataStore.GetAsync(new[] { key }, CancellationToken.None);
            await dataStore.HardDeleteAsync(key, keepCurrentVersion: false, allowPartialSuccess: false, CancellationToken.None);

            // Assert
            Assert.Equal(2, CountCommands(controlRetry, "dbo.GetResources"));
            Assert.Equal(1, CountCommands(controlRetry, "dbo.HardDeleteResource"));
            Assert.All(shardRetries, retry => Assert.Empty(retry.ReceivedCalls()));
        }

        [Fact]
        public async Task GivenShardingEnabled_WhenTransactionBundleSpansTwoShards_ThenRejectsBeforeWritingAnything()
        {
            // Arrange
            const int shardCount = 4;
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration { Enabled = true, ShardCount = shardCount }));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(_ => CreateMockRetryService()).ToArray();
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, CreateMockShardFactory(shardRetries), new ParallelIndependentShardMergeCoordinator());

            List<ResourceWrapperOperation> operations = FindResourceIdsForAllShards(router, shardCount)
                .Take(2)
                .Select(id => CreateResourceWrapperOperation(id))
                .ToList();

            // Act
            BadRequestException exception = await Assert.ThrowsAsync<BadRequestException>(
                () => dataStore.MergeAsync(operations, new MergeOptions(enlistTransaction: false, isBundleTransaction: true), CancellationToken.None));

            // Assert
            Assert.Equal(SqlServerFhirDataStore.ShardedTransactionSpansDatabasesMessage, exception.Message);
            Assert.All(shardRetries, retry => Assert.Empty(retry.ReceivedCalls()));
            Assert.Equal(0, CountCommands(controlRetry, "dbo.MergeResources"));
        }

        [Fact]
        public async Task GivenShardingEnabled_WhenTransactionBundleMixesSearchParameterAndShardResource_ThenRejectsBeforeWritingAnything()
        {
            // Arrange
            const int shardCount = 4;
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration { Enabled = true, ShardCount = shardCount }));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(_ => CreateMockRetryService()).ToArray();
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, CreateMockShardFactory(shardRetries), new ParallelIndependentShardMergeCoordinator());

            var operations = new[]
            {
                CreateResourceWrapperOperation("custom-sp", "SearchParameter"),
                CreateResourceWrapperOperation("patient-in-transaction"),
            };

            // Act
            await Assert.ThrowsAsync<BadRequestException>(
                () => dataStore.MergeAsync(operations, new MergeOptions(enlistTransaction: false, isBundleTransaction: true), CancellationToken.None));

            // Assert
            Assert.Equal(0, CountCommands(controlRetry, "dbo.MergeResourcesBeginTransaction"));
            Assert.All(shardRetries, retry => Assert.Empty(retry.ReceivedCalls()));
        }

        [Fact]
        public async Task GivenShardingEnabled_WhenTransactionBundleTargetsOneShard_ThenWritesOnlyThatShard()
        {
            // Arrange
            const int shardCount = 4;
            const int targetShard = 2;
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration { Enabled = true, ShardCount = shardCount }));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(_ => CreateMockRetryService()).ToArray();
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, CreateMockShardFactory(shardRetries), new ParallelIndependentShardMergeCoordinator());

            List<ResourceWrapperOperation> operations = FindResourceIdsOnShard(router, targetShard, count: 2)
                .Select(id => CreateResourceWrapperOperation(id))
                .ToList();

            // Act
            MergeOutcome outcome = await dataStore.MergeAsync(operations, new MergeOptions(enlistTransaction: false, isBundleTransaction: true), CancellationToken.None);

            // Assert
            Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
            Assert.Equal(2, outcome.Count);
            Assert.Equal(1, CountCommands(shardRetries[targetShard], "dbo.MergeResources"));
            for (int shardId = 0; shardId < shardCount; shardId++)
            {
                if (shardId != targetShard)
                {
                    Assert.Empty(shardRetries[shardId].ReceivedCalls());
                }
            }

            Assert.Equal(0, CountCommands(controlRetry, "dbo.MergeResources"));
        }

        [Fact]
        public async Task GivenShardingEnabled_WhenSequentialTransactionTargetsShard_ThenRejectsBeforeWritingAnything()
        {
            // Arrange
            const int shardCount = 4;
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration { Enabled = true, ShardCount = shardCount }));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(_ => CreateMockRetryService()).ToArray();
            var transactionHandler = new SqlTransactionHandler();
            using var transactionScope = transactionHandler.BeginTransaction();
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, CreateMockShardFactory(shardRetries), new ParallelIndependentShardMergeCoordinator(), transactionHandler);

            // Act
            BadRequestException exception = await Assert.ThrowsAsync<BadRequestException>(
                () => dataStore.MergeAsync(
                    new[] { CreateResourceWrapperOperation("patient-sequential") },
                    new MergeOptions(enlistTransaction: true, isBundleTransaction: true),
                    CancellationToken.None));

            // Assert
            Assert.Equal(SqlServerFhirDataStore.ShardedSequentialTransactionMessage, exception.Message);
            Assert.All(shardRetries, retry => Assert.Empty(retry.ReceivedCalls()));
        }

        [Fact]
        public async Task GivenShardingEnabled_WhenOneShardOfBatchBundleFails_ThenCommittedEntriesSucceedAndFailedEntriesFail()
        {
            // Arrange
            const int shardCount = 4;
            const int failingShard = 1;
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration { Enabled = true, ShardCount = shardCount }));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount)
                .Select(i => CreateMockRetryService(mergeResourcesFailure: i == failingShard ? new InvalidOperationException("shard down") : null))
                .ToArray();
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, CreateMockShardFactory(shardRetries), new ParallelIndependentShardMergeCoordinator());

            List<string> ids = FindResourceIdsForAllShards(router, shardCount).Take(2).ToList();
            BundleResourceContext bundleContext = CreateBatchBundleContext();
            List<ResourceWrapperOperation> operations = ids.Select(id => CreateResourceWrapperOperation(id, bundleResourceContext: bundleContext)).ToList();

            // Act
            MergeOutcome outcome = await dataStore.MergeAsync(operations, CancellationToken.None);

            // Assert
            Assert.Equal(MergeOutcomeFinalState.CompletedWithFailures, outcome.State);
            Assert.Equal(2, outcome.Count);
            DataStoreOperationOutcome committed = outcome.Results[operations[0].GetIdentifier()];
            DataStoreOperationOutcome failed = outcome.Results[operations[1].GetIdentifier()];
            Assert.True(committed.IsOperationSuccessful);
            Assert.False(failed.IsOperationSuccessful);
            ResourceSqlException failure = Assert.IsType<ResourceSqlException>(failed.Exception);
            Assert.IsType<InvalidOperationException>(failure.InnerException);
        }

        [Fact]
        public async Task GivenShardingEnabled_WhenOneShardOfNonBundleMergeFails_ThenOriginalExceptionIsThrown()
        {
            // Arrange
            const int shardCount = 4;
            const int failingShard = 1;
            var router = new Sha256ShardRouter(Options.Create(new SqlServerShardingConfiguration { Enabled = true, ShardCount = shardCount }));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount)
                .Select(i => CreateMockRetryService(mergeResourcesFailure: i == failingShard ? new InvalidOperationException("shard down") : null))
                .ToArray();
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, CreateMockShardFactory(shardRetries), new ParallelIndependentShardMergeCoordinator());

            List<ResourceWrapperOperation> operations = FindResourceIdsForAllShards(router, shardCount)
                .Select(id => CreateResourceWrapperOperation(id))
                .ToList();

            // Act & Assert
            await Assert.ThrowsAsync<InvalidOperationException>(() => dataStore.MergeAsync(operations, CancellationToken.None));
        }

        [Fact]
        public async Task GivenElastic2PCCoordinator_WhenMergingMultiShardBatch_ThenBeginsOutsideScopeAndEnlistsMergeWithoutRetriesOrHeartbeat()
        {
            // Arrange
            const int shardCount = 3;
            var shardingConfig = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
                TransactionMode = ShardTransactionMode.Elastic2PC,
            };
            var router = new Sha256ShardRouter(Options.Create(shardingConfig));

            ISqlRetryService controlRetry = CreateMockRetryService();
            var observedCalls = new List<(int ShardId, string CommandText, bool HasAmbientTx, bool IsReadOnly, bool DisableRetries, string ApplicationName)>();

            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(shardId =>
            {
                ISqlRetryService retry = CreatePatchedMockRetryService();
                retry.ExecuteSql(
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
                        observedCalls.Add((
                            shardId,
                            cmd.CommandText,
                            Transaction.Current != null,
                            callInfo.ArgAt<bool>(5),
                            callInfo.ArgAt<bool>(6),
                            callInfo.ArgAt<string>(7)));

                        if (cmd.CommandText == "dbo.MergeResourcesBeginTransaction")
                        {
                            cmd.Parameters["@TransactionId"].Value = (shardId + 1) * 100000L;
                            cmd.Parameters["@SequenceRangeFirstValue"].Value = 0;
                        }

                        return Task.CompletedTask;
                    });
                return retry;
            }).ToArray();

            IShardSqlClientFactory shardFactory = CreateMockShardFactory(shardRetries);
            using var coordinator = new ElasticTransactionShardMergeCoordinator(Options.Create(shardingConfig), shardFactory, NullLogger<ElasticTransactionShardMergeCoordinator>.Instance);
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, shardFactory, coordinator);

            List<string> resourceIds = FindResourceIdsForAllShards(router, shardCount);
            List<ResourceWrapperOperation> operations = resourceIds.Select(id => CreateResourceWrapperOperation(id)).ToList();

            // Act
            MergeOutcome outcome = await dataStore.MergeAsync(operations, CancellationToken.None);

            // Assert
            Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
            Assert.Equal(shardCount, outcome.Count);
            Assert.Equal(shardCount * 3, observedCalls.Count);

            var beginCalls = observedCalls.Where(c => c.CommandText == "dbo.MergeResourcesBeginTransaction").ToList();
            var enlistedCalls = observedCalls.Where(c => c.CommandText != "dbo.MergeResourcesBeginTransaction").ToList();

            Assert.Equal(shardCount, beginCalls.Count);
            Assert.All(beginCalls, call =>
            {
                Assert.False(call.HasAmbientTx);
                Assert.False(call.DisableRetries);
                Assert.Null(call.ApplicationName);
            });

            Assert.Equal(shardCount * 2, enlistedCalls.Count);
            Assert.All(enlistedCalls, call =>
            {
                Assert.True(call.HasAmbientTx);
                Assert.False(call.IsReadOnly);
                Assert.True(call.DisableRetries);
                Assert.Equal("MergeResources", call.ApplicationName);
                Assert.NotEqual("dbo.MergeResourcesPutTransactionHeartbeat", call.CommandText);
            });
        }

        [Fact]
        public async Task GivenElastic2PCCoordinator_WhenSecondShardHitsSqlConflict_ThenRollsBackFirstShardAndMarksAllAllocatedTransactionsFailedOutsideScope()
        {
            // Arrange
            const int shardCount = 2;
            var shardingConfig = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
                TransactionMode = ShardTransactionMode.Elastic2PC,
            };
            var router = new Sha256ShardRouter(Options.Create(shardingConfig));

            ISqlRetryService controlRetry = CreateMockRetryService();
            var shard0Enlistment = new TrackingEnlistment();
            int shard1MergeCalls = 0;
            var abortCommits = new List<(int ShardId, long TransactionId, string FailureReason, bool HasAmbientTx, bool Shard0RolledBackBeforeCleanup)>();

            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(shardId =>
            {
                ISqlRetryService retry = CreatePatchedMockRetryService();
                retry.ExecuteSql(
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
                            Assert.Null(Transaction.Current);
                            cmd.Parameters["@TransactionId"].Value = (shardId + 1) * 100000L;
                            cmd.Parameters["@SequenceRangeFirstValue"].Value = 0;
                        }
                        else if (cmd.CommandText == "dbo.MergeResources")
                        {
                            if (shardId == 0)
                            {
                                Assert.NotNull(Transaction.Current);
                                Transaction.Current.EnlistVolatile(shard0Enlistment, EnlistmentOptions.None);
                            }
                            else if (shardId == 1)
                            {
                                shard1MergeCalls++;
                                return Task.FromException(SqlExceptionFactory.GetSqlException(SqlErrorCodes.Conflict, "SQL Conflict"));
                            }
                        }
                        else if (cmd.CommandText == "dbo.MergeResourcesCommitTransaction")
                        {
                            abortCommits.Add((
                                shardId,
                                (long)cmd.Parameters["@TransactionId"].Value,
                                cmd.Parameters.Contains("@FailureReason") ? cmd.Parameters["@FailureReason"].Value?.ToString() : null,
                                Transaction.Current != null,
                                shard0Enlistment.RolledBack));
                        }

                        return Task.CompletedTask;
                    });
                return retry;
            }).ToArray();

            IShardSqlClientFactory shardFactory = CreateMockShardFactory(shardRetries);
            using var coordinator = new ElasticTransactionShardMergeCoordinator(Options.Create(shardingConfig), shardFactory, NullLogger<ElasticTransactionShardMergeCoordinator>.Instance);
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, shardFactory, coordinator);

            List<string> resourceIds = FindResourceIdsForAllShards(router, shardCount);
            List<ResourceWrapperOperation> operations = resourceIds.Select(id => CreateResourceWrapperOperation(id)).ToList();

            // Act & Assert
            await Assert.ThrowsAsync<ResourceConflictException>(() => dataStore.MergeAsync(operations, CancellationToken.None));

            Assert.Equal(1, shard1MergeCalls);
            Assert.True(shard0Enlistment.RolledBack);
            Assert.False(shard0Enlistment.Committed);

            // Both shard 0 and shard 1 had dbo.Transactions rows allocated outside the 2PC scope, so both must
            // be marked failed outside the scope AFTER the 2PC rollback finishes.
            Assert.Equal(2, abortCommits.Count);
            Assert.Equal(new[] { (0, 100000L), (1, 200000L) }, abortCommits.Select(c => (c.ShardId, c.TransactionId)).ToArray());
            Assert.All(abortCommits, c =>
            {
                Assert.False(c.HasAmbientTx);
                Assert.True(c.Shard0RolledBackBeforeCleanup);
                Assert.NotNull(c.FailureReason);
                Assert.Contains("Elastic2PC aborted", c.FailureReason);
            });
        }

        [Fact]
        public async Task GivenElastic2PCCoordinator_WhenMergingSingleShardBatch_ThenDoesNotOpenAmbientTransaction()
        {
            // Arrange
            const int shardCount = 4;
            var shardingConfig = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
                TransactionMode = ShardTransactionMode.Elastic2PC,
            };
            var router = new Sha256ShardRouter(Options.Create(shardingConfig));

            ISqlRetryService controlRetry = CreateMockRetryService();
            bool sawAmbientTransaction = false;

            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(shardId =>
            {
                ISqlRetryService retry = CreateMockRetryService(baseTransactionId: (shardId + 1) * 100000L);
                retry.ExecuteSql(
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
                        if (Transaction.Current != null)
                        {
                            sawAmbientTransaction = true;
                        }

                        SqlCommand cmd = callInfo.ArgAt<SqlCommand>(0);
                        if (cmd.CommandText == "dbo.MergeResourcesBeginTransaction")
                        {
                            cmd.Parameters["@TransactionId"].Value = (shardId + 1) * 100000L;
                            cmd.Parameters["@SequenceRangeFirstValue"].Value = 0;
                        }

                        return Task.CompletedTask;
                    });
                return retry;
            }).ToArray();

            IShardSqlClientFactory shardFactory = CreateMockShardFactory(shardRetries);
            using var coordinator = new ElasticTransactionShardMergeCoordinator(Options.Create(shardingConfig), shardFactory, NullLogger<ElasticTransactionShardMergeCoordinator>.Instance);
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, shardFactory, coordinator);

            var operations = new[] { CreateResourceWrapperOperation("single-shard-patient") };

            // Act
            MergeOutcome outcome = await dataStore.MergeAsync(operations, CancellationToken.None);

            // Assert
            Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
            Assert.False(sawAmbientTransaction);
        }

        [Fact]
        public async Task GivenElastic2PCCoordinator_WhenImportHitsConflictOnSecondShard_ThenRollsBackCleansUpAndRetriesWholeBatchInFreshScope()
        {
            // Arrange
            const int shardCount = 2;
            var shardingConfig = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
                TransactionMode = ShardTransactionMode.Elastic2PC,
            };
            var router = new Sha256ShardRouter(Options.Create(shardingConfig));

            ISqlRetryService controlRetry = CreateMockRetryService();
            var shard0Enlistments = new List<TrackingEnlistment>();
            var observedSingleTransactionFlags = new List<bool>();
            var abortCommits = new List<(int ShardId, bool HasAmbientTx)>();
            int shard1MergeAttempts = 0;

            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(shardId =>
            {
                ISqlRetryService retry = CreatePatchedMockRetryService();
                retry.ExecuteSql(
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
                            Assert.Null(Transaction.Current);
                            cmd.Parameters["@TransactionId"].Value = (shardId + 1) * 200000L;
                            cmd.Parameters["@SequenceRangeFirstValue"].Value = 0;
                        }
                        else if (cmd.CommandText == "dbo.MergeResources")
                        {
                            observedSingleTransactionFlags.Add((bool)cmd.Parameters["@SingleTransaction"].Value);
                            if (shardId == 0 && Transaction.Current != null)
                            {
                                var enlistment = new TrackingEnlistment();
                                Transaction.Current.EnlistVolatile(enlistment, EnlistmentOptions.None);
                                shard0Enlistments.Add(enlistment);
                            }

                            if (shardId == 1 && ++shard1MergeAttempts == 1)
                            {
                                return Task.FromException(SqlExceptionFactory.GetSqlException(SqlErrorCodes.Conflict, "SQL Conflict"));
                            }
                        }
                        else if (cmd.CommandText == "dbo.MergeResourcesCommitTransaction")
                        {
                            abortCommits.Add((shardId, Transaction.Current != null));
                        }

                        return Task.CompletedTask;
                    });
                return retry;
            }).ToArray();

            IShardSqlClientFactory shardFactory = CreateMockShardFactory(shardRetries);
            using var coordinator = new ElasticTransactionShardMergeCoordinator(Options.Create(shardingConfig), shardFactory, NullLogger<ElasticTransactionShardMergeCoordinator>.Instance);
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, shardFactory, coordinator);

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
            Assert.Equal(2, shard1MergeAttempts);
            Assert.Equal(2, shard0Enlistments.Count);
            Assert.True(shard0Enlistments[0].RolledBack);
            Assert.False(shard0Enlistments[0].Committed);
            Assert.True(shard0Enlistments[1].Committed);
            Assert.False(shard0Enlistments[1].RolledBack);
            Assert.All(observedSingleTransactionFlags, flag => Assert.True(flag));
            Assert.Equal(2, abortCommits.Count);
            Assert.All(abortCommits, c => Assert.False(c.HasAmbientTx));
        }

        [Fact]
        public async Task GivenNonAmbientCoordinator_WhenImportMultiShardBatchThrowsSqlConflict_ThenDoesNotRetryOuterBatch()
        {
            // Arrange
            const int shardCount = 2;
            var shardingConfig = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
                TransactionMode = ShardTransactionMode.None,
            };
            var router = new Sha256ShardRouter(Options.Create(shardingConfig));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(_ => CreateMockRetryService()).ToArray();
            IShardSqlClientFactory shardFactory = CreateMockShardFactory(shardRetries);

            int coordinatorCalls = 0;
            IShardedMergeCoordinator nonAmbientCoordinator = Substitute.For<IShardedMergeCoordinator>();
            nonAmbientCoordinator.UsesAmbientTransaction.Returns(false);
            nonAmbientCoordinator.ExecuteAsync(
                    Arg.Any<IReadOnlyList<ShardBatch<ImportResource>>>(),
                    Arg.Any<Func<ShardBatch<ImportResource>, ShardMergeContext, CancellationToken, Task<(IReadOnlyList<string>, long?, IReadOnlyList<OverlongReferenceIdCount>)>>>(),
                    Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    coordinatorCalls++;
                    return Task.FromException<IReadOnlyList<(IReadOnlyList<string>, long?, IReadOnlyList<OverlongReferenceIdCount>)>>(
                        SqlExceptionFactory.GetSqlException(SqlErrorCodes.Conflict, "SQL Conflict"));
                });

            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, shardFactory, nonAmbientCoordinator);

            List<string> resourceIds = FindResourceIdsForAllShards(router, shardCount);
            List<ImportResource> importResources = resourceIds
                .Select((id, idx) => new ImportResource(idx, idx * 100, 100, keepLastUpdated: false, keepVersion: false, isDeleted: false, CreateResourceWrapper(id)))
                .ToList();

            // Act & Assert
            await Assert.ThrowsAsync<SqlException>(() =>
                dataStore.ImportResourcesAsync(importResources, ImportMode.InitialLoad, allowNegativeVersions: false, eventualConsistency: true, CancellationToken.None));

            Assert.Equal(1, coordinatorCalls);
        }

        [Fact]
        public async Task GivenElastic2PCCoordinator_WhenParallelTransactionBundleSpansTwoShards_ThenSucceedsAtomicallyInsideAmbientScope()
        {
            // Arrange
            const int shardCount = 4;
            var shardingConfig = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
                TransactionMode = ShardTransactionMode.Elastic2PC,
            };
            var router = new Sha256ShardRouter(Options.Create(shardingConfig));
            ISqlRetryService controlRetry = CreateMockRetryService();
            var enlistments = new List<TrackingEnlistment>();

            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(shardId =>
            {
                ISqlRetryService retry = CreatePatchedMockRetryService();
                retry.ExecuteReaderAsync(
                        Arg.Any<SqlCommand>(),
                        Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                        Arg.Any<ILogger>(),
                        Arg.Any<string>(),
                        Arg.Any<CancellationToken>(),
                        Arg.Any<bool>())
                    .Returns(Task.FromResult<IReadOnlyList<ResourceWrapper>>(Array.Empty<ResourceWrapper>()));

                retry.ExecuteSql(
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
                            Assert.Null(Transaction.Current);
                            cmd.Parameters["@TransactionId"].Value = (shardId + 1) * 100000L;
                            cmd.Parameters["@SequenceRangeFirstValue"].Value = 0;
                        }
                        else if (cmd.CommandText == "dbo.MergeResources")
                        {
                            Assert.NotNull(Transaction.Current);
                            var enlistment = new TrackingEnlistment();
                            Transaction.Current.EnlistVolatile(enlistment, EnlistmentOptions.None);
                            enlistments.Add(enlistment);
                        }

                        return Task.CompletedTask;
                    });
                return retry;
            }).ToArray();

            IShardSqlClientFactory shardFactory = CreateMockShardFactory(shardRetries);
            using var coordinator = new ElasticTransactionShardMergeCoordinator(
                Options.Create(shardingConfig),
                shardFactory,
                NullLogger<ElasticTransactionShardMergeCoordinator>.Instance);
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, shardFactory, coordinator);

            List<ResourceWrapperOperation> operations = FindResourceIdsForAllShards(router, shardCount)
                .Take(2)
                .Select(id => CreateResourceWrapperOperation(id))
                .ToList();

            // Act
            MergeOutcome outcome = await dataStore.MergeAsync(
                operations,
                new MergeOptions(enlistTransaction: false, isBundleTransaction: true),
                CancellationToken.None);

            // Assert
            Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
            Assert.Equal(2, outcome.Count);
            Assert.Equal(2, enlistments.Count);
            Assert.All(enlistments, e =>
            {
                Assert.True(e.Committed);
                Assert.False(e.RolledBack);
            });
            Assert.Equal(0, CountCommands(controlRetry, "dbo.MergeResources"));
        }

        [Fact]
        public async Task GivenElastic2PCCoordinator_WhenParallelTransactionBundleFailsValidationOnSecondShard_ThenRollsBackFirstShardAndRunsAbortCleanup()
        {
            // Arrange
            const int shardCount = 2;
            var shardingConfig = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
                TransactionMode = ShardTransactionMode.Elastic2PC,
            };
            var router = new Sha256ShardRouter(Options.Create(shardingConfig));
            ISqlRetryService controlRetry = CreateMockRetryService();
            var shard0Enlistment = new TrackingEnlistment();
            var abortCommits = new List<(int ShardId, long TransactionId, bool HasAmbientTx, string FailureReason)>();

            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(shardId =>
            {
                ISqlRetryService retry = CreatePatchedMockRetryService();
                retry.ExecuteReaderAsync(
                        Arg.Any<SqlCommand>(),
                        Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                        Arg.Any<ILogger>(),
                        Arg.Any<string>(),
                        Arg.Any<CancellationToken>(),
                        Arg.Any<bool>())
                    .Returns(Task.FromResult<IReadOnlyList<ResourceWrapper>>(Array.Empty<ResourceWrapper>()));

                retry.ExecuteSql(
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
                            cmd.Parameters["@TransactionId"].Value = (shardId + 1) * 100000L;
                            cmd.Parameters["@SequenceRangeFirstValue"].Value = 0;
                        }
                        else if (cmd.CommandText == "dbo.MergeResources" && shardId == 0)
                        {
                            Transaction.Current.EnlistVolatile(shard0Enlistment, EnlistmentOptions.None);
                        }
                        else if (cmd.CommandText == "dbo.MergeResourcesCommitTransaction" &&
                                 cmd.Parameters.Contains("@FailureReason") &&
                                 cmd.Parameters["@FailureReason"].Value != null &&
                                 cmd.Parameters["@FailureReason"].Value != DBNull.Value)
                        {
                            abortCommits.Add((
                                shardId,
                                (long)cmd.Parameters["@TransactionId"].Value,
                                Transaction.Current != null,
                                cmd.Parameters["@FailureReason"].Value.ToString()));
                        }

                        return Task.CompletedTask;
                    });
                return retry;
            }).ToArray();

            IShardSqlClientFactory shardFactory = CreateMockShardFactory(shardRetries);
            using var coordinator = new ElasticTransactionShardMergeCoordinator(
                Options.Create(shardingConfig),
                shardFactory,
                NullLogger<ElasticTransactionShardMergeCoordinator>.Instance);
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, shardFactory, coordinator);

            List<string> resourceIds = FindResourceIdsForAllShards(router, shardCount);
            var operations = new[]
            {
                CreateResourceWrapperOperation(resourceIds[0]),
                new ResourceWrapperOperation(
                    CreateResourceWrapper(resourceIds[1]),
                    allowCreate: false,
                    keepHistory: false,
                    weakETag: null,
                    requireETagOnUpdate: false,
                    keepVersion: false,
                    bundleResourceContext: null),
            };

            // Act
            MergeOutcome outcome = await dataStore.MergeAsync(
                operations,
                new MergeOptions(enlistTransaction: false, isBundleTransaction: true),
                CancellationToken.None);

            // Assert
            Assert.Equal(MergeOutcomeFinalState.CompletedWithFailures, outcome.State);
            Assert.True(shard0Enlistment.RolledBack);
            Assert.False(shard0Enlistment.Committed);
            Assert.Equal(2, abortCommits.Count);
            Assert.All(abortCommits, c => Assert.False(c.HasAmbientTx));
        }

        [Fact]
        public async Task GivenElastic2PCCoordinator_WhenTransactionBundleMixesSearchParameterAndShardResource_ThenRejectsBeforeWritingAnything()
        {
            // Arrange
            const int shardCount = 2;
            var shardingConfig = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
                TransactionMode = ShardTransactionMode.Elastic2PC,
            };
            var router = new Sha256ShardRouter(Options.Create(shardingConfig));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(_ => CreatePatchedMockRetryService()).ToArray();
            IShardSqlClientFactory shardFactory = CreateMockShardFactory(shardRetries);
            using var coordinator = new ElasticTransactionShardMergeCoordinator(
                Options.Create(shardingConfig),
                shardFactory,
                NullLogger<ElasticTransactionShardMergeCoordinator>.Instance);
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, shardFactory, coordinator);

            var operations = new[]
            {
                CreateResourceWrapperOperation("custom-sp", "SearchParameter"),
                CreateResourceWrapperOperation("patient-in-elastic-tx"),
            };

            // Act
            BadRequestException exception = await Assert.ThrowsAsync<BadRequestException>(
                () => dataStore.MergeAsync(operations, new MergeOptions(enlistTransaction: false, isBundleTransaction: true), CancellationToken.None));

            // Assert
            Assert.Equal(SqlServerFhirDataStore.ShardedTransactionSpansDatabasesMessage, exception.Message);
            Assert.Equal(0, CountCommands(controlRetry, "dbo.MergeResourcesBeginTransaction"));
            Assert.All(shardRetries, retry => Assert.Empty(retry.ReceivedCalls()));
        }

        [Fact]
        public async Task GivenElastic2PCCoordinator_WhenSequentialTransactionTargetsMultipleShards_ThenRejectsBeforeWritingAnything()
        {
            // Arrange
            const int shardCount = 2;
            var shardingConfig = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
                TransactionMode = ShardTransactionMode.Elastic2PC,
            };
            var router = new Sha256ShardRouter(Options.Create(shardingConfig));
            ISqlRetryService controlRetry = CreateMockRetryService();
            ISqlRetryService[] shardRetries = Enumerable.Range(0, shardCount).Select(_ => CreatePatchedMockRetryService()).ToArray();
            IShardSqlClientFactory shardFactory = CreateMockShardFactory(shardRetries);
            using var coordinator = new ElasticTransactionShardMergeCoordinator(
                Options.Create(shardingConfig),
                shardFactory,
                NullLogger<ElasticTransactionShardMergeCoordinator>.Instance);
            var transactionHandler = new SqlTransactionHandler();
            using var transactionScope = transactionHandler.BeginTransaction();
            SqlServerFhirDataStore dataStore = CreateDataStore(controlRetry, router, shardFactory, coordinator, transactionHandler);

            List<ResourceWrapperOperation> operations = FindResourceIdsForAllShards(router, shardCount)
                .Select(id => CreateResourceWrapperOperation(id))
                .ToList();

            // Act
            BadRequestException exception = await Assert.ThrowsAsync<BadRequestException>(
                () => dataStore.MergeAsync(operations, new MergeOptions(enlistTransaction: true, isBundleTransaction: true), CancellationToken.None));

            // Assert
            Assert.Equal(SqlServerFhirDataStore.ShardedSequentialTransactionMessage, exception.Message);
            Assert.All(shardRetries, retry => Assert.Empty(retry.ReceivedCalls()));
        }

        [Theory]
        [InlineData(FhirSqlErrorCodes.DistributedTransactionCancelled, true)]
        [InlineData(FhirSqlErrorCodes.Deadlock, true)]
        [InlineData(FhirSqlErrorCodes.LockTimeout, true)]
        [InlineData(FhirSqlErrorCodes.ExecutionTimeout, true)]
        [InlineData(SqlErrorCodes.Conflict, false)]
        public void GivenSqlFailure_WhenClassifyingCrossShardAbort_ThenOnlyTransactionAbortsAreRetried(int errorNumber, bool expected)
        {
            SqlException sqlException = SqlExceptionFactory.GetSqlException(errorNumber, "failure");

            Assert.Equal(expected, SqlServerFhirDataStore.IsAbortedDistributedTransaction(sqlException));
            Assert.Equal(expected, SqlServerFhirDataStore.IsAbortedDistributedTransaction(new InvalidOperationException("wrapped", sqlException)));
        }

        [Fact]
        public void GivenTransactionAbortedException_WhenClassifyingCrossShardAbort_ThenItIsRetried()
        {
            Assert.True(SqlServerFhirDataStore.IsAbortedDistributedTransaction(new TransactionAbortedException("timeout", new TimeoutException())));
            Assert.False(SqlServerFhirDataStore.IsAbortedDistributedTransaction(new InvalidOperationException("data error")));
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
            var schemaInformation = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max)
            {
                Current = SchemaVersionConstants.Max,
            };
            SqlStoreClient[] storeClients = shardRetries
                .Select(retry => new SqlStoreClient(retry, NullLogger<SqlStoreClient>.Instance, schemaInformation))
                .ToArray();

            IShardSqlClientFactory factory = Substitute.For<IShardSqlClientFactory>();
            factory.IsEnabled.Returns(true);
            factory.ShardCount.Returns(shardRetries.Length);
            factory.GetSqlRetryService(Arg.Any<int>()).Returns(callInfo => shardRetries[callInfo.Arg<int>()]);
            factory.GetStoreClient(Arg.Any<int>()).Returns(callInfo => storeClients[callInfo.Arg<int>()]);
            return factory;
        }

        private static List<string> FindResourceIdsOnShard(IShardRouter router, int shardId, int count)
        {
            var ids = new List<string>();
            for (int candidate = 0; ids.Count < count; candidate++)
            {
                string id = $"patient-{candidate}";
                if (router.GetShardId(id) == shardId)
                {
                    ids.Add(id);
                }
            }

            return ids;
        }

        private static int CountCommands(ISqlRetryService retryService, string commandText)
        {
            return retryService.ReceivedCalls()
                .Count(call => call.GetArguments().OfType<SqlCommand>().Any(cmd => cmd.CommandText == commandText));
        }

        private static ISqlRetryService CreatePatchedMockRetryService()
        {
            ISqlRetryService retry = Substitute.For<ISqlRetryService>();
            retry.ExecuteReaderAsync(
                    Arg.Any<SqlCommand>(),
                    Arg.Any<Func<SqlDataReader, double?>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>())
                .Returns(Task.FromResult<IReadOnlyList<double?>>(new double?[] { ElasticTransactionShardMergeCoordinator.RequiredPatchVersion }));
            return retry;
        }

        private static ISqlRetryService CreateMockRetryService(long baseTransactionId = 10000L, Exception mergeResourcesFailure = null)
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
                    else if (mergeResourcesFailure != null && cmd.CommandText == "dbo.MergeResources")
                    {
                        return Task.FromException(mergeResourcesFailure);
                    }

                    return Task.CompletedTask;
                });

            return retryService;
        }

        private static SqlServerFhirDataStore CreateDataStore(
            ISqlRetryService controlSqlRetryService,
            IShardRouter shardRouter,
            IShardSqlClientFactory shardSqlClientFactory,
            IShardedMergeCoordinator shardedMergeCoordinator,
            SqlTransactionHandler sqlTransactionHandler = null)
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
            sqlTransactionHandler ??= new SqlTransactionHandler();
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
                .SetValue(model, new Dictionary<string, short>(StringComparer.Ordinal) { ["Patient"] = 1, ["SearchParameter"] = 2 });
            typeof(SqlServerFhirModel).GetField("_resourceTypeIdToTypeName", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(model, new Dictionary<short, string> { [1] = "Patient", [2] = "SearchParameter" });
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

        private static ResourceWrapper CreateResourceWrapper(string resourceId, string resourceType = "Patient")
        {
            string json = $"{{\"resourceType\":\"{resourceType}\",\"id\":\"{resourceId}\",\"meta\":{{\"versionId\":\"1\",\"lastUpdated\":\"2026-01-01T00:00:00.000+00:00\"}}}}";
            return new ResourceWrapper(
                resourceId,
                "1",
                resourceType,
                new RawResource(json, FhirResourceFormat.Json, isMetaSet: true),
                new ResourceRequest("PUT"),
                DateTimeOffset.UtcNow,
                deleted: false,
                searchIndices: Array.Empty<SearchIndexEntry>(),
                compartmentIndices: null,
                lastModifiedClaims: Array.Empty<KeyValuePair<string, string>>());
        }

        private static ResourceWrapperOperation CreateResourceWrapperOperation(string resourceId, string resourceType = "Patient", BundleResourceContext bundleResourceContext = null)
        {
            return new ResourceWrapperOperation(
                CreateResourceWrapper(resourceId, resourceType),
                allowCreate: true,
                keepHistory: false,
                weakETag: null,
                requireETagOnUpdate: false,
                keepVersion: false,
                bundleResourceContext: bundleResourceContext);
        }

        private static BundleResourceContext CreateBatchBundleContext()
        {
            return new BundleResourceContext(
                Hl7.Fhir.Model.Bundle.BundleType.Batch,
                BundleProcessingLogic.Parallel,
                Hl7.Fhir.Model.Bundle.HTTPVerb.PUT,
                persistedId: null,
                bundleOperationId: Guid.NewGuid());
        }

        private sealed class TrackingEnlistment : IEnlistmentNotification
        {
            public bool Committed { get; private set; }

            public bool RolledBack { get; private set; }

            public void Prepare(PreparingEnlistment preparingEnlistment)
            {
                preparingEnlistment.Prepared();
            }

            public void Commit(Enlistment enlistment)
            {
                Committed = true;
                enlistment.Done();
            }

            public void Rollback(Enlistment enlistment)
            {
                RolledBack = true;
                enlistment.Done();
            }

            public void InDoubt(Enlistment enlistment)
            {
                enlistment.Done();
            }
        }
    }
}
