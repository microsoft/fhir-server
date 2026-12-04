// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    [Collection(Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.ModelInfoProviderSerialCollection.Name)]
    public sealed class ShardedFhirDataStoreTests : IDisposable
    {
        private const short PractitionerTypeId = 42;

        private static readonly MergeOptions ParallelTransaction = new(enlistTransaction: false, isBundleTransaction: true);

        private readonly ShardMapSnapshot _map = ShardMapSnapshot.CreateDefault(new short[] { 0, 1, 2 });
        private readonly List<string> _log = new();
        private readonly Dictionary<short, FakeShardStore> _shards;
        private readonly FakeShardStore _catalog;
        private readonly IShardCatalogStore _catalogStore = Substitute.For<IShardCatalogStore>();
        private readonly TestMeterFactory _meterFactory = new();
        private readonly FakeCrossShardTransactionFactory _transactions = new();
        private readonly ICrossShardTransactionContext _transactionContext = Substitute.For<ICrossShardTransactionContext>();
        private readonly ShardingConfiguration _configuration = new();
        private readonly DefaultHttpContext _httpContext = new();
        private readonly ResourcePlacementPolicy _placement;
        private readonly ShardedFhirDataStore _store;

        public ShardedFhirDataStoreTests()
        {
            ModelInfoProvider.SetProvider(MockModelInfoProviderBuilder.Create(FhirSpecification.R4).AddKnownTypes("Practitioner", "SearchParameter").Build());

            _shards = _map.ShardIds.ToDictionary(id => id, id => new FakeShardStore(id, _log));
            _catalog = new FakeShardStore(ShardStoreProvider.CatalogShardId, _log);

            IShardStoreProvider provider = Substitute.For<IShardStoreProvider>();
            provider.Catalog.Returns(_catalog);
            provider.GetShard(Arg.Any<short>()).Returns(call => _shards[call.ArgAt<short>(0)]);

            IShardMap shardMap = Substitute.For<IShardMap>();
            shardMap.GetAsync(Arg.Any<CancellationToken>()).Returns(_map);

            ICompartmentDefinitionManager compartments = Substitute.For<ICompartmentDefinitionManager>();
            compartments
                .TryGetSearchParamsInDefinitionOrder(Arg.Any<string>(), CompartmentType.Patient, out Arg.Any<IReadOnlyList<string>>())
                .Returns(call =>
                {
                    bool found = call.ArgAt<string>(0) == KnownResourceTypes.Observation;
                    call[2] = found ? new[] { "performer", "subject" } : null;
                    return found;
                });

            _placement = new ResourcePlacementPolicy(new PrimaryPatientResolver(compartments), Options.Create(new ShardingConfiguration()));

            ISqlServerFhirModel model = Substitute.For<ISqlServerFhirModel>();
            model.GetResourceTypeId(KnownResourceTypes.Practitioner).Returns(PractitionerTypeId);

            var readiness = new ShardReadiness();
            readiness.SetReady();

            _store = new ShardedFhirDataStore(
                provider,
                shardMap,
                _placement,
                _catalogStore,
                model,
                readiness,
                Substitute.For<IBundleOrchestrator>(),
                Substitute.For<RequestContextAccessor<IFhirRequestContext>>(),
                Substitute.For<ISqlRetryService>(),
                new ShardingMetrics(_meterFactory),
                _transactions,
                _transactionContext,
                new ShardingResponseHeaders(HttpContextAccessor()),
                Options.Create(_configuration),
                NullLogger<ShardedFhirDataStore>.Instance);
        }

        public void Dispose() => _meterFactory.Dispose();

        [Fact]
        public async Task GivenAPatient_WhenMerged_ThenItIsWrittenToTheShardOfItsIdHashWithoutALocator()
        {
            string patientId = PatientOnShard(2);

            await _store.MergeAsync(new[] { Operation(Wrapper(KnownResourceTypes.Patient, patientId)) }, CancellationToken.None);

            (ResourceWrapper wrapper, short? bucket) = Assert.Single(_shards[2].Merged);
            Assert.Equal(patientId, wrapper.ResourceId);
            Assert.Equal(ShardPlacementHash.GetPatientBucket(patientId), bucket);
            Assert.DoesNotContain(_log, e => e.Contains("Locators", StringComparison.Ordinal));
        }

        [Fact]
        public async Task GivenANewCompartmentResource_WhenMerged_ThenItIsPlacedWithItsPrimaryPatientAndALocatorIsWritten()
        {
            string patientId = PatientOnShard(1);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);

            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: patientId)) }, CancellationToken.None);

            short patientBucket = ShardPlacementHash.GetPatientBucket(patientId);
            Assert.Equal(patientBucket, _shards[0].Locators[new ShardResourceKey(KnownResourceTypes.Observation, observationId)]);
            (_, short? bucket) = Assert.Single(_shards[1].Merged);
            Assert.Equal(patientBucket, bucket);
            Assert.Equal(new[] { "reserveLocators:0", "merge:1" }, _log);
        }

        [Fact]
        public async Task GivenAnExistingLocator_WhenTheResourceChangesPatient_ThenItStaysInItsOriginalBucket()
        {
            string originalPatient = PatientOnShard(2);
            string newPatient = PatientOnShard(1);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            short originalBucket = ShardPlacementHash.GetPatientBucket(originalPatient);
            _shards[0].Locators[new ShardResourceKey(KnownResourceTypes.Observation, observationId)] = originalBucket;
            _shards[2].Resources[new ShardResourceKey(KnownResourceTypes.Observation, observationId)] = Observation(observationId, subject: originalPatient);

            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: newPatient, version: "2")) }, CancellationToken.None);

            (_, short? bucket) = Assert.Single(_shards[2].Merged);
            Assert.Equal(originalBucket, bucket);
            Assert.Empty(_shards[1].Merged);
            Assert.Equal("reserveLocators:0", Assert.Single(_log, e => e.Contains("Locators", StringComparison.Ordinal)));
            Assert.Equal(originalBucket, _shards[0].Locators[new ShardResourceKey(KnownResourceTypes.Observation, observationId)]);
        }

        [Fact]
        public async Task GivenAStaleLocatorWithoutAResource_WhenCreated_ThenTheLocatorIsReplacedByTheNewPlacement()
        {
            string stalePatient = PatientOnShard(2);
            string newPatient = PatientOnShard(1);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            var key = new ShardResourceKey(KnownResourceTypes.Observation, observationId);
            _shards[0].Locators[key] = ShardPlacementHash.GetPatientBucket(stalePatient);

            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: newPatient)) }, CancellationToken.None);

            short newBucket = ShardPlacementHash.GetPatientBucket(newPatient);
            Assert.Equal(newBucket, _shards[0].Locators[key]);
            (_, short? bucket) = Assert.Single(_shards[1].Merged);
            Assert.Equal(newBucket, bucket);
            Assert.Empty(_shards[2].Merged);
            Assert.Equal(new[] { "reserveLocators:0", "get:2", "replaceLocators:0", "merge:1" }, _log);
            Assert.Equal(1, _meterFactory.GetSum("Sharding.Locators.Replaced"));
        }

        [Fact]
        public async Task GivenNewLocatedResources_WhenMerged_ThenTheirLocatorsAreReadAndReservedInOneCallPerShard()
        {
            string patientId = PatientOnShard(1);
            string first = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            string second = FindId("second", id => ShardPlacementHash.GetResourceBucket(KnownResourceTypes.Observation, id), 0);

            await _store.MergeAsync(new[] { Operation(Observation(first, subject: patientId)), Operation(Observation(second, subject: patientId)) }, CancellationToken.None);

            Assert.Equal(new[] { "reserveLocators:0" }, _log.Where(e => e.Contains("Locators", StringComparison.Ordinal)));
            Assert.Equal(2, _shards[1].Merged.Count);
        }

        [Fact]
        public async Task GivenADeleteOfALocatedResourceThatWasNeverWritten_WhenMerged_ThenItsLocatorIsOnlyRead()
        {
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            var tombstone = new ResourceWrapper(
                observationId,
                "1",
                KnownResourceTypes.Observation,
                new RawResource("{}", FhirResourceFormat.Json, isMetaSet: false),
                new ResourceRequest("DELETE"),
                DateTimeOffset.UtcNow,
                deleted: true,
                new[] { Reference("subject", PatientOnShard(1)) },
                compartmentIndices: null,
                lastModifiedClaims: null);

            await _store.MergeAsync(new[] { Operation(tombstone) }, CancellationToken.None);

            Assert.Equal(new[] { "getLocators:0" }, _log.Where(e => e.Contains("Locators", StringComparison.Ordinal)));
            Assert.Empty(_shards[0].Locators);
        }

        [Fact]
        public async Task GivenAFoundLocatorDeletedWhileTheResourceIsCreated_WhenMerged_ThenTheLocatorIsRestored()
        {
            string patient = PatientOnShard(1);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            var key = new ShardResourceKey(KnownResourceTypes.Observation, observationId);
            short bucket = ShardPlacementHash.GetPatientBucket(patient);
            _shards[0].Locators[key] = bucket;
            _shards[1].OnMerging = () => _shards[0].Locators.Remove(key);

            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: patient)) }, CancellationToken.None);

            Assert.Single(_shards[1].Merged);
            Assert.Equal(bucket, _shards[0].Locators[key]);
        }

        [Fact]
        public async Task GivenAStaleLocatorReplacedConcurrently_WhenCreated_ThenTheWinningBucketIsUsed()
        {
            string stalePatient = PatientOnShard(2);
            string newPatient = PatientOnShard(1);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            var key = new ShardResourceKey(KnownResourceTypes.Observation, observationId);
            short staleBucket = ShardPlacementHash.GetPatientBucket(stalePatient);
            short winnerBucket = ShardPlacementHash.GetPatientBucket(PatientOnShard(0));
            _shards[0].Locators[key] = staleBucket;
            await _store.GetAsync(new ResourceKey(KnownResourceTypes.Observation, observationId), CancellationToken.None);
            _shards[0].Locators[key] = winnerBucket;

            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: newPatient)) }, CancellationToken.None);

            Assert.Equal(winnerBucket, _shards[0].Locators[key]);
            Assert.Single(_shards[0].Merged);
            Assert.Empty(_shards[1].Merged);
            Assert.Equal(0, _meterFactory.GetSum("Sharding.Locators.Replaced"));
        }

        [Fact]
        public async Task GivenAFailedCreate_WhenMerged_ThenItsLocatorAndPointersAreReleased()
        {
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            _shards[1].FailIds.Add(observationId);

            MergeOutcome outcome = await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: PatientOnShard(1), performer: PatientOnShard(2))) }, CancellationToken.None);

            Assert.Equal(MergeOutcomeFinalState.CompletedWithFailures, outcome.State);
            AssertNoPlacementLeft(observationId);
        }

        [Fact]
        public async Task GivenAMergeThatThrows_WhenMerged_ThenTheLocatorIsReleased()
        {
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            _shards[1].MergeException = new InvalidOperationException("shard down");

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => _store.MergeAsync(new[] { Operation(Observation(observationId, subject: PatientOnShard(1), performer: PatientOnShard(2))) }, CancellationToken.None));

            AssertNoPlacementLeft(observationId);
        }

        [Fact]
        public async Task GivenAFailedCreateWhoseResourceWasWrittenConcurrently_WhenMerged_ThenTheLocatorIsKept()
        {
            string patientId = PatientOnShard(1);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            _shards[1].FailIds.Add(observationId);
            _shards[1].Resources[new ShardResourceKey(KnownResourceTypes.Observation, observationId)] = Observation(observationId, subject: patientId);

            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: patientId)) }, CancellationToken.None);

            Assert.Single(_shards[0].Locators);
            Assert.Equal(0, _meterFactory.GetSum("Sharding.Locators.Released"));
        }

        [Fact]
        public async Task GivenAFailedOneShardTransactionBundle_WhenMerged_ThenEveryLocatorItReservedIsReleased()
        {
            string patientId = PatientOnShard(1);
            string failedId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            string rolledBackId = FindId("observation-b", id => ShardPlacementHash.GetResourceBucket(KnownResourceTypes.Observation, id), 2);
            _shards[1].FailIds.Add(failedId);
            ResourceWrapperOperation[] operations = { Operation(Observation(failedId, subject: patientId)), Operation(Observation(rolledBackId, subject: patientId)) };

            MergeOutcome outcome = await _store.MergeAsync(operations, ParallelTransaction, CancellationToken.None);

            Assert.Equal(MergeOutcomeFinalState.CompletedWithFailures, outcome.State);
            Assert.Empty(_shards[0].Locators);
            Assert.Empty(_shards[2].Locators);
            Assert.Equal(2, _meterFactory.GetSum("Sharding.Locators.Released"));
        }

        [Fact]
        public async Task GivenAFailedOperationInACrossShardTransaction_WhenMerged_ThenNoLocatorOrPointerIsLeft()
        {
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            _shards[1].FailTransactionMerge = true;

            MergeOutcome outcome = await _store.MergeAsync(CrossShardTransactionWithAnObservation(observationId), ParallelTransaction, CancellationToken.None);

            Assert.Equal(MergeOutcomeFinalState.CompletedWithFailures, outcome.State);
            AssertNoPlacementLeft(observationId);
        }

        [Fact]
        public async Task GivenANonRetriableFailureInACrossShardTransaction_WhenMerged_ThenNoLocatorOrPointerIsLeft()
        {
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            _shards[1].TransactionMergeExceptions.Enqueue(new InvalidOperationException("boom"));

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => _store.MergeAsync(CrossShardTransactionWithAnObservation(observationId), ParallelTransaction, CancellationToken.None));

            AssertNoPlacementLeft(observationId);
        }

        [Fact]
        public async Task GivenACrossShardTransactionThatIsRejected_WhenMerged_ThenNoLocatorOrPointerIsLeft()
        {
            _configuration.CrossShardTransactionMode = CrossShardTransactionMode.Disabled;
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);

            await Assert.ThrowsAsync<BadRequestException>(
                () => _store.MergeAsync(CrossShardTransactionWithAnObservation(observationId), ParallelTransaction, CancellationToken.None));

            AssertNoPlacementLeft(observationId);
        }

        [Fact]
        public async Task GivenACrossShardCommitInDoubt_WhenMerged_ThenTheLocatorIsKept()
        {
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            _transactions.OnBegin = t =>
            {
                t.CommitException = new TransactionFailedException(ElasticCrossShardTransaction.OutcomeUnknownMessage);
                t.OutcomeUnknown = true;
            };

            await Assert.ThrowsAsync<TransactionFailedException>(
                () => _store.MergeAsync(CrossShardTransactionWithAnObservation(observationId), ParallelTransaction, CancellationToken.None));

            Assert.Single(_shards[0].Locators);
            Assert.Equal(0, _meterFactory.GetSum("Sharding.Locators.Released"));
        }

        [Fact]
        public async Task GivenAnOpenSequentialTransactionThatRollsBack_WhenMerged_ThenTheLocatorsItReservedAreReleased()
        {
            var transaction = new FakeCrossShardTransaction();
            _transactionContext.Current.Returns(transaction);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);

            await _store.MergeAsync(
                new[] { Operation(Observation(observationId, subject: PatientOnShard(1), performer: PatientOnShard(2))) },
                new MergeOptions(enlistTransaction: true, isBundleTransaction: true),
                CancellationToken.None);
            Assert.Single(_shards[0].Locators);

            transaction.Rollback();
            _shards[1].Resources.Clear();
            await transaction.RunRolledBackActionsAsync(CancellationToken.None);

            Assert.True(transaction.RolledBackActionsRan);
            AssertNoPlacementLeft(observationId);
        }

        [Fact]
        public async Task GivenAConcurrentFirstWrite_WhenTheLocatorInsertLoses_ThenTheWinningBucketIsUsed()
        {
            string patientId = PatientOnShard(1);
            string winnerPatient = PatientOnShard(2);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            short winnerBucket = ShardPlacementHash.GetPatientBucket(winnerPatient);
            _shards[0].ConcurrentLocators[new ShardResourceKey(KnownResourceTypes.Observation, observationId)] = winnerBucket;

            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: patientId)) }, CancellationToken.None);

            (_, short? bucket) = Assert.Single(_shards[2].Merged);
            Assert.Equal(winnerBucket, bucket);
            Assert.Empty(_shards[1].Merged);
        }

        [Fact]
        public async Task GivenASecondaryPatientInAnotherBucket_WhenMerged_ThenItsPointerIsWrittenBeforeTheResource()
        {
            string primary = PatientOnShard(1);
            string secondary = PatientOnShard(2);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);

            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: primary, performer: secondary)) }, CancellationToken.None);

            var expected = new CompartmentPointerEntry(secondary, KnownResourceTypes.Observation, observationId, ShardPlacementHash.GetPatientBucket(primary));
            Assert.Equal(expected, Assert.Single(_shards[2].Pointers));
            Assert.True(_log.IndexOf("putPointers:2") < _log.IndexOf("merge:1"));
        }

        [Fact]
        public async Task GivenAnUpdateThatDropsASecondaryPatient_WhenMerged_ThenTheStalePointerIsDeletedAfterTheResource()
        {
            string primary = PatientOnShard(1);
            string secondary = PatientOnShard(2);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            var key = new ShardResourceKey(KnownResourceTypes.Observation, observationId);
            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: primary, performer: secondary)) }, CancellationToken.None);
            _shards[1].PatientReferences.Add(new PatientReferenceEntry(key, primary));
            _shards[1].PatientReferences.Add(new PatientReferenceEntry(key, secondary));
            _log.Clear();

            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: primary, version: "2")) }, CancellationToken.None);

            Assert.Empty(_shards[2].Pointers);
            Assert.Equal(new[] { "getPatientReferences:1", "merge:1", "deletePointers:2" }, _log);
        }

        [Fact]
        public async Task GivenASubjectChangeInASequentialTransactionThatRollsBack_WhenMerged_ThenThePointerItAddedIsReleased()
        {
            string original = PatientOnShard(1);
            string moved = PatientOnShard(2);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: original)) }, CancellationToken.None);
            _shards[1].PatientReferences.Add(new PatientReferenceEntry(new ShardResourceKey(KnownResourceTypes.Observation, observationId), original));
            var transaction = new FakeCrossShardTransaction();
            _transactionContext.Current.Returns(transaction);

            await _store.MergeAsync(
                new[] { Operation(Observation(observationId, subject: moved, version: "2")) },
                new MergeOptions(enlistTransaction: true, isBundleTransaction: true),
                CancellationToken.None);
            Assert.Single(_shards[2].Pointers);

            transaction.Rollback();
            await transaction.RunRolledBackActionsAsync(CancellationToken.None);

            Assert.All(_shards.Values, shard => Assert.Empty(shard.Pointers));
            Assert.Single(_shards[0].Locators);
        }

        [Fact]
        public async Task GivenASubjectChangeInACrossShardTransactionWithAFailedEntry_WhenMerged_ThenThePointerItAddedIsReleased()
        {
            string original = PatientOnShard(1);
            string moved = PatientOnShard(2);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: original)) }, CancellationToken.None);
            _shards[1].PatientReferences.Add(new PatientReferenceEntry(new ShardResourceKey(KnownResourceTypes.Observation, observationId), original));
            _shards[0].FailTransactionMerge = true;
            ResourceWrapperOperation[] operations =
            {
                Operation(Observation(observationId, subject: moved, version: "2")),
                Operation(Wrapper(KnownResourceTypes.Patient, PatientOnShard(0))),
            };

            MergeOutcome outcome = await _store.MergeAsync(operations, ParallelTransaction, CancellationToken.None);

            Assert.Equal(MergeOutcomeFinalState.CompletedWithFailures, outcome.State);
            Assert.All(_shards.Values, shard => Assert.Empty(shard.Pointers));
            Assert.Single(_shards[0].Locators);
        }

        [Fact]
        public async Task GivenAFailedSubjectChangeWhoseNewPatientIsReferencedByTheCommittedVersion_WhenMerged_ThenThePointerIsKept()
        {
            string original = PatientOnShard(1);
            string moved = PatientOnShard(2);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            var key = new ShardResourceKey(KnownResourceTypes.Observation, observationId);
            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: original)) }, CancellationToken.None);
            _shards[1].PatientReferences.Add(new PatientReferenceEntry(key, original));
            _shards[0].FailTransactionMerge = true;
            ResourceWrapperOperation[] operations =
            {
                Operation(Observation(observationId, subject: moved, version: "2")),
                Operation(Wrapper(KnownResourceTypes.Patient, PatientOnShard(0))),
            };

            // A concurrent update committed the same subject change after this write read the current references.
            _shards[1].OnGetPatientReferences = () => _shards[1].PatientReferences.Add(new PatientReferenceEntry(key, moved));
            await _store.MergeAsync(operations, ParallelTransaction, CancellationToken.None);

            Assert.Equal(new CompartmentPointerEntry(moved, KnownResourceTypes.Observation, observationId, ShardPlacementHash.GetPatientBucket(original)), Assert.Single(_shards[2].Pointers));
        }

        [Fact]
        public async Task GivenAReplicatedResource_WhenMerged_ThenItIsCopiedToEveryOtherShard()
        {
            string practitionerId = IdWithLocatorOnShard(KnownResourceTypes.Practitioner, 1);

            await _store.MergeAsync(new[] { Operation(Wrapper(KnownResourceTypes.Practitioner, practitionerId)) }, CancellationToken.None);

            Assert.Single(_shards[1].Merged);
            Assert.Empty(_shards[1].Replicas);
            Assert.Equal(practitionerId, Assert.Single(_shards[0].Replicas).ResourceId);
            Assert.Equal(practitionerId, Assert.Single(_shards[2].Replicas).ResourceId);
            Assert.Equal(2, _meterFactory.GetSum("Sharding.Replica.Writes"));
        }

        [Fact]
        public async Task GivenAReplicatedResourceWriteThatWritesNothing_WhenMerged_ThenNothingIsCopied()
        {
            string practitionerId = IdWithLocatorOnShard(KnownResourceTypes.Practitioner, 1);
            _shards[1].NoOpIds.Add(practitionerId);

            MergeOutcome outcome = await _store.MergeAsync(new[] { Operation(Wrapper(KnownResourceTypes.Practitioner, practitionerId)) }, CancellationToken.None);

            Assert.True(Assert.Single(outcome.Results).Value.IsOperationSuccessful);
            Assert.All(_shards.Values, shard => Assert.Empty(shard.Replicas));
            Assert.DoesNotContain(_log, l => l.StartsWith("replica:", StringComparison.Ordinal));
        }

        [Fact]
        public async Task GivenAReplicaCopyFails_WhenMerged_ThenTheWriteSucceedsAndTheCopyIsQueuedForRepair()
        {
            string practitionerId = IdWithLocatorOnShard(KnownResourceTypes.Practitioner, 1);
            _shards[2].ReplicaException = new InvalidOperationException("shard unavailable");

            MergeOutcome outcome = await _store.MergeAsync(new[] { Operation(Wrapper(KnownResourceTypes.Practitioner, practitionerId)) }, CancellationToken.None);

            Assert.True(Assert.Single(outcome.Results).Value.IsOperationSuccessful);
            Assert.Single(_shards[0].Replicas);
            await _catalogStore.Received(1).EnqueueReplicaRepairAsync(PractitionerTypeId, practitionerId, 2, "shard unavailable", CancellationToken.None);
            Assert.Equal(1, _meterFactory.GetSum("Sharding.Replica.Failures"));
            Assert.Equal(1, _meterFactory.GetSum("Sharding.Replica.Writes"));
        }

        [Fact]
        public async Task GivenASearchParameter_WhenMerged_ThenItIsWrittenToTheCatalogAndCopiedToEveryShard()
        {
            await _store.MergeAsync(new[] { Operation(Wrapper(KnownResourceTypes.SearchParameter, "sp-1")) }, CancellationToken.None);

            (_, short? bucket) = Assert.Single(_catalog.Merged);
            Assert.Equal(ShardPlacementHash.GetResourceBucket(KnownResourceTypes.SearchParameter, "sp-1"), bucket);
            Assert.All(_shards.Values, shard => Assert.Single(shard.Replicas));
            Assert.All(_shards.Values, shard => Assert.Empty(shard.Merged));
        }

        [Fact]
        public async Task GivenCrossShardTransactionsAreDisabled_WhenATransactionSpansShards_ThenItIsRejectedBeforeAnyResourceIsWritten()
        {
            _configuration.CrossShardTransactionMode = CrossShardTransactionMode.Disabled;

            await Assert.ThrowsAsync<BadRequestException>(
                () => _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None));

            Assert.Empty(_transactions.Started);
            Assert.All(_shards.Values, shard => Assert.Empty(shard.Merged));
        }

        [Fact]
        public async Task GivenAParallelTransactionAcrossShards_WhenMerged_ThenItCommitsInOneCrossShardTransaction()
        {
            MergeOutcome outcome = await _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None);

            Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
            FakeCrossShardTransaction transaction = Assert.Single(_transactions.Started);
            Assert.True(transaction.Committed);
            Assert.True(transaction.Disposed);
            Assert.Equal(new short[] { 0, 1 }, transaction.Enlisted);
            Assert.Single(_shards[0].Merged);
            Assert.Single(_shards[1].Merged);
            Assert.DoesNotContain(_log, e => e.StartsWith("merge:", StringComparison.Ordinal));
            AssertTransactionHeaders(retries: 0, shards: 2);
        }

        [Fact]
        public async Task GivenAConflictInACrossShardTransaction_WhenMerged_ThenTheWholeTransactionIsRetried()
        {
            _shards[1].TransactionMergeExceptions.Enqueue(new ResourceConflictException("conflict"));

            MergeOutcome outcome = await _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None);

            Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
            Assert.Collection(
                _transactions.Started,
                first => Assert.True(first.RolledBack),
                second => Assert.True(second.Committed));
            AssertTransactionHeaders(retries: 1, shards: 2);
        }

        [Fact]
        public async Task GivenACrossShardTransactionThatKeepsConflicting_WhenMerged_ThenItStopsAfterTheRetryLimit()
        {
            _configuration.MaxCrossShardTransactionRetries = 1;
            _shards[1].TransactionMergeExceptions.Enqueue(new ResourceConflictException("conflict"));
            _shards[1].TransactionMergeExceptions.Enqueue(new ResourceConflictException("conflict"));

            await Assert.ThrowsAsync<ResourceConflictException>(
                () => _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None));

            Assert.Equal(2, _transactions.Started.Count);
            Assert.All(_transactions.Started, t => Assert.True(t.RolledBack));
            AssertTransactionHeaders(retries: 1, shards: 2);
        }

        [Fact]
        public async Task GivenANonRetriableFailureInACrossShardTransaction_WhenMerged_ThenItRollsBackWithoutRetrying()
        {
            _shards[0].TransactionMergeExceptions.Enqueue(new InvalidOperationException("boom"));

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None));

            FakeCrossShardTransaction transaction = Assert.Single(_transactions.Started);
            Assert.True(transaction.RolledBack);
            Assert.False(transaction.Committed);
        }

        [Fact]
        public async Task GivenACrossShardTransactionThatTimedOut_WhenAShardMergeFails_ThenItIsNotRetriedAndTheRequestTimesOut()
        {
            _transactions.OnBegin = t => t.TimedOut = true;
            _shards[0].TransactionMergeExceptions.Enqueue(new System.Transactions.TransactionAbortedException("aborted"));

            RequestTimeoutException ex = await Assert.ThrowsAsync<RequestTimeoutException>(
                () => _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None));

            Assert.IsType<System.Transactions.TransactionAbortedException>(ex.InnerException);
            FakeCrossShardTransaction transaction = Assert.Single(_transactions.Started);
            Assert.True(transaction.RolledBack);
        }

        [Fact]
        public async Task GivenAnOpenSequentialTransactionThatTimedOut_WhenAShardMergeFails_ThenTheRequestTimesOut()
        {
            var transaction = new FakeCrossShardTransaction { TimedOut = true };
            _transactionContext.Current.Returns(transaction);
            var failure = new InvalidOperationException("The transaction associated with the current connection has completed but has not been disposed.");
            _shards[0].TransactionMergeExceptions.Enqueue(failure);
            _shards[1].TransactionMergeExceptions.Enqueue(failure);

            RequestTimeoutException ex = await Assert.ThrowsAsync<RequestTimeoutException>(
                () => _store.MergeAsync(TwoShardTransaction(), new MergeOptions(enlistTransaction: true, isBundleTransaction: true), CancellationToken.None));

            Assert.Same(failure, ex.InnerException);
        }

        [Fact]
        public async Task GivenAnOpenSequentialTransactionThatDidNotTimeOut_WhenAShardMergeFails_ThenTheFailureIsUnchanged()
        {
            _transactionContext.Current.Returns(new FakeCrossShardTransaction());
            _shards[0].TransactionMergeExceptions.Enqueue(new InvalidOperationException("boom"));
            _shards[1].TransactionMergeExceptions.Enqueue(new InvalidOperationException("boom"));

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => _store.MergeAsync(TwoShardTransaction(), new MergeOptions(enlistTransaction: true, isBundleTransaction: true), CancellationToken.None));
        }

        [Fact]
        public async Task GivenACrossShardTransactionThatIsCancelled_WhenMerged_ThenTheWholeTransactionIsRetried()
        {
            _shards[1].TransactionMergeExceptions.Enqueue(CreateDistributedTransactionCancelled());

            MergeOutcome outcome = await _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None);

            Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
            Assert.Collection(
                _transactions.Started,
                first => Assert.True(first.RolledBack),
                second => Assert.True(second.Committed));
            AssertTransactionHeaders(retries: 1, shards: 2);
        }

        [Fact]
        public async Task GivenACrossShardTransactionThatKeepsBeingCancelled_WhenRetriesRunOut_ThenItIsAConflict()
        {
            _configuration.MaxCrossShardTransactionRetries = 1;
            _shards[1].TransactionMergeExceptions.Enqueue(CreateDistributedTransactionCancelled());
            _shards[1].TransactionMergeExceptions.Enqueue(CreateDistributedTransactionCancelled());

            await Assert.ThrowsAsync<ResourceConflictException>(
                () => _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None));

            Assert.Equal(2, _transactions.Started.Count);
            Assert.All(_transactions.Started, t => Assert.True(t.RolledBack));
            AssertTransactionHeaders(retries: 1, shards: 2);
        }

        [Fact]
        public async Task GivenACrossShardTransactionThatTimedOut_WhenAShardMergeIsCancelled_ThenTheRequestTimesOut()
        {
            _transactions.OnBegin = t => t.TimedOut = true;
            _shards[0].TransactionMergeExceptions.Enqueue(CreateDistributedTransactionCancelled());

            await Assert.ThrowsAsync<RequestTimeoutException>(
                () => _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None));

            Assert.Single(_transactions.Started);
        }

        [Fact]
        public async Task GivenAnOpenSequentialTransactionThatIsCancelled_WhenAShardMergeFails_ThenItIsAConflict()
        {
            _transactionContext.Current.Returns(new FakeCrossShardTransaction());
            _shards[0].TransactionMergeExceptions.Enqueue(CreateDistributedTransactionCancelled());
            _shards[1].TransactionMergeExceptions.Enqueue(CreateDistributedTransactionCancelled());

            await Assert.ThrowsAsync<ResourceConflictException>(
                () => _store.MergeAsync(TwoShardTransaction(), new MergeOptions(enlistTransaction: true, isBundleTransaction: true), CancellationToken.None));
        }

        [Fact]
        public async Task GivenAnOpenSequentialTransactionThatTimedOut_WhenAShardMergeIsCancelled_ThenTheRequestTimesOut()
        {
            _transactionContext.Current.Returns(new FakeCrossShardTransaction { TimedOut = true });
            _shards[0].TransactionMergeExceptions.Enqueue(CreateDistributedTransactionCancelled());
            _shards[1].TransactionMergeExceptions.Enqueue(CreateDistributedTransactionCancelled());

            await Assert.ThrowsAsync<RequestTimeoutException>(
                () => _store.MergeAsync(TwoShardTransaction(), new MergeOptions(enlistTransaction: true, isBundleTransaction: true), CancellationToken.None));
        }

        [Fact]
        public void GivenAnUnknownCommitOutcomeCausedByACancellation_WhenClassified_ThenItIsNotACancelledTransaction()
        {
            var inDoubt = new System.Transactions.TransactionInDoubtException("in doubt", CreateDistributedTransactionCancelled());

            Assert.False(ShardedFhirDataStore.IsDistributedTransactionCancelled(inDoubt));
            Assert.True(ShardedFhirDataStore.IsDistributedTransactionCancelled(new AggregateException(new InvalidOperationException("outer", CreateDistributedTransactionCancelled()))));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GivenACrossShardCommitWithAnUnknownOutcome_WhenMerged_ThenItIsNotRetried(bool wrapped)
        {
            _transactions.OnBegin = t => t.CommitException = wrapped
                ? new TransactionFailedException(ElasticCrossShardTransaction.OutcomeUnknownMessage)
                : new System.Transactions.TransactionInDoubtException("in doubt");

            Exception ex = await Assert.ThrowsAnyAsync<Exception>(
                () => _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None));

            Assert.True(ex is TransactionFailedException or System.Transactions.TransactionInDoubtException);
            Assert.Single(_transactions.Started);
        }

        [Fact]
        public async Task GivenACommittedCrossShardTransaction_WhenMerged_ThenEachShardCompletesItsMergeTransactionAfterTheCommit()
        {
            MergeOutcome outcome = await _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None);

            Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
            Assert.Equal(new[] { "committed", "ended" }, _shards[0].TransactionOutcomes);
            Assert.Equal(new[] { "committed", "ended" }, _shards[1].TransactionOutcomes);
        }

        [Fact]
        public async Task GivenAFailedOperationInACrossShardTransaction_WhenMerged_ThenEachShardCompletesItsMergeTransactionAsFailed()
        {
            _shards[1].FailTransactionMerge = true;

            MergeOutcome outcome = await _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None);

            Assert.Equal(MergeOutcomeFinalState.CompletedWithFailures, outcome.State);
            Assert.Equal(new[] { "rolledBack", "ended" }, _shards[0].TransactionOutcomes);
            Assert.Equal(new[] { "rolledBack", "ended" }, _shards[1].TransactionOutcomes);
        }

        [Fact]
        public async Task GivenARetriedCrossShardTransaction_WhenMerged_ThenEachAttemptCompletesItsMergeTransactions()
        {
            _shards[1].TransactionMergeExceptions.Enqueue(new ResourceConflictException("conflict"));

            await _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None);

            Assert.Equal(new[] { "rolledBack", "ended", "committed", "ended" }, _shards[1].TransactionOutcomes);
        }

        [Fact]
        public async Task GivenACrossShardCommitInDoubt_WhenMerged_ThenTheMergeTransactionsAreLeftToTheWatchdogAndTheirHeartbeatsStop()
        {
            _transactions.OnBegin = t =>
            {
                t.CommitException = new TransactionFailedException(ElasticCrossShardTransaction.OutcomeUnknownMessage);
                t.OutcomeUnknown = true;
            };

            await Assert.ThrowsAsync<TransactionFailedException>(
                () => _store.MergeAsync(TwoShardTransaction(), ParallelTransaction, CancellationToken.None));

            Assert.Equal(new[] { "ended" }, _shards[0].TransactionOutcomes);
            Assert.Equal(new[] { "ended" }, _shards[1].TransactionOutcomes);
        }

        [Fact]
        public async Task GivenAFailedOperationInACrossShardTransaction_WhenMerged_ThenItRollsBackAndWritesNoReplicas()
        {
            _shards[1].FailTransactionMerge = true;
            ResourceWrapperOperation[] operations =
            {
                Operation(Wrapper(KnownResourceTypes.Patient, PatientOnShard(0))),
                Operation(Wrapper(KnownResourceTypes.Patient, PatientOnShard(1))),
                Operation(Wrapper(KnownResourceTypes.Practitioner, "practitioner-1")),
            };

            MergeOutcome outcome = await _store.MergeAsync(operations, ParallelTransaction, CancellationToken.None);

            Assert.Equal(MergeOutcomeFinalState.CompletedWithFailures, outcome.State);
            FakeCrossShardTransaction transaction = Assert.Single(_transactions.Started);
            Assert.True(transaction.RolledBack);
            Assert.False(transaction.Committed);
            Assert.All(_shards.Values, shard => Assert.Empty(shard.Replicas));
        }

        [Fact]
        public async Task GivenAParallelTransactionOnOneShard_WhenMerged_ThenItUsesTheShardsOwnTransaction()
        {
            ResourceWrapperOperation[] operations = { Operation(Wrapper(KnownResourceTypes.Patient, PatientOnShard(2))) };

            await _store.MergeAsync(operations, ParallelTransaction, CancellationToken.None);

            Assert.Empty(_transactions.Started);
            Assert.Equal(new[] { "merge:2" }, _log);
            AssertTransactionHeaders(retries: 0, shards: 1);
        }

        [Fact]
        public async Task GivenResourcesOnSeveralShardsOutsideATransaction_WhenMerged_ThenNoCrossShardTransactionIsStarted()
        {
            await _store.MergeAsync(TwoShardTransaction(), MergeOptions.Default, CancellationToken.None);

            Assert.Empty(_transactions.Started);
            Assert.False(_httpContext.Response.Headers.ContainsKey(ShardingResponseHeaders.TransactionShards));
        }

        [Fact]
        public async Task GivenAnOpenSequentialTransaction_WhenMerged_ThenCatalogAndShardWritesEnlistAndReplicationWaitsForTheCommit()
        {
            var transaction = new FakeCrossShardTransaction();
            _transactionContext.Current.Returns(transaction);
            ResourceWrapperOperation[] operations =
            {
                Operation(Wrapper(KnownResourceTypes.Patient, PatientOnShard(0))),
                Operation(Wrapper(KnownResourceTypes.Patient, PatientOnShard(1))),
                Operation(Wrapper(KnownResourceTypes.SearchParameter, "sp-1")),
            };

            await _store.MergeAsync(operations, new MergeOptions(enlistTransaction: true, isBundleTransaction: true), CancellationToken.None);

            Assert.Empty(_transactions.Started);
            Assert.Contains("txMerge:0", _log);
            Assert.Contains("txMerge:1", _log);
            Assert.Contains($"txMerge:{ShardStoreProvider.CatalogShardId}", _log);
            Assert.DoesNotContain(_log, e => e.StartsWith("merge:", StringComparison.Ordinal));
            Assert.Equal(new short[] { ShardStoreProvider.CatalogShardId, 0, 1 }, transaction.Enlisted.Order());
            Assert.All(_shards.Values, shard => Assert.Empty(shard.Replicas));

            await transaction.CommitAsync(CancellationToken.None);
            await transaction.RunCommittedActionsAsync(CancellationToken.None);

            Assert.All(_shards.Values, shard => Assert.Single(shard.Replicas));
        }

        [Fact]
        public async Task GivenAnOpenSequentialTransactionThatRollsBack_WhenMerged_ThenNoReplicasAreWritten()
        {
            var transaction = new FakeCrossShardTransaction();
            _transactionContext.Current.Returns(transaction);

            await _store.MergeAsync(new[] { Operation(Wrapper(KnownResourceTypes.SearchParameter, "sp-1")) }, new MergeOptions(enlistTransaction: true, isBundleTransaction: true), CancellationToken.None);
            transaction.Dispose();

            Assert.True(transaction.RolledBack);
            Assert.Equal(0, transaction.PendingCommittedActions);
            Assert.All(_shards.Values, shard => Assert.Empty(shard.Replicas));
        }

        [Fact]
        public async Task GivenResourcesOnSeveralShards_WhenMergedOutsideATransaction_ThenEachShardWritesItsOwn()
        {
            string first = PatientOnShard(0);
            string second = PatientOnShard(2);

            MergeOutcome outcome = await _store.MergeAsync(
                new[] { Operation(Wrapper(KnownResourceTypes.Patient, first)), Operation(Wrapper(KnownResourceTypes.Patient, second)) },
                CancellationToken.None);

            Assert.Equal(2, outcome.Results.Count);
            Assert.Equal(first, Assert.Single(_shards[0].Merged).Wrapper.ResourceId);
            Assert.Equal(second, Assert.Single(_shards[2].Merged).Wrapper.ResourceId);
        }

        [Fact]
        public async Task GivenALocatedResourceWithoutALocator_WhenRead_ThenNothingIsReturnedAndNoShardIsQueried()
        {
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);

            ResourceWrapper result = await _store.GetAsync(new ResourceKey(KnownResourceTypes.Observation, observationId), CancellationToken.None);

            Assert.Null(result);
            Assert.Equal(new[] { "getLocators:0" }, _log);
        }

        [Fact]
        public async Task GivenAPlacedResource_WhenHardDeleted_ThenItsPointersAndLocatorAreRemoved()
        {
            string primary = PatientOnShard(1);
            string secondary = PatientOnShard(2);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            var key = new ShardResourceKey(KnownResourceTypes.Observation, observationId);
            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: primary, performer: secondary)) }, CancellationToken.None);
            _shards[1].PatientReferences.Add(new PatientReferenceEntry(key, secondary));

            await _store.HardDeleteAsync(new ResourceKey(KnownResourceTypes.Observation, observationId), keepCurrentVersion: false, allowPartialSuccess: false, CancellationToken.None);

            Assert.Single(_shards[1].HardDeleted);
            Assert.Empty(_shards[2].Pointers);
            Assert.Empty(_shards[0].Locators);
        }

        private static ResourceWrapperOperation[] CrossShardTransactionWithAnObservation(string observationId) =>
            new[]
            {
                Operation(Observation(observationId, subject: PatientOnShard(1), performer: PatientOnShard(2))),
                Operation(Wrapper(KnownResourceTypes.Patient, PatientOnShard(0))),
            };

        private static Microsoft.Data.SqlClient.SqlException CreateDistributedTransactionCancelled() =>
            Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage.SqlExceptionFactory.GetSqlException(FhirSqlErrorCodes.DistributedTransactionCancelled, "The Microsoft Distributed Transaction Coordinator (MS DTC) has cancelled the distributed transaction.");

        private static ResourceWrapperOperation[] TwoShardTransaction() =>
            new[]
            {
                Operation(Wrapper(KnownResourceTypes.Patient, PatientOnShard(0))),
                Operation(Wrapper(KnownResourceTypes.Patient, PatientOnShard(1))),
            };

        private static string PatientOnShard(short shardId, string prefix = "patient")
            => FindId(prefix, id => ShardPlacementHash.GetPatientBucket(id), shardId);

        private static string IdWithLocatorOnShard(string resourceType, short shardId)
            => FindId(resourceType.ToLowerInvariant(), id => ShardPlacementHash.GetResourceBucket(resourceType, id), shardId);

        private static string FindId(string prefix, Func<string, short> bucketOf, short shardId)
        {
            for (int i = 0; ; i++)
            {
                string id = $"{prefix}-{i}";
                if (ShardMapSnapshot.GetDefaultShardOrdinal(bucketOf(id), 3) == shardId)
                {
                    return id;
                }
            }
        }

        private static ResourceWrapperOperation Operation(ResourceWrapper wrapper)
            => new(wrapper, allowCreate: true, keepHistory: true, weakETag: null, requireETagOnUpdate: false, keepVersion: false, bundleResourceContext: null);

        private static ResourceWrapper Observation(string id, string subject, string performer = null, string version = "1")
        {
            var indices = new List<SearchIndexEntry> { Reference("subject", subject) };
            if (performer != null)
            {
                indices.Add(Reference("performer", performer));
            }

            return Wrapper(KnownResourceTypes.Observation, id, indices, version);
        }

        private static ResourceWrapper Wrapper(string resourceType, string id, IReadOnlyCollection<SearchIndexEntry> indices = null, string version = "1")
            => new(
                id,
                version,
                resourceType,
                new RawResource("{}", FhirResourceFormat.Json, isMetaSet: false),
                new ResourceRequest("PUT"),
                DateTimeOffset.UtcNow,
                deleted: false,
                indices ?? Array.Empty<SearchIndexEntry>(),
                compartmentIndices: null,
                lastModifiedClaims: null);

        private static SearchIndexEntry Reference(string code, string patientId)
            => new(new SearchParameterInfo(code, code), new ReferenceSearchValue(ReferenceKind.InternalOrExternal, null, KnownResourceTypes.Patient, patientId));

        private void AssertNoPlacementLeft(string observationId)
        {
            Assert.DoesNotContain(new ShardResourceKey(KnownResourceTypes.Observation, observationId), _shards[0].Locators.Keys);
            Assert.All(_shards.Values, shard => Assert.Empty(shard.Pointers));
            Assert.Equal(1, _meterFactory.GetSum("Sharding.Locators.Released"));
        }

        private IHttpContextAccessor HttpContextAccessor()
        {
            IHttpContextAccessor accessor = Substitute.For<IHttpContextAccessor>();
            accessor.HttpContext.Returns(_httpContext);
            return accessor;
        }

        private void AssertTransactionHeaders(int retries, int shards)
        {
            Assert.Equal(retries.ToString(System.Globalization.CultureInfo.InvariantCulture), _httpContext.Response.Headers[ShardingResponseHeaders.TransactionRetries].ToString());
            Assert.Equal(shards.ToString(System.Globalization.CultureInfo.InvariantCulture), _httpContext.Response.Headers[ShardingResponseHeaders.TransactionShards].ToString());
        }
    }
}
