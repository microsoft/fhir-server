// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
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
    public sealed class ShardedImporterTests : IDisposable
    {
        private const short PractitionerTypeId = 42;

        private readonly ShardMapSnapshot _map = ShardMapSnapshot.CreateDefault(new short[] { 0, 1, 2 });
        private readonly List<string> _log = new();
        private readonly Dictionary<short, FakeShardStore> _shards;
        private readonly FakeShardStore _catalog;
        private readonly IShardCatalogStore _catalogStore = Substitute.For<IShardCatalogStore>();
        private readonly IImportErrorStore _errorStore = Substitute.For<IImportErrorStore>();
        private readonly TestMeterFactory _meterFactory = new();
        private readonly OperationsConfiguration _operations = new();
        private readonly ShardedImporter _importer;

        public ShardedImporterTests()
        {
            ModelInfoProvider.SetProvider(MockModelInfoProviderBuilder.Create(FhirSpecification.R4).AddKnownTypes("Practitioner", "SearchParameter", "Group").Build());

            _shards = _map.ShardIds.ToDictionary(id => id, id => new FakeShardStore(id, _log));
            _catalog = new FakeShardStore(ShardStoreProvider.CatalogShardId, _log);

            IShardStoreProvider provider = Substitute.For<IShardStoreProvider>();
            provider.Catalog.Returns(_catalog);
            provider.GetShard(Arg.Any<short>()).Returns(call => _shards[call.ArgAt<short>(0)]);

            IShardMap shardMap = Substitute.For<IShardMap>();
            shardMap.GetAsync(Arg.Any<CancellationToken>()).Returns(_map);

            var compartments = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                { KnownResourceTypes.Observation, new[] { "performer", "subject" } },
                { KnownResourceTypes.Group, new[] { "member" } },
            };
            ICompartmentDefinitionManager manager = Substitute.For<ICompartmentDefinitionManager>();
            manager
                .TryGetSearchParamsInDefinitionOrder(Arg.Any<string>(), CompartmentType.Patient, out Arg.Any<IReadOnlyList<string>>())
                .Returns(call =>
                {
                    bool found = compartments.TryGetValue(call.ArgAt<string>(0), out string[] parameters);
                    call[2] = found ? parameters : null;
                    return found;
                });

            var placement = new ResourcePlacementPolicy(new PrimaryPatientResolver(manager), Options.Create(new ShardingConfiguration()));

            ISqlServerFhirModel model = Substitute.For<ISqlServerFhirModel>();
            model.GetResourceTypeId(KnownResourceTypes.Practitioner).Returns(PractitionerTypeId);

            var readiness = new ShardReadiness();
            readiness.SetReady();

            _operations.Import.TransactionSize = 100_000;

            _importer = new ShardedImporter(
                provider,
                shardMap,
                placement,
                _catalogStore,
                model,
                readiness,
                new ShardingMetrics(_meterFactory),
                Options.Create(_operations),
                NullLogger<ShardedImporter>.Instance);
        }

        public void Dispose() => _meterFactory.Dispose();

        [Fact]
        public async Task GivenChildrenBeforeTheirPatients_WhenImportedInAnyOrder_ThenEachResourceIsPlacedWithItsPatient()
        {
            string patientId = PatientOnShard(2);
            ImportResource patient = Import(Wrapper(KnownResourceTypes.Patient, patientId));
            ImportResource observation = Import(Observation("obs-1", subject: patientId));

            ImportProcessingProgress progress = await ImportAsync(observation, patient);

            short patientBucket = ShardPlacementHash.GetPatientBucket(patientId);
            Assert.Equal(2, progress.SucceededResources);
            Assert.Equal(new[] { KnownResourceTypes.Observation, KnownResourceTypes.Patient }, _shards[2].Imported.Select(i => i.Wrapper.ResourceTypeName));
            Assert.All(_shards[2].Imported, i => Assert.Equal(patientBucket, i.Bucket));
            Assert.Empty(_shards[0].Imported);
            Assert.Empty(_shards[1].Imported);
            Assert.DoesNotContain(_log, e => e.StartsWith("get:", StringComparison.Ordinal));
        }

        [Fact]
        public async Task GivenTheSameResourcesInAnotherOrderAndBatching_WhenImported_ThenThePlacementIsTheSame()
        {
            ImportResource[] resources = Enumerable.Range(0, 30)
                .Select(i => Import(Observation($"obs-{i}", subject: $"patient-{i % 7}", performer: $"patient-{(i + 3) % 7}")))
                .Concat(Enumerable.Range(0, 7).Select(i => Import(Wrapper(KnownResourceTypes.Patient, $"patient-{i}"))))
                .ToArray();

            await ImportAsync(resources);
            Dictionary<ShardResourceKey, short?> first = ImportedBuckets();

            foreach (FakeShardStore shard in _shards.Values)
            {
                shard.Imported.Clear();
                shard.Locators.Clear();
            }

            _operations.Import.TransactionSize = 4;
            await ImportAsync(resources.Reverse().ToArray());

            Assert.Equal(first.OrderBy(p => p.Key.ToString()), ImportedBuckets().OrderBy(p => p.Key.ToString()));
        }

        [Fact]
        public async Task GivenAFileOfOneShardsResources_WhenImported_ThenTheBatchIsImportedWithOneCall()
        {
            string[] patients = Enumerable.Range(0, 5).Select(i => PatientOnShard(1, $"p{i}-")).ToArray();
            ImportResource[] resources = patients
                .SelectMany(p => new[] { Import(Wrapper(KnownResourceTypes.Patient, p)), Import(Observation($"obs-{p}", subject: p)) })
                .ToArray();

            await ImportAsync(resources);

            Assert.Equal(new[] { "import:1" }, _log.Where(e => e.StartsWith("import:", StringComparison.Ordinal)));
            Assert.Equal(10, _shards[1].Imported.Count);
            Assert.All(_shards[1].Imported, i => Assert.NotNull(i.Bucket));
        }

        [Fact]
        public async Task GivenAnExistingLocator_WhenTheResourceIsImportedWithAnotherPatient_ThenItKeepsItsHome()
        {
            string originalPatient = PatientOnShard(2);
            string newPatient = PatientOnShard(1);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            short originalBucket = ShardPlacementHash.GetPatientBucket(originalPatient);
            _shards[0].ConcurrentLocators[new ShardResourceKey(KnownResourceTypes.Observation, observationId)] = originalBucket;

            await ImportAsync(Import(Observation(observationId, subject: newPatient)));

            (_, short? bucket) = Assert.Single(_shards[2].Imported);
            Assert.Equal(originalBucket, bucket);
            Assert.Empty(_shards[1].Imported);
            Assert.Contains(new CompartmentPointerEntry(newPatient, KnownResourceTypes.Observation, observationId, originalBucket), _shards[1].Pointers);
        }

        [Fact]
        public async Task GivenSeveralVersionsOfAResource_WhenImported_ThenTheEarliestVersionPlacesIt()
        {
            string firstPatient = PatientOnShard(0);
            string laterPatient = PatientOnShard(2);

            await ImportAsync(
                Import(Observation("obs-1", subject: laterPatient, version: "2"), keepVersion: true, index: 0),
                Import(Observation("obs-1", subject: firstPatient, version: "1"), keepVersion: true, index: 1));

            Assert.Equal(2, _shards[0].Imported.Count);
            Assert.Empty(_shards[2].Imported);
            short firstBucket = ShardPlacementHash.GetPatientBucket(firstPatient);
            Assert.Contains(new CompartmentPointerEntry(laterPatient, KnownResourceTypes.Observation, "obs-1", firstBucket), _shards[2].Pointers);
        }

        [Fact]
        public async Task GivenAGroupWithManyMembers_WhenImported_ThenPointersAreWrittenWithOneCallPerShard()
        {
            SearchIndexEntry[] members = Enumerable.Range(0, 10_000).Select(i => Reference("member", $"member-{i}")).ToArray();

            await ImportAsync(Import(Wrapper(KnownResourceTypes.Group, "cohort", members)));

            short home = ShardPlacementHash.GetPatientBucket("member-0");
            Assert.True(_log.Count(e => e.StartsWith("putPointers:", StringComparison.Ordinal)) <= _map.ShardIds.Count);
            int expected = Enumerable.Range(0, 10_000).Count(i => ShardPlacementHash.GetPatientBucket($"member-{i}") != home);
            Assert.Equal(expected, _shards.Values.Sum(s => s.Pointers.Count));
        }

        [Fact]
        public async Task GivenAnInitialLoad_WhenImported_ThenPatientReferencesAreNotReadAndPointersAreNotDeleted()
        {
            await ImportAsync(Import(Observation("obs-1", subject: PatientOnShard(0), performer: PatientOnShard(1))));

            Assert.DoesNotContain(_log, e => e.StartsWith("getPatientReferences", StringComparison.Ordinal) || e.StartsWith("deletePointers", StringComparison.Ordinal));
            Assert.Single(_shards[1].Pointers);
        }

        [Fact]
        public async Task GivenAnIncrementalLoadThatDropsAPatient_WhenImported_ThenItsPointerIsDeleted()
        {
            string primary = PatientOnShard(0);
            string dropped = PatientOnShard(1);
            string kept = PatientOnShard(2);
            short home = ShardPlacementHash.GetPatientBucket(primary);
            var key = new ShardResourceKey(KnownResourceTypes.Observation, "obs-1");
            _shards[0].ConcurrentLocators[key] = home;
            _shards[0].PatientReferences.AddRange(new[] { new PatientReferenceEntry(key, primary), new PatientReferenceEntry(key, dropped) });
            _shards[1].Pointers.Add(new CompartmentPointerEntry(dropped, key.ResourceType, key.ResourceId, home));
            _shards[0].OnImported = () =>
            {
                _shards[0].PatientReferences.Clear();
                _shards[0].PatientReferences.AddRange(new[] { new PatientReferenceEntry(key, primary), new PatientReferenceEntry(key, kept) });
            };

            await ImportAsync(ImportMode.IncrementalLoad, Import(Observation("obs-1", subject: primary, performer: kept)));

            Assert.Empty(_shards[1].Pointers);
            Assert.Single(_shards[2].Pointers);
        }

        [Fact]
        public async Task GivenAnIncrementalLoadWhoseShardFails_WhenImported_ThenTheJobFailsAndPointersAreKept()
        {
            string primary = PatientOnShard(0);
            string dropped = PatientOnShard(1);
            short home = ShardPlacementHash.GetPatientBucket(primary);
            var key = new ShardResourceKey(KnownResourceTypes.Observation, "obs-1");
            _shards[0].ConcurrentLocators[key] = home;
            _shards[0].PatientReferences.AddRange(new[] { new PatientReferenceEntry(key, primary), new PatientReferenceEntry(key, dropped) });
            _shards[1].Pointers.Add(new CompartmentPointerEntry(dropped, key.ResourceType, key.ResourceId, home));
            _shards[0].ImportException = new InvalidOperationException("shard down");

            await Assert.ThrowsAsync<InvalidOperationException>(() => ImportAsync(ImportMode.IncrementalLoad, Import(Observation("obs-1", subject: primary))));

            Assert.Single(_shards[1].Pointers);
            Assert.DoesNotContain(_log, e => e.StartsWith("deletePointers", StringComparison.Ordinal));
        }

        [Fact]
        public async Task GivenANewResourceWhoseShardFails_WhenImported_ThenItsLocatorAndPointersAreReleased()
        {
            string primary = PatientOnShard(1);
            string secondary = PatientOnShard(2);
            _shards[1].ImportException = new InvalidOperationException("shard down");

            await Assert.ThrowsAsync<InvalidOperationException>(() => ImportAsync(ImportMode.IncrementalLoad, Import(Observation("obs-1", subject: primary, performer: secondary))));

            Assert.All(_shards.Values, s => Assert.Empty(s.Locators));
            Assert.All(_shards.Values, s => Assert.Empty(s.Pointers));
        }

        [Fact]
        public async Task GivenAReplicatedResource_WhenACopyFails_ThenTheImportSucceedsAndTheCopyIsQueuedForRepair()
        {
            string practitionerId = IdWithLocatorOnShard(KnownResourceTypes.Practitioner, 0);
            _shards[2].ReplicaException = new InvalidOperationException("shard down");

            ImportProcessingProgress progress = await ImportAsync(Import(Wrapper(KnownResourceTypes.Practitioner, practitionerId)));

            Assert.Equal(1, progress.SucceededResources);
            Assert.Single(_shards[0].Imported);
            Assert.Single(_shards[1].Replicas);
            await _catalogStore.Received(1).EnqueueReplicaRepairAsync(PractitionerTypeId, practitionerId, 2, Arg.Any<string>(), Arg.Any<CancellationToken>());
            await _catalogStore.DidNotReceive().EnqueueReplicaRepairAsync(Arg.Any<short>(), Arg.Any<string>(), 1, Arg.Any<string>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenASearchParameter_WhenImported_ThenItIsImportedToTheCatalogAndCopiedToEveryShard()
        {
            await ImportAsync(Import(Wrapper(KnownResourceTypes.SearchParameter, "sp-1")));

            Assert.Single(_catalog.Imported);
            Assert.All(_shards.Values, s => Assert.Single(s.Replicas));
        }

        [Fact]
        public async Task GivenResourcesWithImportErrors_WhenImported_ThenTheErrorsAreUploadedAndCounted()
        {
            ImportResource bad = new(5, 0, "bad line");
            ImportResource good = Import(Wrapper(KnownResourceTypes.Patient, "p"), index: 6);
            good.Length = 10;

            ImportProcessingProgress progress = await ImportAsync(bad, good);

            Assert.Equal(1, progress.SucceededResources);
            Assert.Equal(1, progress.FailedResources);
            Assert.Equal(7, progress.CurrentIndex);
            await _errorStore.Received(1).UploadErrorsAsync(Arg.Is<string[]>(e => e.Single() == "bad line"), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenReferencesToTheImportRequestsBase_WhenImported_ThenTheyArePlacedAndPointedLikeRelativeReferences()
        {
            // ImportProcessingJob indexes under a FhirRequestContext whose base comes from the job definition:
            // CreateImportRequestHandler records the $import request's scheme and authority.
            var importContext = new FhirRequestContext(
                method: "Import",
                uriString: "https://fhir.example.com/$import",
                baseUriString: new Uri(new Uri("https://fhir.example.com/$import").GetLeftPart(UriPartial.Authority)).ToString(),
                correlationId: "1",
                requestHeaders: new Dictionary<string, StringValues>(),
                responseHeaders: new Dictionary<string, StringValues>())
            {
                IsBackgroundTask = true,
            };
            RequestContextAccessor<IFhirRequestContext> accessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            accessor.RequestContext.Returns(importContext);
            var parser = new ReferenceSearchValueParser(accessor, Substitute.For<IFhirServerInstanceConfiguration>(), ResourceIdPolicy.Standard);

            string primary = PatientOnShard(0);
            string secondary = PatientOnShard(2);
            ResourceWrapper relative = Wrapper(
                KnownResourceTypes.Observation,
                "obs-relative",
                new[] { Parsed(parser, "subject", $"Patient/{primary}"), Parsed(parser, "performer", $"Patient/{secondary}") });
            ResourceWrapper absolute = Wrapper(
                KnownResourceTypes.Observation,
                "obs-absolute",
                new[] { Parsed(parser, "subject", $"https://fhir.example.com/Patient/{primary}"), Parsed(parser, "performer", $"https://fhir.example.com/Patient/{secondary}") });

            await ImportAsync(Import(relative), Import(absolute, index: 1));

            short home = ShardPlacementHash.GetPatientBucket(primary);
            Assert.Equal(new[] { "obs-absolute", "obs-relative" }, _shards[0].Imported.Select(i => i.Wrapper.ResourceId).OrderBy(id => id, StringComparer.Ordinal));
            Assert.All(_shards[0].Imported, i => Assert.Equal(home, i.Bucket));
            Assert.Contains(new CompartmentPointerEntry(secondary, KnownResourceTypes.Observation, "obs-relative", home), _shards[2].Pointers);
            Assert.Contains(new CompartmentPointerEntry(secondary, KnownResourceTypes.Observation, "obs-absolute", home), _shards[2].Pointers);
            short locatorShard = (short)ShardMapSnapshot.GetDefaultShardOrdinal(ShardPlacementHash.GetResourceBucket(KnownResourceTypes.Observation, "obs-absolute"), 3);
            Assert.Equal(home, _shards[locatorShard].Locators[new ShardResourceKey(KnownResourceTypes.Observation, "obs-absolute")]);
        }

        private static SearchIndexEntry Parsed(ReferenceSearchValueParser parser, string code, string reference)
            => new(new SearchParameterInfo(code, code), parser.Parse(reference));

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

        private static ImportResource Import(ResourceWrapper wrapper, bool keepVersion = false, long index = 0)
            => new(index, 0, 0, keepLastUpdated: false, keepVersion: keepVersion, isDeleted: false, wrapper);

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

        private Task<ImportProcessingProgress> ImportAsync(params ImportResource[] resources) => ImportAsync(ImportMode.InitialLoad, resources);

        private async Task<ImportProcessingProgress> ImportAsync(ImportMode mode, params ImportResource[] resources)
        {
            Channel<ImportResource> channel = Channel.CreateUnbounded<ImportResource>();
            foreach (ImportResource resource in resources)
            {
                await channel.Writer.WriteAsync(resource);
            }

            channel.Writer.Complete();
            return await _importer.Import(channel, _errorStore, mode, allowNegativeVersions: false, eventualConsistency: false, CancellationToken.None);
        }

        private Dictionary<ShardResourceKey, short?> ImportedBuckets()
            => _shards.Values
                .SelectMany(s => s.Imported)
                .GroupBy(i => new ShardResourceKey(i.Wrapper.ResourceTypeName, i.Wrapper.ResourceId))
                .ToDictionary(g => g.Key, g => g.Single().Bucket);
    }
}
