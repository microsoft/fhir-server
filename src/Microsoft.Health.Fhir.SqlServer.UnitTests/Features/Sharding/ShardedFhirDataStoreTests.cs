// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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

        private readonly ShardMapSnapshot _map = ShardMapSnapshot.CreateDefault(new short[] { 0, 1, 2 });
        private readonly List<string> _log = new();
        private readonly Dictionary<short, FakeShardStore> _shards;
        private readonly FakeShardStore _catalog;
        private readonly IShardCatalogStore _catalogStore = Substitute.For<IShardCatalogStore>();
        private readonly TestMeterFactory _meterFactory = new();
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
            Assert.DoesNotContain(_log, e => e.StartsWith("putLocators", StringComparison.Ordinal) || e.StartsWith("getLocators", StringComparison.Ordinal));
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
            Assert.Equal(new[] { "getLocators:0", "putLocators:0", "merge:1" }, _log);
        }

        [Fact]
        public async Task GivenAnExistingLocator_WhenTheResourceChangesPatient_ThenItStaysInItsOriginalBucket()
        {
            string originalPatient = PatientOnShard(2);
            string newPatient = PatientOnShard(1);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            short originalBucket = ShardPlacementHash.GetPatientBucket(originalPatient);
            _shards[0].Locators[new ShardResourceKey(KnownResourceTypes.Observation, observationId)] = originalBucket;

            await _store.MergeAsync(new[] { Operation(Observation(observationId, subject: newPatient)) }, CancellationToken.None);

            (_, short? bucket) = Assert.Single(_shards[2].Merged);
            Assert.Equal(originalBucket, bucket);
            Assert.Empty(_shards[1].Merged);
            Assert.DoesNotContain("putLocators:0", _log);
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
        public async Task GivenATransactionAcrossShards_WhenMerged_ThenItIsRejectedBeforeAnyResourceIsWritten()
        {
            ResourceWrapperOperation[] operations =
            {
                Operation(Wrapper(KnownResourceTypes.Patient, PatientOnShard(0))),
                Operation(Wrapper(KnownResourceTypes.Patient, PatientOnShard(1))),
            };

            await Assert.ThrowsAsync<BadRequestException>(
                () => _store.MergeAsync(operations, new MergeOptions(enlistTransaction: true, isBundleTransaction: true), CancellationToken.None));

            Assert.All(_shards.Values, shard => Assert.Empty(shard.Merged));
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
    }
}
