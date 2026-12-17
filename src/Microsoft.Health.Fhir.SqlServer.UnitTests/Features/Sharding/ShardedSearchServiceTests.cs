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
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using SqlContinuationToken = Microsoft.Health.Fhir.SqlServer.Features.Search.ContinuationToken;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    [Collection(Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.ModelInfoProviderSerialCollection.Name)]
    public sealed class ShardedSearchServiceTests : IDisposable
    {
        private static readonly string[] TypeNames = { "Group", KnownResourceTypes.Observation, KnownResourceTypes.Patient, KnownResourceTypes.Practitioner, KnownResourceTypes.SearchParameter, "Device" };

        private static readonly SearchParameterInfo TypeParameter = new(SearchParameterNames.ResourceType, SearchParameterNames.ResourceType, SearchParamType.Token);
        private static readonly SearchParameterInfo IdParameter = new(SearchParameterNames.Id, SearchParameterNames.Id, SearchParamType.Token);
        private static readonly SearchParameterInfo LastUpdatedParameter = new(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated, SearchParamType.Date);
        private static readonly SearchParameterInfo DateParameter = new("date", "date", SearchParamType.Date);
        private static readonly SearchParameterInfo SubjectParameter = new("subject", "subject", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/clinical-subject"), targetResourceTypes: new[] { "Group", KnownResourceTypes.Patient });
        private static readonly SearchParameterInfo PerformerParameter = new("performer", "performer", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Observation-performer"), targetResourceTypes: new[] { KnownResourceTypes.Patient, KnownResourceTypes.Practitioner });
        private static readonly SearchParameterInfo MemberParameter = new("member", "member", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Group-member"), targetResourceTypes: new[] { KnownResourceTypes.Patient });
        private static readonly SearchParameterInfo DevicePatientParameter = new("patient", "patient", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Device-patient"), targetResourceTypes: new[] { KnownResourceTypes.Patient });
        private static readonly SearchParameterInfo NameParameter = new("name", "name", SearchParamType.String);
        private static readonly SearchParameterInfo CodeParameter = new("code", "code", SearchParamType.Token);

        // Groups of names in the order SQL Server's Latin1_General_100_CI_AI_SC sorts them, as read from SQL Server 2025: its word
        // sort gives apostrophes and hyphens minimal weight but still uses them to break ties, while spaces, case and accents
        // behave as usual. Names in a group are equal under the collation.
        private static readonly string[] WordSortOrder =
        {
            "co op", "coop", "co-op|Co-Op", "Cummings", "D Amore", "Dab", "D'Ab", "Dach", "Damore|DAMORE|dámore", "D'Amore", "D-Amore", "Daniel",
            "Dávila|davila", "Davila Smith", "DavilaSmith", "Davila-Smith", "O Connell", "Oconnell|OConnell", "O'Connell", "O-Connell", "O'Keefe", "Okon", "O'Kon",
        };

        private readonly ShardMapSnapshot _map = ShardMapSnapshot.CreateDefault(new short[] { 0, 1, 2 });
        private readonly List<string> _log = new();
        private readonly Dictionary<short, FakeShardStore> _shards;
        private readonly FakeShardStore _catalog;
        private readonly TestMeterFactory _meterFactory = new();
        private readonly IFhirRequestContext _requestContext = Substitute.For<IFhirRequestContext>();
        private readonly AccessControlContext _accessControl = new();
        private readonly ISearchParameterDefinitionManager _definitions = Substitute.For<ISearchParameterDefinitionManager>();
        private readonly ShardedSearchService _service;

        public ShardedSearchServiceTests()
        {
            ModelInfoProvider.SetProvider(MockModelInfoProviderBuilder.Create(FhirSpecification.R4).AddKnownTypes("Practitioner", "SearchParameter", "Group", "Device").Build());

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
                    string[] parameters = call.ArgAt<string>(0) switch
                    {
                        KnownResourceTypes.Observation => new[] { "performer", "subject" },
                        KnownResourceTypes.Patient => new[] { "link" },
                        "Group" => new[] { "member" },
                        _ => null,
                    };
                    call[2] = parameters;
                    return parameters != null;
                });

            var resolver = new PrimaryPatientResolver(compartments);
            var placement = new ResourcePlacementPolicy(resolver, Options.Create(new ShardingConfiguration()));

            ISqlServerFhirModel model = Substitute.For<ISqlServerFhirModel>();
            model.ResourceTypeIdRange.Returns(((short)1, (short)TypeNames.Length));
            model.GetResourceTypeName(Arg.Any<short>()).Returns(call => TypeNames[call.ArgAt<short>(0) - 1]);
            model.GetResourceTypeId(Arg.Any<string>()).Returns(call => TypeId(call.ArgAt<string>(0)));
            model.TryGetResourceTypeId(Arg.Any<string>(), out Arg.Any<short>()).Returns(call =>
            {
                int index = Array.IndexOf(TypeNames, call.ArgAt<string>(0));
                call[1] = (short)(index + 1);
                return index >= 0;
            });

            var readiness = new ShardReadiness();
            readiness.SetReady();

            var metrics = new ShardingMetrics(_meterFactory);

            var dataStore = new ShardedFhirDataStore(
                provider,
                shardMap,
                placement,
                Substitute.For<IShardCatalogStore>(),
                model,
                readiness,
                Substitute.For<IBundleOrchestrator>(),
                Substitute.For<RequestContextAccessor<IFhirRequestContext>>(),
                Substitute.For<ISqlRetryService>(),
                metrics,
                new FakeCrossShardTransactionFactory(),
                Substitute.For<ICrossShardTransactionContext>(),
                new ShardingResponseHeaders(Substitute.For<Microsoft.AspNetCore.Http.IHttpContextAccessor>()),
                Options.Create(new ShardingConfiguration()),
                NullLogger<ShardedFhirDataStore>.Instance);

            _definitions.GetSearchParameter(KnownResourceTypes.Resource, SearchParameterNames.ResourceType).Returns(TypeParameter);
            _definitions.GetSearchParameter(KnownResourceTypes.Resource, SearchParameterNames.Id).Returns(IdParameter);

            _requestContext.AccessControlContext.Returns(_accessControl);
            _requestContext.BundleIssues.Returns(new List<OperationOutcomeIssue>());
            var requestContextAccessor = new FhirRequestContextAccessor { RequestContext = _requestContext };

            _service = new ShardedSearchService(
                Substitute.For<ISearchOptionsFactory>(),
                dataStore,
                provider,
                shardMap,
                readiness,
                placement,
                resolver,
                model,
                () => _definitions,
                requestContextAccessor,
                metrics,
                NullLogger<ShardedSearchService>.Instance);
        }

        public void Dispose() => _meterFactory.Dispose();

        [Fact]
        public async Task GivenResultsOnEveryShard_WhenPaged_ThenEachResultIsReturnedOnceInTypeThenSurrogateIdOrder()
        {
            Serve(0, Rows(KnownResourceTypes.Observation, 1, 4, 7, 10).Concat(Rows(KnownResourceTypes.Patient, 2)));
            Serve(1, Rows(KnownResourceTypes.Observation, 2, 5, 8).Concat(Rows(KnownResourceTypes.Patient, 1)));
            Serve(2, Rows(KnownResourceTypes.Observation, 3, 6, 9));

            List<string> results = await ReadAllPagesAsync(Types(KnownResourceTypes.Observation, KnownResourceTypes.Patient), pageSize: 4);

            Assert.Equal(
                Enumerable.Range(1, 10).Select(i => $"Observation/{i}").Concat(new[] { "Patient/1", "Patient/2" }),
                results);
        }

        [Fact]
        public async Task GivenADescendingLastUpdatedSort_WhenPaged_ThenResultsAreMergedBySurrogateIdDescending()
        {
            Serve(0, Rows(KnownResourceTypes.Observation, 1, 4, 7, 10));
            Serve(1, Rows(KnownResourceTypes.Observation, 2, 5, 8));
            Serve(2, Rows(KnownResourceTypes.Observation, 3, 6, 9));

            List<string> results = await ReadAllPagesAsync(Types(KnownResourceTypes.Observation), pageSize: 3, sort: (LastUpdatedParameter, SortOrder.Descending));

            Assert.Equal(Enumerable.Range(1, 10).Reverse().Select(i => $"Observation/{i}"), results);
        }

        [Fact]
        public async Task GivenATokenFromAnotherShardMapVersion_WhenSearched_ThenTheTokenIsRejected()
        {
            string token = new ShardedContinuationToken(_map.MapVersion + 1, new[] { new ShardedContinuationToken.ShardToken(0, "[1]") }).ToJson();

            await Assert.ThrowsAsync<BadRequestException>(() => _service.SearchAsync(Search(Types(KnownResourceTypes.Observation), token: token), CancellationToken.None));
        }

        [Fact]
        public async Task GivenACountOnlySearch_WhenSearched_ThenTheShardCountsAreSummed()
        {
            Serve(0, Rows(KnownResourceTypes.Observation, 1, 2));
            Serve(1, Rows(KnownResourceTypes.Observation, 3));
            Serve(2, Rows(KnownResourceTypes.Observation, 4, 5, 6));

            SearchOptions options = Search(Types(KnownResourceTypes.Observation));
            options.CountOnly = true;
            SearchResult result = await _service.SearchAsync(options, CancellationToken.None);

            Assert.Equal(6, result.TotalCount);
        }

        [Fact]
        public async Task GivenAnAccurateTotalOverSeveralPages_WhenSearched_ThenTheTotalCountsEveryShard()
        {
            Serve(0, Rows(KnownResourceTypes.Observation, 1, 4, 7));
            Serve(1, Rows(KnownResourceTypes.Observation, 2, 5));
            Serve(2, Rows(KnownResourceTypes.Observation, 3));

            SearchOptions options = Search(Types(KnownResourceTypes.Observation), pageSize: 2);
            options.IncludeTotal = TotalType.Accurate;
            SearchResult result = await _service.SearchAsync(options, CancellationToken.None);

            Assert.Equal(2, result.Results.Count());
            Assert.Equal(6, result.TotalCount);
        }

        [Fact]
        public async Task GivenASubjectSearch_WhenThePatientHasAPointer_ThenOnlyThePatientShardAndThePointerShardAreSearched()
        {
            string patientId = PatientOnShard(1);
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, "obs", BucketOnShard(2)));

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), Subject(patientId))), CancellationToken.None);

            Assert.Equal(new short[] { 1, 2 }, SearchedShards());
        }

        [Fact]
        public async Task GivenADevicePatientSearch_WhenThePatientHasAPointer_ThenOnlyThePatientShardAndThePointerShardAreSearched()
        {
            // Device is placed by its patient rule, so Device?patient=Patient/X routes like a compartment parameter.
            string patientId = PatientOnShard(1);
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, "Device", "external-patient-device", BucketOnShard(2)));

            await _service.SearchAsync(Search(Expression.And(Types("Device"), Reference(DevicePatientParameter, patientId))), CancellationToken.None);

            Assert.Equal(new short[] { 1, 2 }, SearchedShards());
        }

        [Fact]
        public async Task GivenASubjectSearch_WhenThePatientHasPointersOnAnotherShard_ThenThatShardIsRestrictedToThePointedIdsAndThePatientShardIsNot()
        {
            string patientId = PatientOnShard(1);
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, "obs-b", BucketOnShard(2)));
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, "obs-a", BucketOnShard(2)));

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), Subject(patientId))), CancellationToken.None);

            Assert.Equal(new short[] { 1, 2 }, SearchedShards());
            Assert.All(_shards[1].Searches, o => Assert.Null(RestrictedIds(o)));
            Assert.All(_shards[2].Searches, o => Assert.Equal(new[] { "obs-a", "obs-b" }, RestrictedIds(o)));
            Assert.All(_shards[2].Searches, o => Assert.Contains(Descendants(o.Expression), e => e is SearchParameterExpression { Parameter: var p } && ReferenceEquals(p, SubjectParameter)));
        }

        [Fact]
        public async Task GivenTwoSubjectConditions_WhenBothPatientsPointToTheSameShard_ThenItIsRestrictedToTheIdsBothPointTo()
        {
            string first = PatientOnShard(0);
            string second = PatientOnShard(1);
            _shards[0].Pointers.Add(new CompartmentPointerEntry(first, KnownResourceTypes.Observation, "obs-shared", BucketOnShard(2)));
            _shards[0].Pointers.Add(new CompartmentPointerEntry(first, KnownResourceTypes.Observation, "obs-first", BucketOnShard(2)));
            _shards[1].Pointers.Add(new CompartmentPointerEntry(second, KnownResourceTypes.Observation, "obs-shared", BucketOnShard(2)));
            _shards[1].Pointers.Add(new CompartmentPointerEntry(second, KnownResourceTypes.Observation, "obs-second", BucketOnShard(2)));

            await _service.SearchAsync(
                Search(Expression.And(Types(KnownResourceTypes.Observation), Subject(first), Reference(PerformerParameter, second))),
                CancellationToken.None);

            Assert.Equal(new short[] { 2 }, SearchedShards());
            Assert.All(_shards[2].Searches, o => Assert.Equal(new[] { "obs-shared" }, RestrictedIds(o)));
        }

        [Fact]
        public async Task GivenTwoSubjectConditions_WhenThePatientsPointToDifferentResourcesOnTheSameShard_ThenNoShardIsSearched()
        {
            string first = PatientOnShard(0);
            string second = PatientOnShard(1);
            _shards[0].Pointers.Add(new CompartmentPointerEntry(first, KnownResourceTypes.Observation, "obs-first", BucketOnShard(2)));
            _shards[1].Pointers.Add(new CompartmentPointerEntry(second, KnownResourceTypes.Observation, "obs-second", BucketOnShard(2)));

            SearchResult result = await _service.SearchAsync(
                Search(Expression.And(Types(KnownResourceTypes.Observation), Subject(first), Reference(PerformerParameter, second))),
                CancellationToken.None);

            Assert.Empty(result.Results);
            Assert.Empty(SearchedShards());
        }

        [Fact]
        public async Task GivenASubjectSearch_WhenAShardHasMorePointedIdsThanTheLimit_ThenThatShardIsNotRestricted()
        {
            string patientId = PatientOnShard(1);
            for (int i = 0; i <= ShardedSearchService.MaxPointerIdRestriction; i++)
            {
                _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, $"obs-{i}", BucketOnShard(2)));
            }

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), Subject(patientId))), CancellationToken.None);

            Assert.Equal(new short[] { 1, 2 }, SearchedShards());
            Assert.All(_shards[2].Searches, o => Assert.Null(RestrictedIds(o)));
        }

        [Fact]
        public async Task GivenACompartmentSearchOfSeveralTypes_WhenThePatientHasPointers_ThenThePointerShardIsRestrictedToThePointedResourcesAndTheirTypes()
        {
            string patientId = PatientOnShard(1);
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, "obs-a", BucketOnShard(2)));
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, "Group", "group-a", BucketOnShard(0)));

            await _service.SearchAsync(
                Search(Expression.And(Types(KnownResourceTypes.Observation, "Device"), Expression.CompartmentSearch(KnownResourceTypes.Patient, patientId))),
                CancellationToken.None);

            // The Group pointer is of a type the search excludes, so it doesn't route the search to shard 0.
            Assert.Equal(new short[] { 1, 2 }, SearchedShards());
            Assert.All(_shards[1].Searches, o => Assert.Null(RestrictedIds(o)));
            Assert.All(_shards[1].Searches, o => Assert.Empty(Compartment(o).FilteredResourceTypes));
            Assert.All(_shards[2].Searches, o => Assert.Equal(new[] { "obs-a" }, RestrictedIds(o)));
            Assert.All(_shards[2].Searches, o => Assert.Equal(new[] { KnownResourceTypes.Observation }, Compartment(o).FilteredResourceTypes));
        }

        [Fact]
        public async Task GivenAnAllTypesPatientCompartmentSearch_WhenThePatientHasPointers_ThenEachPointerShardOnlyMatchesItsPointedResourcesAndTypes()
        {
            string patientId = PatientOnShard(1);
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, "obs-a", BucketOnShard(2)));
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, "Group", "group-a", BucketOnShard(2)));
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, "obs-b", BucketOnShard(0)));
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, "obs-c", BucketOnShard(1)));

            await _service.SearchAsync(Search(Expression.CompartmentSearch(KnownResourceTypes.Patient, patientId)), CancellationToken.None);

            Assert.Equal(new short[] { 0, 1, 2 }, SearchedShards());
            Assert.All(_shards[1].Searches, o => Assert.Null(RestrictedIds(o)));
            Assert.All(_shards[1].Searches, o => Assert.Empty(Compartment(o).FilteredResourceTypes));
            Assert.All(_shards[0].Searches, o => Assert.Equal(new[] { "obs-b" }, RestrictedIds(o)));
            Assert.All(_shards[0].Searches, o => Assert.Equal(new[] { KnownResourceTypes.Observation }, Compartment(o).FilteredResourceTypes));
            Assert.All(_shards[2].Searches, o => Assert.Equal(new[] { "group-a", "obs-a" }, RestrictedIds(o)));
            Assert.All(_shards[2].Searches, o => Assert.Equal(new[] { "Group", KnownResourceTypes.Observation }, Compartment(o).FilteredResourceTypes));
        }

        [Fact]
        public async Task GivenAPatientCompartmentSearchFilteredToSeveralTypes_WhenAShardHasPointersOfOnlyOne_ThenThatShardIsNarrowedToIt()
        {
            string patientId = PatientOnShard(1);
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, "Group", "group-a", BucketOnShard(2)));

            await _service.SearchAsync(Search(Expression.CompartmentSearch(KnownResourceTypes.Patient, patientId, KnownResourceTypes.Observation, "Group")), CancellationToken.None);

            Assert.Equal(new short[] { 1, 2 }, SearchedShards());
            Assert.All(_shards[1].Searches, o => Assert.Equal(new[] { KnownResourceTypes.Observation, "Group" }, Compartment(o).FilteredResourceTypes));
            Assert.All(_shards[2].Searches, o => Assert.Equal(new[] { "Group" }, Compartment(o).FilteredResourceTypes));
            Assert.All(_shards[2].Searches, o => Assert.Equal(new[] { "group-a" }, RestrictedIds(o)));
        }

        [Fact]
        public async Task GivenAnAllTypesPatientCompartmentSearch_WhenAShardHasMorePointedIdsThanTheLimit_ThenThatShardIsNarrowedToTheTypesButNotTheIds()
        {
            string patientId = PatientOnShard(1);
            for (int i = 0; i <= ShardedSearchService.MaxPointerIdRestriction; i++)
            {
                _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, $"obs-{i}", BucketOnShard(2)));
            }

            await _service.SearchAsync(Search(Expression.CompartmentSearch(KnownResourceTypes.Patient, patientId)), CancellationToken.None);

            Assert.Equal(new short[] { 1, 2 }, SearchedShards());
            Assert.All(_shards[2].Searches, o => Assert.Null(RestrictedIds(o)));
            Assert.All(_shards[2].Searches, o => Assert.Equal(new[] { KnownResourceTypes.Observation }, Compartment(o).FilteredResourceTypes));
        }

        [Fact]
        public async Task GivenAHistoryCompartmentSearch_WhenThePatientHasPointers_ThenThePointerShardIsNotRestricted()
        {
            string patientId = PatientOnShard(1);
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, "obs-a", BucketOnShard(2)));
            SearchOptions options = Search(Expression.CompartmentSearch(KnownResourceTypes.Patient, patientId));
            options.ResourceVersionTypes = ResourceVersionType.Latest | ResourceVersionType.History;

            await _service.SearchAsync(options, CancellationToken.None);

            Assert.Contains((short)2, SearchedShards());
            Assert.All(_shards[2].Searches, o => Assert.Null(RestrictedIds(o)));
            Assert.All(_shards[2].Searches, o => Assert.Empty(Compartment(o).FilteredResourceTypes));
        }

        [Fact]
        public async Task GivenAPatientCompartmentSearch_WhenThePatientHasNoPointers_ThenOnlyThePatientShardIsSearched()
        {
            string patientId = PatientOnShard(2);

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), Expression.CompartmentSearch(KnownResourceTypes.Patient, patientId))), CancellationToken.None);

            Assert.Equal(new short[] { 2 }, SearchedShards());
        }

        [Fact]
        public async Task GivenAPatientCompartmentSearchForAnUnknownType_WhenSearched_ThenNoShardIsSearchedAndTheResultIsEmpty()
        {
            string patientId = PatientOnShard(2);

            SearchResult result = await _service.SearchAsync(Search(Expression.And(Types("foo"), Expression.CompartmentSearch(KnownResourceTypes.Patient, patientId))), CancellationToken.None);

            Assert.Empty(result.Results);
            Assert.Empty(SearchedShards());
        }

        [Fact]
        public async Task GivenAnOrOfSubjects_WhenSearched_ThenTheUnionOfTheirShardsIsSearched()
        {
            string first = PatientOnShard(0);
            string second = PatientOnShard(2);

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), Expression.Or(Subject(first), Subject(second)))), CancellationToken.None);

            Assert.Equal(new short[] { 0, 2 }, SearchedShards());
        }

        [Fact]
        public async Task GivenRoutableConditionsOnDifferentShards_WhenSearched_ThenNoShardIsSearched()
        {
            string patientId = PatientOnShard(0);
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 1);
            _shards[1].Locators[new ShardResourceKey(KnownResourceTypes.Observation, observationId)] = BucketOnShard(2);

            SearchResult result = await _service.SearchAsync(
                Search(Expression.And(Types(KnownResourceTypes.Observation), Subject(patientId), Id(observationId))),
                CancellationToken.None);

            Assert.Empty(result.Results);
            Assert.Empty(SearchedShards());
        }

        [Fact]
        public async Task GivenAnIdSearchOnOneShard_WhenSearched_ThenTheShardTokenIsWrappedAndTheNextPageReadsTheSameShard()
        {
            string observationId = IdWithLocatorOnShard(KnownResourceTypes.Observation, 0);
            _shards[0].Locators[new ShardResourceKey(KnownResourceTypes.Observation, observationId)] = BucketOnShard(2);
            _shards[2].OnSearch = options => new SearchResult(Array.Empty<SearchResultEntry>(), options.ContinuationToken == null ? "shard-token" : null, null, Array.Empty<Tuple<string, string>>());
            Expression expression = Expression.And(Types(KnownResourceTypes.Observation), Id(observationId));

            SearchResult first = await _service.SearchAsync(Search(expression), CancellationToken.None);
            SearchResult second = await _service.SearchAsync(Search(expression, token: first.ContinuationToken), CancellationToken.None);

            Assert.True(ShardedContinuationToken.TryParse(first.ContinuationToken, out ShardedContinuationToken token));
            Assert.Equal(new ShardedContinuationToken.ShardToken(2, "shard-token"), Assert.Single(token.Shards));
            Assert.Null(second.ContinuationToken);
            Assert.Equal(new[] { null, "shard-token" }, _shards[2].Searches.Select(s => s.ContinuationToken));
            Assert.Equal(new short[] { 2 }, SearchedShards());
        }

        [Fact]
        public async Task GivenAReplicatedType_WhenSearched_ThenOnlyTheFirstShardIsSearched()
        {
            await _service.SearchAsync(Search(Types(KnownResourceTypes.Practitioner)), CancellationToken.None);

            Assert.Equal(new short[] { 0 }, SearchedShards());
        }

        [Fact]
        public async Task GivenASearchParameterSearch_WhenSearched_ThenTheCatalogIsSearched()
        {
            await _service.SearchAsync(Search(Types(KnownResourceTypes.SearchParameter)), CancellationToken.None);

            Assert.Equal(new[] { $"search:{ShardStoreProvider.CatalogShardId}" }, _log);
        }

        [Fact]
        public async Task GivenASearchOfEveryType_WhenSearched_ThenOnlyTheFirstShardReadsTheTypesCopiedToEveryShard()
        {
            await _service.SearchAsync(Search(null), CancellationToken.None);

            Assert.Null(Assert.Single(_shards[0].Searches).Expression);
            foreach (short shardId in new short[] { 1, 2 })
            {
                SearchParameterExpression typeCondition = Assert.IsType<SearchParameterExpression>(Assert.Single(_shards[shardId].Searches).Expression);
                Assert.Same(TypeParameter, typeCondition.Parameter);
                InExpression<string> types = Assert.IsType<InExpression<string>>(typeCondition.Expression);
                Assert.Equal(new[] { "Device", "Group", KnownResourceTypes.Observation, KnownResourceTypes.Patient }, types.Values);
            }
        }

        [Fact]
        public async Task GivenADateSortOverSeveralShards_WhenPaged_ThenResourcesMissingTheValueComeFirstThenTheValuesAscending()
        {
            ServeSorted(0, (1, Day(3)), (4, null), (7, Day(1)));
            ServeSorted(1, (2, Day(2)), (5, Day(5)), (8, null));
            ServeSorted(2, (3, Day(4)), (6, Day(2)));

            List<string> results = await ReadAllPagesAsync(Types(KnownResourceTypes.Observation), pageSize: 2, sort: (DateParameter, SortOrder.Ascending));

            Assert.Equal(new[] { 4, 8, 7, 2, 6, 1, 3, 5 }.Select(i => $"Observation/{i}"), results);
        }

        [Fact]
        public async Task GivenADescendingDateSortOverSeveralShards_WhenPaged_ThenTheValuesComeFirstDescendingThenResourcesMissingTheValue()
        {
            ServeSorted(0, (1, Day(3)), (4, null), (7, Day(1)));
            ServeSorted(1, (2, Day(2)), (5, Day(5)), (8, null));
            ServeSorted(2, (3, Day(4)), (6, Day(2)));

            List<string> results = await ReadAllPagesAsync(Types(KnownResourceTypes.Observation), pageSize: 3, sort: (DateParameter, SortOrder.Descending));

            Assert.Equal(new[] { 5, 3, 1, 2, 6, 7, 4, 8 }.Select(i => $"Observation/{i}"), results);
        }

        [Fact]
        public async Task GivenAStringSortOverSeveralShards_WhenPaged_ThenValuesAreOrderedIgnoringCaseAndAccents()
        {
            ServeSorted(0, (1, "cherry"), (2, "Éclair"));
            ServeSorted(1, (3, "Banana"), (4, "date"));
            ServeSorted(2, (5, "apple"), (6, "ecru"));

            List<string> results = await ReadAllPagesAsync(Types(KnownResourceTypes.Observation), pageSize: 2, sort: (NameParameter, SortOrder.Ascending));

            Assert.Equal(new[] { 5, 3, 1, 4, 2, 6 }.Select(i => $"Observation/{i}"), results);
        }

        [Theory]
        [InlineData(SortOrder.Ascending, 2)]
        [InlineData(SortOrder.Descending, 3)]
        public async Task GivenAStringSortWithPunctuationSpacesCaseAndAccentsOverSeveralShards_WhenPaged_ThenValuesFollowTheSqlCollation(SortOrder direction, int pageSize)
        {
            // Every shard and the ranking query share the SQL collation, which sorts D'Amore after Dach, unlike ICU.
            IComparer<string> collation = Comparer<string>.Create((a, b) => WordSortGroup(a).CompareTo(WordSortGroup(b)));
            foreach (FakeShardStore shard in _shards.Values)
            {
                shard.StringCollation = collation;
            }

            string[] names = WordSortOrder.SelectMany(g => g.Split('|')).ToArray();
            var rows = names.Select((name, i) => (SurrogateId: (long)(i + 1), Value: (object)name)).ToArray();
            for (short shardId = 0; shardId < 3; shardId++)
            {
                ServeSorted(shardId, rows.Where(r => r.SurrogateId % 3 == shardId).ToArray());
            }

            List<string> results = await ReadAllPagesAsync(Types(KnownResourceTypes.Observation), pageSize, sort: (NameParameter, direction));

            int sign = direction == SortOrder.Descending ? -1 : 1;
            IEnumerable<string> expected = rows
                .OrderBy(r => sign * WordSortGroup((string)r.Value))
                .ThenBy(r => r.SurrogateId)
                .Select(r => $"Observation/{r.SurrogateId}");
            Assert.Equal(expected, results);
            string Position(string name) => $"Observation/{Array.IndexOf(names, name) + 1}";
            Assert.Equal(sign, Math.Sign(results.IndexOf(Position("D'Amore")) - results.IndexOf(Position("Dach"))));
            Assert.Equal(sign, Math.Sign(results.IndexOf(Position("O'Kon")) - results.IndexOf(Position("Okon"))));
            Assert.NotEmpty(_shards.Values.SelectMany(s => s.RankedStrings));
        }

        [Fact]
        public async Task GivenASortByTwoSearchParametersOverSeveralShards_WhenSearched_ThenTheSearchIsNotSupported()
        {
            await Assert.ThrowsAsync<SearchOperationNotSupportedException>(
                () => _service.SearchAsync(Search(Types(KnownResourceTypes.Observation), sort: new[] { (DateParameter, SortOrder.Ascending), (NameParameter, SortOrder.Ascending) }), CancellationToken.None));
        }

        [Fact]
        public async Task GivenACustomSortOnOneShard_WhenSearched_ThenTheShardSortsTheResults()
        {
            Serve(0, Rows(KnownResourceTypes.Practitioner, 1));

            SearchResult result = await _service.SearchAsync(Search(Types(KnownResourceTypes.Practitioner), sort: (DateParameter, SortOrder.Ascending)), CancellationToken.None);

            Assert.Single(result.Results);
        }

        [Fact]
        public async Task GivenIncludesOverSeveralShards_WhenAShardIsPartlyConsumed_ThenOnlyTheConsumedMatchesTargetsAreIncludedOnce()
        {
            string first = PatientOnShard(2);
            string second = PatientOnShard(0);
            string later = PatientOnShard(1);
            Serve(0, Rows(KnownResourceTypes.Observation, 1, 3, 5));
            Serve(1, Rows(KnownResourceTypes.Observation, 2, 4));
            AddSubjects(0, (1, first), (3, first), (5, later));
            AddSubjects(1, (2, second), (4, later));
            Expression include = Expression.Include(new[] { KnownResourceTypes.Observation }, SubjectParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: false, iterate: false);

            SearchResult result = await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), include), pageSize: 3), CancellationToken.None);

            Assert.Equal(new[] { "Observation/1", "Observation/2", "Observation/3" }, result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Match).Select(Key));
            Assert.Equal(
                new[] { first, second }.Select(id => $"Patient/{id}").OrderBy(k => k, StringComparer.Ordinal),
                result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Include).Select(Key));

            // The shards search without their own includes, so a partly consumed shard isn't queried again.
            Assert.All(_shards.Values.SelectMany(s => s.Searches), o => Assert.Empty(Descendants(o.Expression).OfType<IncludeExpression>()));
            Assert.Equal(new[] { 3 }, _shards[0].Searches.Select(s => s.MaxItemCount));
            Assert.Equal(new[] { 3 }, _shards[1].Searches.Select(s => s.MaxItemCount));
        }

        [Fact]
        public async Task GivenAnIncludeOfAResourceOnAnotherShard_WhenSearched_ThenItIsReadFromItsHomeShard()
        {
            string local = PatientOnShard(0);
            string remote = PatientOnShard(2);
            Serve(0, Rows(KnownResourceTypes.Observation, 1));
            Serve(1, Rows(KnownResourceTypes.Observation, 2));
            AddSubjects(0, (1, local), (1, remote));
            _shards[0].ReferenceTargets.Add((KnownResourceTypes.Observation, 1, PerformerParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, "performer")));
            Expression include = Expression.Include(new[] { KnownResourceTypes.Observation }, SubjectParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: false, iterate: false);

            SearchResult result = await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), include)), CancellationToken.None);

            Assert.Equal(new[] { "Observation/1", "Observation/2" }, result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Match).Select(Key));
            Assert.Equal(
                new[] { local, remote }.Select(id => $"Patient/{id}").OrderBy(k => k, StringComparer.Ordinal),
                result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Include).Select(Key));
            Assert.Contains("get:2", _log);
        }

        [Fact]
        public async Task GivenAWildcardInclude_WhenTargetsAreOnAnotherShard_ThenEveryReferenceParameterOfTheMatchTypeIsRead()
        {
            string remote = PatientOnShard(2);
            string performer = PatientOnShard(1);
            _definitions.GetSearchParameters(KnownResourceTypes.Observation).Returns(new[] { SubjectParameter, PerformerParameter, CodeParameter });
            Serve(0, Rows(KnownResourceTypes.Observation, 1));
            _shards[0].ReferenceTargets.Add((KnownResourceTypes.Observation, 1, SubjectParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, remote)));
            _shards[0].ReferenceTargets.Add((KnownResourceTypes.Observation, 1, PerformerParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, performer)));
            _shards[2].Resources[new ShardResourceKey(KnownResourceTypes.Patient, remote)] = Wrapper(KnownResourceTypes.Patient, remote, 50);
            _shards[1].Resources[new ShardResourceKey(KnownResourceTypes.Patient, performer)] = Wrapper(KnownResourceTypes.Patient, performer, 51);
            Expression include = Expression.Include(new[] { KnownResourceTypes.Observation }, null, "*", null, new[] { KnownResourceTypes.Patient }, wildCard: true, reversed: false, iterate: false);

            SearchResult result = await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), include)), CancellationToken.None);

            Assert.Equal(new[] { "Observation/1" }, result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Match).Select(Key));
            Assert.Equal(
                new[] { $"Patient/{performer}", $"Patient/{remote}" }.OrderBy(k => k, StringComparer.Ordinal),
                result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Include).Select(Key).OrderBy(k => k, StringComparer.Ordinal));
        }

        [Theory]
        [InlineData("*")]
        [InlineData(KnownResourceTypes.Observation)]
        public async Task GivenAWildcardRevInclude_WhenReferencingResourcesAreOnOtherShards_ThenEveryOtherShardIsAskedForThem(string sourceType)
        {
            string patientId = PatientOnShard(1);
            string observation = IdWithLocatorOnShard(KnownResourceTypes.Observation, 2);
            string group = IdWithLocatorOnShard("Group", 0);
            Serve(1, new[] { Wrapper(KnownResourceTypes.Patient, patientId, 3) });
            _shards[2].ReferencingResources.Add((new ShardResourceKey(KnownResourceTypes.Observation, observation), new ShardResourceKey(KnownResourceTypes.Patient, patientId)));
            _shards[2].Resources[new ShardResourceKey(KnownResourceTypes.Observation, observation)] = Wrapper(KnownResourceTypes.Observation, observation, 9);
            _shards[2].Locators[new ShardResourceKey(KnownResourceTypes.Observation, observation)] = BucketOnShard(2);
            _shards[0].ReferencingResources.Add((new ShardResourceKey("Group", group), new ShardResourceKey(KnownResourceTypes.Patient, patientId)));
            _shards[0].Resources[new ShardResourceKey("Group", group)] = Wrapper("Group", group, 4);
            _shards[0].Locators[new ShardResourceKey("Group", group)] = BucketOnShard(0);
            Expression revInclude = Expression.Include(new[] { KnownResourceTypes.Patient }, null, sourceType, null, null, wildCard: true, reversed: true, iterate: false);

            SearchResult result = await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Patient), Id(patientId), revInclude)), CancellationToken.None);

            Assert.Equal(new[] { $"Patient/{patientId}" }, result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Match).Select(Key));
            Assert.All(new short[] { 0, 2 }, shardId => Assert.Contains(_log, l => l.StartsWith($"getReferencing:{shardId}:", StringComparison.Ordinal)));

            // The match's own shard returns its referencing resources through its own reverse include.
            Assert.DoesNotContain(_log, l => l.StartsWith("getReferencing:1:", StringComparison.Ordinal));
            string[] expected = sourceType == "*" ? new[] { $"Group/{group}", $"Observation/{observation}" } : new[] { $"Observation/{observation}" };
            Assert.Equal(expected, result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Include).Select(Key).OrderBy(k => k, StringComparer.Ordinal));
        }

        [Fact]
        public async Task GivenARevIncludeOfResourcesHomedWithAnotherPatient_WhenSearched_ThenThePointerShardsAreSearchedForThem()
        {
            string patientId = PatientOnShard(1);
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, "performed", BucketOnShard(2)));
            ServeChain((shardId, options) => (SearchedType(options), shardId) switch
            {
                (KnownResourceTypes.Patient, 1) => new[] { Wrapper(KnownResourceTypes.Patient, patientId, 3) },
                (KnownResourceTypes.Observation, 2) => new[] { Wrapper(KnownResourceTypes.Observation, "performed", 9) },
                _ => Array.Empty<ResourceWrapper>(),
            });
            Expression revInclude = Expression.Include(new[] { KnownResourceTypes.Patient }, PerformerParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: true, iterate: false);

            SearchResult result = await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Patient), Id(patientId), revInclude)), CancellationToken.None);

            Assert.Equal(new[] { $"Patient/{patientId}" }, result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Match).Select(Key));
            Assert.Equal(new[] { "Observation/performed" }, result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Include).Select(Key));
            Assert.Equal(new short[] { 2 }, _shards.Where(s => s.Value.Searches.Any(o => SearchedType(o) == KnownResourceTypes.Observation)).Select(s => s.Key));
            SearchOptions search = _shards[2].Searches.Single(o => SearchedType(o) == KnownResourceTypes.Observation);
            Assert.Equal(new[] { patientId }, Assert.Single(Descendants(search.Expression).OfType<InExpression<string>>()).Values);
        }

        [Fact]
        public async Task GivenAPatientScopedToken_WhenAnIncludeTargetsAnotherPatientOnAnotherShard_ThenItIsWithheldAndTheBundleIsMarkedPartial()
        {
            string remote = PatientOnShard(2);
            _accessControl.CompartmentResourceType = KnownResourceTypes.Patient;
            _accessControl.CompartmentId = "p1";
            _accessControl.ApplyFineGrainedAccessControl = true;
            Serve(0, Rows(KnownResourceTypes.Observation, 1), includePatient: true);
            Serve(1, Rows(KnownResourceTypes.Observation, 2));
            _shards[0].ReferenceTargets.Add((KnownResourceTypes.Observation, 1, SubjectParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, "p1")));
            _shards[0].ReferenceTargets.Add((KnownResourceTypes.Observation, 1, SubjectParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, remote)));
            _shards[2].Resources[new ShardResourceKey(KnownResourceTypes.Patient, remote)] = Wrapper(KnownResourceTypes.Patient, remote, 50);
            Expression include = Expression.Include(new[] { KnownResourceTypes.Observation }, SubjectParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: false, iterate: false);

            SearchResult result = await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), include)), CancellationToken.None);

            Assert.Equal(new[] { "Patient/p1" }, result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Include).Select(Key));
            Assert.DoesNotContain(_log, l => l.StartsWith("get:", StringComparison.Ordinal));
            OperationOutcomeIssue issue = Assert.Single(_requestContext.BundleIssues);
            Assert.Equal(Core.Resources.TruncatedIncludeMessage, issue.Diagnostics);
        }

        [Fact]
        public async Task GivenAGranularScope_WhenARevIncludeMatchesResourcesOnAnotherShard_ThenTheyAreWithheldAndTheBundleIsMarkedPartial()
        {
            string patientId = PatientOnShard(1);
            _accessControl.ApplyFineGrainedAccessControlWithSearchParameters = true;
            _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, "performed", BucketOnShard(2)));
            ServeChain((shardId, options) => (SearchedType(options), shardId) switch
            {
                (KnownResourceTypes.Patient, 1) => new[] { Wrapper(KnownResourceTypes.Patient, patientId, 3) },
                (KnownResourceTypes.Observation, 2) => new[] { Wrapper(KnownResourceTypes.Observation, "performed", 9) },
                _ => Array.Empty<ResourceWrapper>(),
            });
            Expression revInclude = Expression.Include(new[] { KnownResourceTypes.Patient }, PerformerParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: true, iterate: false);

            SearchResult result = await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Patient), Id(patientId), revInclude)), CancellationToken.None);

            Assert.Equal(new[] { $"Patient/{patientId}" }, result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Match).Select(Key));
            Assert.DoesNotContain(result.Results, e => e.SearchEntryMode == SearchEntryMode.Include);
            OperationOutcomeIssue issue = Assert.Single(_requestContext.BundleIssues);
            Assert.Equal(Core.Resources.TruncatedIncludeMessage, issue.Diagnostics);
        }

        [Fact]
        public async Task GivenAPatientScopedToken_WhenAChainCrossesShards_ThenEachShardEvaluatesTheChainAndTheBundleIsMarkedPartial()
        {
            _accessControl.CompartmentResourceType = KnownResourceTypes.Patient;
            _accessControl.CompartmentId = "p1";
            ServeChain((shardId, options) => Array.Empty<ResourceWrapper>());
            Expression chain = Expression.Chained(new[] { KnownResourceTypes.Observation }, SubjectParameter, new[] { KnownResourceTypes.Patient }, false, Name("smith"));

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), chain)), CancellationToken.None);

            Assert.Equal(_shards.Keys.OrderBy(k => k), OuterSearchedShards());
            Assert.All(_shards.Values, s => Assert.DoesNotContain(s.Searches, o => o.OnlyIds));
            Assert.All(_shards.Values, s => Assert.Contains(Descendants(Assert.Single(s.Searches).Expression), e => e is ChainedExpression));
            OperationOutcomeIssue issue = Assert.Single(_requestContext.BundleIssues);
            Assert.Equal(Resources.ShardingChainEvaluatedPerShard, issue.Diagnostics);
        }

        [Fact]
        public async Task GivenAForwardChainToAnotherShard_WhenSearched_ThenTheTargetsAreFoundFirstAndTheSearchIsRoutedToThem()
        {
            string patientId = PatientOnShard(1);
            ServeChain((shardId, options) => options.OnlyIds && shardId == 1 ? new[] { Wrapper(KnownResourceTypes.Patient, patientId, 7) } : Array.Empty<ResourceWrapper>());
            Expression chain = Expression.Chained(new[] { KnownResourceTypes.Observation }, SubjectParameter, new[] { KnownResourceTypes.Patient }, false, Name("smith"));

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), chain)), CancellationToken.None);

            foreach (FakeShardStore shard in _shards.Values)
            {
                SearchOptions targets = Assert.Single(shard.Searches, s => s.OnlyIds);
                Assert.Equal(KnownResourceTypes.Patient, SearchedType(targets));
                Assert.Equal(ShardChainResolver.MaxIntermediateResults + 1, targets.MaxItemCount);
                Assert.Contains(Descendants(targets.Expression), e => e is SearchParameterExpression { Parameter.Code: "name" });
            }

            Assert.Equal(new short[] { 1 }, OuterSearchedShards());
            Expression outer = Assert.Single(_shards[1].Searches, s => !s.OnlyIds).Expression;
            InExpression<string> ids = Assert.Single(Descendants(outer).OfType<InExpression<string>>());
            Assert.Equal(FieldName.ReferenceResourceId, ids.FieldName);
            Assert.Equal(new[] { patientId }, ids.Values);
            Assert.DoesNotContain(Descendants(outer), e => e is ChainedExpression);
        }

        [Fact]
        public async Task GivenAHasSearchWhoseSourcesAreOnOtherShards_WhenSearched_ThenTheReferencedPatientsAreReadFromTheSourceShards()
        {
            string first = PatientOnShard(1);
            string second = PatientOnShard(2);
            ServeChain((shardId, options) => (options.OnlyIds, shardId) switch
            {
                (true, 0) => new[] { Wrapper(KnownResourceTypes.Observation, "obs-a", 10) },
                (true, 2) => new[] { Wrapper(KnownResourceTypes.Observation, "obs-b", 20) },
                _ => Array.Empty<ResourceWrapper>(),
            });

            // The patients are performers, not subjects, so neither observation is placed with them.
            _shards[0].ReferenceTargets.Add((KnownResourceTypes.Observation, 10, PerformerParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, first)));
            _shards[2].ReferenceTargets.Add((KnownResourceTypes.Observation, 20, PerformerParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, second)));
            _shards[2].ReferenceTargets.Add((KnownResourceTypes.Observation, 20, PerformerParameter.Url, new ShardResourceKey(KnownResourceTypes.Practitioner, "doctor")));
            _shards[2].ReferenceTargets.Add((KnownResourceTypes.Observation, 20, SubjectParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, "other")));
            Expression has = Expression.Chained(new[] { KnownResourceTypes.Observation }, PerformerParameter, new[] { KnownResourceTypes.Patient }, true, Code("1234"));

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Patient), has)), CancellationToken.None);

            Assert.Contains("getReferenceTargets:0:Observation", _log);
            Assert.Contains("getReferenceTargets:2:Observation", _log);
            Assert.DoesNotContain("getReferenceTargets:1:Observation", _log);
            Assert.Equal(new short[] { 1, 2 }, OuterSearchedShards());
            foreach (short shardId in new short[] { 1, 2 })
            {
                Expression outer = Assert.Single(_shards[shardId].Searches, s => !s.OnlyIds).Expression;
                SearchParameterExpression id = Assert.Single(Descendants(outer).OfType<SearchParameterExpression>(), e => e.Parameter.Code == SearchParameterNames.Id);
                Assert.Equal(new[] { first, second }.OrderBy(i => i, StringComparer.Ordinal), Assert.IsType<InExpression<string>>(id.Expression).Values);
                Assert.DoesNotContain(Descendants(outer), e => e is ChainedExpression);
            }
        }

        [Fact]
        public async Task GivenAHasSearchWhoseReferencesHaveSeveralTargetTypes_WhenSearched_ThenEachTypeIsQualifiedByOneResourceKeyCondition()
        {
            string patientId = PatientOnShard(1);
            ServeChain((shardId, options) => options.OnlyIds && shardId == 0 ? new[] { Wrapper(KnownResourceTypes.Observation, "obs-a", 10) } : Array.Empty<ResourceWrapper>());
            _shards[0].ReferenceTargets.Add((KnownResourceTypes.Observation, 10, SubjectParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, patientId)));
            _shards[0].ReferenceTargets.Add((KnownResourceTypes.Observation, 10, SubjectParameter.Url, new ShardResourceKey("Group", "cohort")));
            Expression has = Expression.Chained(new[] { KnownResourceTypes.Observation }, SubjectParameter, new[] { KnownResourceTypes.Patient, "Group" }, true, Code("1234"));

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Patient, "Group"), has)), CancellationToken.None);

            Assert.NotEmpty(OuterSearchedShards());
            foreach (short shardId in OuterSearchedShards())
            {
                Expression outer = Assert.Single(_shards[shardId].Searches, s => !s.OnlyIds).Expression;
                SearchParameterExpression key = Assert.Single(Descendants(outer).OfType<SearchParameterExpression>(), e => ReferenceEquals(e.Parameter, SqlSearchParameters.ResourceKeyParameter));
                var ids = Assert.IsType<ResourceIdsByType>(Assert.IsType<BinaryExpression>(key.Expression).Value);
                Assert.Equal(new[] { "Group:[cohort]", $"Patient:[{patientId}]" }, ids.IdsByType.Select(t => $"{t.ResourceType}:[{string.Join(",", t.ResourceIds)}]"));
                Assert.DoesNotContain(Descendants(outer), e => e is ChainedExpression || e is MultiaryExpression { MultiaryOperation: MultiaryOperator.Or });
            }
        }

        [Fact]
        public async Task GivenANestedChain_WhenSearched_ThenTheInnermostChainIsResolvedFirst()
        {
            string patientId = PatientOnShard(1);
            ServeChain((shardId, options) => (options.OnlyIds, SearchedType(options), shardId) switch
            {
                (true, "Group", 2) => new[] { Wrapper("Group", "cohort", 5) },
                (true, KnownResourceTypes.Patient, 1) => new[] { Wrapper(KnownResourceTypes.Patient, patientId, 3) },
                _ => Array.Empty<ResourceWrapper>(),
            });
            _shards[2].ReferenceTargets.Add(("Group", 5, MemberParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, patientId)));
            Expression member = Expression.Chained(new[] { "Group" }, MemberParameter, new[] { KnownResourceTypes.Patient }, true, Name("cohort"));
            Expression chain = Expression.Chained(new[] { KnownResourceTypes.Observation }, SubjectParameter, new[] { KnownResourceTypes.Patient }, false, member);

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), chain)), CancellationToken.None);

            Assert.All(_shards.Values, shard => Assert.Single(shard.Searches, s => s.OnlyIds && SearchedType(s) == "Group"));
            Assert.Equal(new short[] { 1 }, _shards.Where(s => s.Value.Searches.Any(o => o.OnlyIds && SearchedType(o) == KnownResourceTypes.Patient)).Select(s => s.Key));
            Assert.Equal(new short[] { 1 }, OuterSearchedShards());
        }

        [Fact]
        public async Task GivenAHasSearchWithAnIdCondition_WhenTheHasConditionAloneMatchesTooMany_ThenItIsEvaluatedForThatResourceOnly()
        {
            string patientId = PatientOnShard(1);
            foreach ((short shardId, FakeShardStore shard) in _shards)
            {
                shard.OnSearch = options =>
                {
                    bool restricted = Descendants(options.Expression).Any(e => e is SearchParameterExpression { Parameter.Code: "subject" });
                    IEnumerable<ResourceWrapper> rows = (options.OnlyIds, SearchedType(options), shardId, restricted) switch
                    {
                        (true, KnownResourceTypes.Patient, 1, _) => new[] { Wrapper(KnownResourceTypes.Patient, patientId, 3) },
                        (true, KnownResourceTypes.Observation, 1, true) => new[] { Wrapper(KnownResourceTypes.Observation, "obs-a", 10) },
                        _ => Array.Empty<ResourceWrapper>(),
                    };

                    // On its own, the _has condition matches more than the chain limit on every shard.
                    string more = options.OnlyIds && SearchedType(options) == KnownResourceTypes.Observation && !restricted ? "more" : null;
                    return new SearchResult(rows.Select(r => new SearchResultEntry(r)).ToList(), more, null, options.UnsupportedSearchParams);
                };
            }

            _shards[1].ReferenceTargets.Add((KnownResourceTypes.Observation, 10, SubjectParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, patientId)));
            Expression has = Expression.Chained(new[] { KnownResourceTypes.Observation }, SubjectParameter, new[] { KnownResourceTypes.Patient }, true, Code("72514-3"));

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Patient), Id(patientId), has)), CancellationToken.None);

            // Only the patient's shard is searched: for the patient, for its observations matching the code, and for the results.
            Assert.Equal(new short[] { 1 }, SearchedShards());
            SearchOptions sources = Assert.Single(_shards[1].Searches, s => s.OnlyIds && SearchedType(s) == KnownResourceTypes.Observation);
            Assert.Contains(Descendants(sources.Expression), e => e is SearchParameterExpression { Parameter.Code: "code" });
            InExpression<string> subjects = Assert.Single(Descendants(sources.Expression).OfType<InExpression<string>>(), e => e.FieldName == FieldName.ReferenceResourceId);
            Assert.Equal(new[] { patientId }, subjects.Values);
            Expression outer = Assert.Single(_shards[1].Searches, s => !s.OnlyIds).Expression;
            Assert.DoesNotContain(Descendants(outer), e => e is ChainedExpression);
        }

        [Fact]
        public async Task GivenAHasSearchWithAnIdConditionMatchingNothing_WhenSearched_ThenTheHasConditionIsNotEvaluated()
        {
            string patientId = PatientOnShard(1);
            ServeChain((shardId, options) => Array.Empty<ResourceWrapper>());
            Expression has = Expression.Chained(new[] { KnownResourceTypes.Observation }, SubjectParameter, new[] { KnownResourceTypes.Patient }, true, Code("72514-3"));

            SearchResult result = await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Patient), Id(patientId), has)), CancellationToken.None);

            Assert.Empty(result.Results);
            Assert.Equal(new short[] { 1 }, SearchedShards());
            Assert.All(_shards[1].Searches, s => Assert.Equal(KnownResourceTypes.Patient, SearchedType(s)));
            Assert.Empty(OuterSearchedShards());
        }

        [Fact]
        public async Task GivenAForwardChainWithAPatientCondition_WhenSearched_ThenOnlyTheTargetsTheMatchesReferenceAreSearched()
        {
            string patientId = PatientOnShard(1);
            string performerId = PatientOnShard(2);
            ServeChain((shardId, options) => (options.OnlyIds, SearchedType(options), shardId) switch
            {
                (true, KnownResourceTypes.Observation, 1) => new[] { Wrapper(KnownResourceTypes.Observation, "obs-a", 10) },
                (true, KnownResourceTypes.Patient, 2) => new[] { Wrapper(KnownResourceTypes.Patient, performerId, 4) },
                _ => Array.Empty<ResourceWrapper>(),
            });
            _shards[1].ReferenceTargets.Add((KnownResourceTypes.Observation, 10, PerformerParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, performerId)));
            _shards[1].ReferenceTargets.Add((KnownResourceTypes.Observation, 10, PerformerParameter.Url, new ShardResourceKey(KnownResourceTypes.Practitioner, "doctor")));

            // The observation is placed with its subject, and its performer's shard has a pointer to it.
            _shards[2].Pointers.Add(new CompartmentPointerEntry(performerId, KnownResourceTypes.Observation, "obs-a", BucketOnShard(1)));
            Expression chain = Expression.Chained(new[] { KnownResourceTypes.Observation }, PerformerParameter, new[] { KnownResourceTypes.Patient }, false, Name("smith"));

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), Subject(patientId), chain)), CancellationToken.None);

            Assert.Contains("getReferenceTargets:1:Observation", _log);
            Assert.Empty(_shards[0].Searches);
            SearchOptions targets = Assert.Single(_shards[2].Searches, s => s.OnlyIds);
            Assert.Equal(KnownResourceTypes.Patient, SearchedType(targets));
            SearchParameterExpression id = Assert.Single(Descendants(targets.Expression).OfType<SearchParameterExpression>(), e => e.Parameter.Code == SearchParameterNames.Id);
            Assert.Equal(new[] { performerId }, Assert.IsType<InExpression<string>>(id.Expression).Values);
            Assert.Equal(new short[] { 1 }, OuterSearchedShards());
        }

        [Fact]
        public async Task GivenAChainMatchingTooManyResources_WhenSearched_ThenTheSearchIsRejected()
        {
            _shards[0].OnSearch = options => new SearchResult(
                new[] { new SearchResultEntry(Wrapper(KnownResourceTypes.Patient, "p", 1)) },
                options.OnlyIds ? "more" : null,
                null,
                options.UnsupportedSearchParams);
            Expression chain = Expression.Chained(new[] { KnownResourceTypes.Observation }, SubjectParameter, new[] { KnownResourceTypes.Patient }, false, Name("smith"));

            await Assert.ThrowsAsync<BadRequestException>(() => _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), chain)), CancellationToken.None));

            Assert.Empty(OuterSearchedShards());
        }

        [Fact]
        public async Task GivenAChainMatchingNothing_WhenSearched_ThenNoShardIsSearchedAndTheTotalIsZero()
        {
            Expression chain = Expression.Chained(new[] { KnownResourceTypes.Observation }, SubjectParameter, new[] { KnownResourceTypes.Patient }, false, Name("nobody"));
            SearchOptions options = Search(Expression.And(Types(KnownResourceTypes.Observation), chain));
            options.IncludeTotal = TotalType.Accurate;

            SearchResult result = await _service.SearchAsync(options, CancellationToken.None);

            Assert.Empty(result.Results);
            Assert.Equal(0, result.TotalCount);
            Assert.Empty(OuterSearchedShards());
        }

        [Fact]
        public async Task GivenAChainToAReplicatedType_WhenSearched_ThenEachShardJoinsTheChainItself()
        {
            Expression chain = Expression.Chained(new[] { KnownResourceTypes.Observation }, PerformerParameter, new[] { KnownResourceTypes.Practitioner }, false, Name("smith"));
            Expression expression = Expression.And(Types(KnownResourceTypes.Observation), chain);

            await _service.SearchAsync(Search(expression), CancellationToken.None);

            Assert.Equal(new short[] { 0, 1, 2 }, SearchedShards());
            Assert.All(_shards.Values, shard => Assert.Contains(Descendants(Assert.Single(shard.Searches, s => !s.OnlyIds).Expression), e => ReferenceEquals(e, chain)));
            Assert.DoesNotContain(_shards.Values.SelectMany(s => s.Searches), s => s.OnlyIds);
        }

        [Fact]
        public async Task GivenATruncatedRevIncludeWithIncludesReachedThroughPointers_WhenEveryIncludesPageIsRead_ThenEachIncludedResourceIsReturnedOnce()
        {
            string patientId = PatientOnShard(1);
            string[] local = Enumerable.Range(0, 4).Select(i => $"local-{i}").ToArray();
            string[] remote = Enumerable.Range(0, 5).Select(i => $"remote-{i}").ToArray();
            ServeRevIncludeOfPatient(patientId, local, remote);

            (List<List<string>> pages, SearchResult first) = await ReadAllIncludesPagesAsync(PatientWithObservations(patientId), includeCount: 3);

            Assert.Equal(new[] { $"Patient/{patientId}" }, first.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Match).Select(Key));
            Assert.All(pages, page => Assert.True(page.Count <= 3));
            List<string> included = pages.SelectMany(p => p).ToList();
            Assert.Equal(included.Count, included.Distinct().Count());
            Assert.Equal(local.Concat(remote).Select(id => $"Observation/{id}").OrderBy(k => k, StringComparer.Ordinal), included.OrderBy(k => k, StringComparer.Ordinal));
        }

        [Fact]
        public async Task GivenCrossShardIncludesOverTheLimit_WhenSearched_ThenThePageGetsAnIncludesTokenAndTheIncludesWarning()
        {
            string patientId = PatientOnShard(1);
            string[] remote = Enumerable.Range(0, 5).Select(i => $"remote-{i}").ToArray();
            ServeRevIncludeOfPatient(patientId, new[] { "local-0" }, remote);

            (List<List<string>> pages, SearchResult first) = await ReadAllIncludesPagesAsync(PatientWithObservations(patientId), includeCount: 3);

            Assert.NotNull(first.IncludesContinuationToken);
            Assert.Equal(new[] { 3, 3 }, pages.Select(p => p.Count));
            Assert.Equal(
                new[] { "Observation/local-0" }.Concat(remote.Select(id => $"Observation/{id}")).OrderBy(k => k, StringComparer.Ordinal),
                pages.SelectMany(p => p).OrderBy(k => k, StringComparer.Ordinal));
            OperationOutcomeIssue issue = Assert.Single(_requestContext.BundleIssues);
            Assert.Equal(Core.Resources.TruncatedIncludeMessageForIncludes, issue.Diagnostics);
        }

        [Fact]
        public async Task GivenForwardIncludesOverTheLimit_WhenEveryIncludesPageIsRead_ThenEveryTargetIsReturnedOnceInKeyOrder()
        {
            string own = PatientOnShard(0);
            string[] remote = Enumerable.Range(0, 3).Select(i => FindId($"remote{i}", id => ShardPlacementHash.GetPatientBucket(id), 2)).ToArray();
            Serve(0, Rows(KnownResourceTypes.Observation, 1));
            AddSubjects(0, remote.Append(own).Select(id => (1L, id)).ToArray());
            Expression include = Expression.Include(new[] { KnownResourceTypes.Observation }, SubjectParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: false, iterate: false);

            (List<List<string>> pages, _) = await ReadAllIncludesPagesAsync(Expression.And(Types(KnownResourceTypes.Observation), include), includeCount: 2);

            Assert.Equal(new[] { 2, 2 }, pages.Select(p => p.Count));
            Assert.Equal(
                remote.Append(own).Select(id => $"Patient/{id}").OrderBy(k => k, StringComparer.Ordinal),
                pages.SelectMany(p => p));
        }

        [Fact]
        public async Task GivenAWildcardRevIncludeOverSeveralShards_WhenEveryIncludesPageIsRead_ThenEveryReferencingResourceIsReturnedOnceInKeyOrder()
        {
            Serve(0, Rows(KnownResourceTypes.Patient, 1));
            Serve(1, Rows(KnownResourceTypes.Patient, 2));
            var expected = new List<string>();
            for (int i = 0; i < 5; i++)
            {
                short shardId = (short)(i % 3);
                var key = new ShardResourceKey(KnownResourceTypes.Observation, FindId($"wild{i}-", id => ShardPlacementHash.GetResourceBucket(KnownResourceTypes.Observation, id), shardId));
                _shards[shardId].ReferencingResources.Add((key, new ShardResourceKey(KnownResourceTypes.Patient, i % 2 == 0 ? "1" : "2")));
                _shards[shardId].Resources[key] = Wrapper(KnownResourceTypes.Observation, key.ResourceId, 10 + i);
                _shards[shardId].Locators[key] = BucketOnShard(shardId);
                expected.Add($"Observation/{key.ResourceId}");
            }

            Expression revInclude = Expression.Include(new[] { KnownResourceTypes.Patient }, null, "*", null, null, wildCard: true, reversed: true, iterate: false);

            (List<List<string>> pages, _) = await ReadAllIncludesPagesAsync(Expression.And(Types(KnownResourceTypes.Patient), revInclude), includeCount: 2);

            Assert.Equal(new[] { 2, 2, 1 }, pages.Select(p => p.Count));
            Assert.Equal(expected.OrderBy(k => k, StringComparer.Ordinal), pages.SelectMany(p => p));
            OperationOutcomeIssue issue = Assert.Single(_requestContext.BundleIssues);
            Assert.Equal(Core.Resources.TruncatedIncludeMessageForIncludes, issue.Diagnostics);
        }

        [Fact]
        public async Task GivenIncludesOfMatchesOnSeveralShards_WhenSearched_ThenThePageHoldsAtMostTheIncludeCountAndTheRestIsOnIncludesPages()
        {
            string[] targets = Enumerable.Range(0, 3).Select(i => PatientOnShard((short)i)).Append(FindId("other", id => ShardPlacementHash.GetPatientBucket(id), 1)).ToArray();
            Serve(0, Rows(KnownResourceTypes.Observation, 1));
            Serve(1, Rows(KnownResourceTypes.Observation, 2));
            Serve(2, Rows(KnownResourceTypes.Observation, 3));
            AddSubjects(0, (1, targets[0]), (1, targets[1]));
            AddSubjects(1, (2, targets[2]));
            AddSubjects(2, (3, targets[3]), (3, targets[0]));
            Expression include = Expression.Include(new[] { KnownResourceTypes.Observation }, SubjectParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: false, iterate: false);

            (List<List<string>> pages, SearchResult first) = await ReadAllIncludesPagesAsync(Expression.And(Types(KnownResourceTypes.Observation), include), includeCount: 3);

            Assert.Equal(new[] { 3, 1 }, pages.Select(p => p.Count));
            Assert.Equal(targets.Select(id => $"Patient/{id}").OrderBy(k => k, StringComparer.Ordinal), pages.SelectMany(p => p));
            OperationOutcomeIssue issue = Assert.Single(_requestContext.BundleIssues);
            Assert.Equal(Core.Resources.TruncatedIncludeMessageForIncludes, issue.Diagnostics);
        }

        [Fact]
        public async Task GivenAnIncludeOfATypeCopiedToEveryShard_WhenMatchesOnSeveralShardsReferenceIt_ThenItIsReturnedOnceAcrossThePages()
        {
            string[] practitioners = { "practitioner-a", "practitioner-b" };
            Serve(0, Rows(KnownResourceTypes.Observation, 1));
            Serve(1, Rows(KnownResourceTypes.Observation, 2));
            foreach (short shardId in new short[] { 0, 1 })
            {
                foreach (string id in practitioners)
                {
                    _shards[shardId].ReferenceTargets.Add((KnownResourceTypes.Observation, shardId + 1, PerformerParameter.Url, new ShardResourceKey(KnownResourceTypes.Practitioner, id)));
                }
            }

            foreach (FakeShardStore shard in _shards.Values)
            {
                foreach (string id in practitioners)
                {
                    shard.Resources[new ShardResourceKey(KnownResourceTypes.Practitioner, id)] = Wrapper(KnownResourceTypes.Practitioner, id, 60);
                }
            }

            Expression include = Expression.Include(new[] { KnownResourceTypes.Observation }, PerformerParameter, KnownResourceTypes.Observation, KnownResourceTypes.Practitioner, null, wildCard: false, reversed: false, iterate: false);

            (List<List<string>> pages, _) = await ReadAllIncludesPagesAsync(Expression.And(Types(KnownResourceTypes.Observation), include), includeCount: 1);

            Assert.Equal(new[] { 1, 1 }, pages.Select(p => p.Count));
            Assert.Equal(practitioners.Select(id => $"Practitioner/{id}"), pages.SelectMany(p => p));
        }

        [Fact]
        public async Task GivenTheIncludesLeftAfterTheLimitAreMissing_WhenSearched_ThenThePageHasNoIncludesTokenOrWarning()
        {
            string[] targets = Enumerable.Range(0, 3).Select(i => FindId($"target{i}", id => ShardPlacementHash.GetPatientBucket(id), 2)).OrderBy(id => id, StringComparer.Ordinal).ToArray();
            Serve(0, Rows(KnownResourceTypes.Observation, 1));
            Serve(1, Rows(KnownResourceTypes.Observation, 2));
            AddSubjects(0, targets.Select(id => (1L, id)).ToArray());
            _shards[2].Resources.Remove(new ShardResourceKey(KnownResourceTypes.Patient, targets[2]));
            Expression include = Expression.Include(new[] { KnownResourceTypes.Observation }, SubjectParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: false, iterate: false);

            SearchResult result = await _service.SearchAsync(IncludesSearch(Expression.And(Types(KnownResourceTypes.Observation), include), 2), CancellationToken.None);

            Assert.Equal(targets.Take(2).Select(id => $"Patient/{id}"), result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Include).Select(Key));
            Assert.Null(result.IncludesContinuationToken);
            Assert.Empty(_requestContext.BundleIssues);
        }

        [Fact]
        public async Task GivenASortedSearchWithIncludesOverTheLimit_WhenAnIncludesPageIsRead_ThenItReportsTheSearchSortSoItsNextLinkKeepsIt()
        {
            string[] targets = Enumerable.Range(0, 3).Select(i => PatientOnShard((short)i)).ToArray();
            Serve(0, Rows(KnownResourceTypes.Observation, 1));
            Serve(1, Rows(KnownResourceTypes.Observation, 2));
            AddSubjects(0, (1, targets[0]), (1, targets[1]));
            AddSubjects(1, (2, targets[2]));
            Expression search = Expression.And(
                Types(KnownResourceTypes.Observation),
                Expression.Include(new[] { KnownResourceTypes.Observation }, SubjectParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: false, iterate: false));
            (SearchParameterInfo, SortOrder)[] sort = { (LastUpdatedParameter, SortOrder.Descending) };
            SearchOptions firstPage = IncludesSearch(search, 1);
            firstPage.Sort = sort;
            SearchResult first = await _service.SearchAsync(firstPage, CancellationToken.None);
            Assert.NotNull(first.IncludesContinuationToken);

            SearchOptions includes = IncludesSearch(search, 1);
            includes.Sort = sort;
            includes.IncludesContinuationToken = first.IncludesContinuationToken;
            SearchResult result = await _service.SearchAsync(includes, CancellationToken.None);

            Assert.NotNull(result.IncludesContinuationToken);
            Assert.Equal(sort, result.SortOrder);
        }

        [Fact]
        public async Task GivenIncludesOverSeveralPagesOfMatches_WhenTheIncludesAreCounted_ThenTheCountCoversTheWholeSearchFromAnyIncludesToken()
        {
            string[] targets = Enumerable.Range(0, 3).Select(i => PatientOnShard((short)i)).ToArray();
            Serve(0, Rows(KnownResourceTypes.Observation, 1, 3));
            Serve(1, Rows(KnownResourceTypes.Observation, 2));
            AddSubjects(0, (1, targets[0]), (1, targets[1]), (3, targets[2]));
            AddSubjects(1, (2, targets[1]));
            Expression search = Expression.And(
                Types(KnownResourceTypes.Observation),
                Expression.Include(new[] { KnownResourceTypes.Observation }, SubjectParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: false, iterate: false));
            SearchOptions firstPage = IncludesSearch(search, 1);
            firstPage.MaxItemCount = 2;
            SearchResult first = await _service.SearchAsync(firstPage, CancellationToken.None);
            Assert.NotNull(first.IncludesContinuationToken);

            SearchOptions count = IncludesSearch(search, 1);
            count.IncludesContinuationToken = first.IncludesContinuationToken;
            count.CountOnly = true;
            SearchResult result = await _service.SearchAsync(count, CancellationToken.None);

            Assert.Equal(3, result.TotalCount);
            Assert.Empty(result.Results);
        }

        [Fact]
        public void GivenAnIncludesToken_WhenRoundTripped_ThenItIsUnchangedAndATokenOfOnlyShardTokensIsAccepted()
        {
            var token = new ShardedIncludesContinuationToken(
                4,
                new[] { new ShardedContinuationToken.ShardToken(1, "own") },
                new[] { new ShardedIncludesContinuationToken.MatchPage(1, null, 2), new ShardedIncludesContinuationToken.MatchPage(2, "page", 1) },
                new ShardedIncludesContinuationToken.CompletionCursor(1, 2, "next"));

            Assert.True(ShardedIncludesContinuationToken.TryParse(token.ToJson(), out ShardedIncludesContinuationToken parsed));
            Assert.Equal(4, parsed.MapVersion);
            Assert.Equal(token.Shards, parsed.Shards);
            Assert.Equal(token.Matches, parsed.Matches);
            Assert.Equal(token.Completion, parsed.Completion);
            Assert.False(parsed.Full);

            var full = new ShardedIncludesContinuationToken(4, null, token.Matches, token.Completion, full: true);
            Assert.True(ShardedIncludesContinuationToken.TryParse(full.ToJson(), out parsed));
            Assert.True(parsed.Full);
            Assert.Equal(token.Completion, parsed.Completion);

            string shardsOnly = new ShardedContinuationToken(4, new[] { new ShardedContinuationToken.ShardToken(0, "own") }).ToJson();
            Assert.True(ShardedIncludesContinuationToken.TryParse(shardsOnly, out parsed));
            Assert.Null(parsed.Completion);
            Assert.Equal(new[] { new ShardedContinuationToken.ShardToken(0, "own") }, parsed.Shards);
        }

        [Fact]
        public async Task GivenARevIncludeReachingSeveralShards_WhenEveryIncludesPageIsRead_ThenEachPageReadsThemOnceInParallelAndEachResumesFromItsOwnPosition()
        {
            string patientId = PatientOnShard(1);
            string[] onShard0 = Enumerable.Range(0, 3).Select(i => $"zero-{i}").ToArray();
            string[] onShard2 = Enumerable.Range(0, 4).Select(i => $"two-{i}").ToArray();
            ServeRevIncludeOfPatient(patientId, Array.Empty<string>(), onShard2);
            ServeObservationsOfPatient(0, patientId, onShard0, 40);

            SearchResult first = await _service.SearchAsync(IncludesSearch(PatientWithObservations(patientId), 2), CancellationToken.None);

            // Both shards are read in the same round, each for the capacity and one more; shard 0's extra resource shows one is left.
            Assert.All(new short[] { 0, 2 }, s => Assert.Equal(3, Assert.Single(ObservationSearches(s)).MaxItemCount));
            Assert.Equal(new[] { "Observation/zero-0", "Observation/zero-1" }, first.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Include).Select(Key));
            Assert.True(ShardedIncludesContinuationToken.TryParse(first.IncludesContinuationToken, out ShardedIncludesContinuationToken token));
            Assert.Equal(new short[] { 0, 2 }, token.Completion.Shards.Select(s => s.ShardId));
            Assert.Equal(41, SqlContinuationToken.FromString(token.Completion.Shards[0].Token).ResourceSurrogateId);
            Assert.Null(token.Completion.Shards[1].Token);

            (List<List<string>> pages, _) = await ReadAllIncludesPagesAsync(PatientWithObservations(patientId), includeCount: 2);

            Assert.Equal(new[] { 2, 2, 2, 1 }, pages.Select(p => p.Count));
            Assert.Equal(onShard0.Concat(onShard2).Select(id => $"Observation/{id}"), pages.SelectMany(p => p));

            // Every page read each shard it had left once, and no page probed for more: the extra resource read showed it.
            Assert.Equal(1 + 2, ObservationSearches(0).Count());
            Assert.Equal(1 + 4, ObservationSearches(2).Count());
            Assert.NotEmpty(_requestContext.BundleIssues);
            Assert.All(_requestContext.BundleIssues, issue => Assert.Equal(Core.Resources.TruncatedIncludeMessageForIncludes, issue.Diagnostics));
        }

        [Fact]
        public async Task GivenARevIncludeOfMatchesOnSeveralShards_WhenAShardHoldsAResourceReferencingItsOwnMatch_ThenOnlyTheResourcesReferencingOtherShardsMatchesAreAdded()
        {
            string onShard0 = PatientOnShard(0);
            string onShard2 = PatientOnShard(2);
            _shards[0].OnSearch = options => SearchedType(options) switch
            {
                KnownResourceTypes.Patient => new SearchResult(new List<SearchResultEntry> { new(Wrapper(KnownResourceTypes.Patient, onShard0, 1)) }, null, null, options.UnsupportedSearchParams),
                KnownResourceTypes.Observation => new SearchResult(new List<SearchResultEntry> { new(Wrapper(KnownResourceTypes.Observation, "both", 30)), new(Wrapper(KnownResourceTypes.Observation, "other", 31)) }, null, null, options.UnsupportedSearchParams),
                _ => new SearchResult(new List<SearchResultEntry>(), null, null, options.UnsupportedSearchParams),
            };
            _shards[2].OnSearch = options => new SearchResult(
                SearchedType(options) == KnownResourceTypes.Patient ? new List<SearchResultEntry> { new(Wrapper(KnownResourceTypes.Patient, onShard2, 2)) } : new List<SearchResultEntry>(),
                null,
                null,
                options.UnsupportedSearchParams);
            _shards[0].ReferenceTargets.Add((KnownResourceTypes.Observation, 30, SubjectParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, onShard0)));
            _shards[0].ReferenceTargets.Add((KnownResourceTypes.Observation, 30, SubjectParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, onShard2)));
            _shards[0].ReferenceTargets.Add((KnownResourceTypes.Observation, 31, SubjectParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, onShard2)));
            Expression search = Expression.And(
                Types(KnownResourceTypes.Patient),
                Expression.Include(new[] { KnownResourceTypes.Patient }, SubjectParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: true, iterate: false));

            // An iterative include keeps the shards' own includes, so the coordinator adds only the resources on other shards.
            SearchOptions options = IncludesSearch(search, 10);
            options.ContainsIterativeInclude = true;

            SearchResult result = await _service.SearchAsync(options, CancellationToken.None);

            // Shard 0's own include returns the Observation that also references its own match, so only the other one is added.
            Assert.Equal(new[] { "Observation/other" }, result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Include).Select(Key));
            Assert.Contains($"getReferences:0:{KnownResourceTypes.Observation}", _log);
            Assert.Null(result.IncludesContinuationToken);
        }

        [Fact]
        public void GivenAnIncludesTokenWithAPositionPerShard_WhenRoundTripped_ThenThePositionsAreKeptAndEmptyOrRepeatedShardsAreRejected()
        {
            var matches = new[] { new ShardedIncludesContinuationToken.MatchPage(1, null, 1) };
            var positions = new[] { new ShardedContinuationToken.ShardToken(0, "zero"), new ShardedContinuationToken.ShardToken(2, null) };
            var token = new ShardedIncludesContinuationToken(4, null, matches, new ShardedIncludesContinuationToken.CompletionCursor(1, 0, "zero", positions));

            Assert.True(ShardedIncludesContinuationToken.TryParse(token.ToJson(), out ShardedIncludesContinuationToken parsed));
            Assert.Equal(token.Completion, parsed.Completion);
            Assert.Equal(positions, parsed.Completion.Shards);

            var empty = new ShardedIncludesContinuationToken(4, null, matches, new ShardedIncludesContinuationToken.CompletionCursor(1, 0, null, Array.Empty<ShardedContinuationToken.ShardToken>()));
            Assert.False(ShardedIncludesContinuationToken.TryParse(empty.ToJson(), out _));
            var repeated = new ShardedIncludesContinuationToken(4, null, matches, new ShardedIncludesContinuationToken.CompletionCursor(1, 0, "zero", new[] { positions[0], new ShardedContinuationToken.ShardToken(0, "again") }));
            Assert.False(ShardedIncludesContinuationToken.TryParse(repeated.ToJson(), out _));
        }

        [Fact]
        public async Task GivenAnIncludesTokenFromAnotherShardMapVersion_WhenSearched_ThenTheTokenIsRejected()
        {
            string patientId = PatientOnShard(1);
            SearchOptions options = IncludesSearch(PatientWithObservations(patientId), 3);
            options.IncludesContinuationToken = new ShardedIncludesContinuationToken(
                _map.MapVersion + 1,
                null,
                new[] { new ShardedIncludesContinuationToken.MatchPage(1, null, 1) },
                ShardedIncludesContinuationToken.CompletionCursor.Start).ToJson();

            await Assert.ThrowsAsync<BadRequestException>(() => _service.SearchAsync(options, CancellationToken.None));
        }

        [Fact]
        public async Task GivenAPatientScopedToken_WhenAnIncludesTokenContinuesOnOtherShards_ThenNothingIsAddedAndTheBundleIsMarkedPartial()
        {
            string patientId = PatientOnShard(1);
            ServeRevIncludeOfPatient(patientId, Array.Empty<string>(), new[] { "remote-0" });
            _accessControl.ApplyFineGrainedAccessControlWithSearchParameters = true;
            SearchOptions options = IncludesSearch(PatientWithObservations(patientId), 3);
            options.IncludesContinuationToken = new ShardedIncludesContinuationToken(
                _map.MapVersion,
                null,
                new[] { new ShardedIncludesContinuationToken.MatchPage(1, null, 1) },
                ShardedIncludesContinuationToken.CompletionCursor.Start).ToJson();

            SearchResult result = await _service.SearchAsync(options, CancellationToken.None);

            Assert.Empty(result.Results);
            Assert.Null(result.IncludesContinuationToken);
            Assert.Empty(_shards[2].Searches);
            OperationOutcomeIssue issue = Assert.Single(_requestContext.BundleIssues);
            Assert.Equal(Core.Resources.TruncatedIncludeMessage, issue.Diagnostics);
        }

        private static short TypeId(string type) => (short)(Array.IndexOf(TypeNames, type) + 1);

        private static Expression PatientWithObservations(string patientId)
            => Expression.And(
                Types(KnownResourceTypes.Patient),
                Id(patientId),
                Expression.Include(new[] { KnownResourceTypes.Patient }, SubjectParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: true, iterate: false));

        private static SearchOptions IncludesSearch(Expression expression, int includeCount)
        {
            SearchOptions options = Search(expression);
            options.IncludeCount = includeCount;
            options.IncludesOperationSupported = true;
            return options;
        }

        /// <summary>
        /// Reads a search's first page, then every <c>$includes</c> page, returning the included resources of each page.
        /// </summary>
        private async Task<(List<List<string>> Pages, SearchResult First)> ReadAllIncludesPagesAsync(Expression expression, int includeCount)
        {
            SearchResult first = await _service.SearchAsync(IncludesSearch(expression, includeCount), CancellationToken.None);
            var pages = new List<List<string>> { first.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Include).Select(Key).ToList() };
            string token = first.IncludesContinuationToken;
            for (int page = 0; token != null; page++)
            {
                Assert.True(page < 20, "The includes didn't finish.");
                SearchOptions options = IncludesSearch(expression, includeCount);
                options.IncludesContinuationToken = token;
                SearchResult result = await _service.SearchAsync(options, CancellationToken.None);
                pages.Add(result.Results.Select(Key).ToList());
                token = result.IncludesContinuationToken;
            }

            return (pages, first);
        }

        /// <summary>
        /// Makes shard 1 hold a patient and the Observations of <paramref name="local"/>, which its own reverse include returns a
        /// page at a time, and shard 2 hold the Observations of <paramref name="remote"/>, reached through the patient's pointers.
        /// </summary>
        private void ServeRevIncludeOfPatient(string patientId, string[] local, string[] remote)
        {
            ServeObservationsOfPatient(2, patientId, remote, 20);

            _shards[1].OnSearch = options =>
            {
                if (options.IsIncludesOperation)
                {
                    int offset = int.Parse(options.IncludesContinuationToken, System.Globalization.CultureInfo.InvariantCulture);
                    return Included(local, offset, options);
                }

                if (SearchedType(options) != KnownResourceTypes.Patient)
                {
                    return new SearchResult(new List<SearchResultEntry>(), null, null, options.UnsupportedSearchParams);
                }

                var entries = new List<SearchResultEntry> { new(Wrapper(KnownResourceTypes.Patient, patientId, 3)) };
                if (options.Expression is MultiaryExpression m && m.Expressions.OfType<IncludeExpression>().Any())
                {
                    SearchResult included = Included(local, 0, options);
                    entries.AddRange(included.Results);
                    return new SearchResult(entries, null, null, options.UnsupportedSearchParams, null, included.IncludesContinuationToken);
                }

                return new SearchResult(entries, null, null, options.UnsupportedSearchParams);
            };

            static SearchResult Included(string[] ids, int offset, SearchOptions options)
            {
                var page = ids.Skip(offset).Take(options.IncludeCount).Select((id, i) => new SearchResultEntry(Wrapper(KnownResourceTypes.Observation, id, 10 + offset + i), SearchEntryMode.Include)).ToList();
                string next = offset + page.Count < ids.Length ? (offset + page.Count).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
                return new SearchResult(page, null, null, options.UnsupportedSearchParams, null, next);
            }
        }

        /// <summary>
        /// Makes <paramref name="shardId"/> hold Observations of a patient on shard 1, reached through the patient's pointers, which
        /// its reverse include searches return like the database: in surrogate id order after the continuation token, a page at a time.
        /// </summary>
        private void ServeObservationsOfPatient(short shardId, string patientId, string[] ids, long firstSurrogateId)
        {
            foreach (string id in ids)
            {
                _shards[1].Pointers.Add(new CompartmentPointerEntry(patientId, KnownResourceTypes.Observation, id, BucketOnShard(shardId)));
            }

            _shards[shardId].OnSearch = options =>
            {
                if (SearchedType(options) != KnownResourceTypes.Observation)
                {
                    return new SearchResult(new List<SearchResultEntry>(), null, null, options.UnsupportedSearchParams);
                }

                SqlContinuationToken token = SqlContinuationToken.FromString(options.ContinuationToken);
                long after = token?.ResourceSurrogateId ?? long.MinValue;
                List<ResourceWrapper> rows = ids.Select((id, i) => Wrapper(KnownResourceTypes.Observation, id, firstSurrogateId + i)).Where(r => r.ResourceSurrogateId > after).ToList();
                List<ResourceWrapper> page = rows.Take(options.MaxItemCount).ToList();
                string next = rows.Count > page.Count ? new SqlContinuationToken(new object[] { TypeId(KnownResourceTypes.Observation), page[^1].ResourceSurrogateId }).ToJson() : null;
                return new SearchResult(page.Select(r => new SearchResultEntry(r)).ToList(), next, null, options.UnsupportedSearchParams);
            };
        }

        private static string Key(SearchResultEntry entry) => $"{entry.Resource.ResourceTypeName}/{entry.Resource.ResourceId}";

        private static Expression Types(params string[] types)
            => Expression.SearchParameter(
                TypeParameter,
                types.Length == 1 ? Expression.StringEquals(FieldName.TokenCode, null, types[0], false) : Expression.In(FieldName.TokenCode, null, types));

        private static Expression Id(string id) => Expression.SearchParameter(IdParameter, Expression.StringEquals(FieldName.TokenCode, null, id, false));

        private static string[] RestrictedIds(SearchOptions options)
            => Descendants(options.Expression)
                .OfType<SearchParameterExpression>()
                .Where(e => ReferenceEquals(e.Parameter, IdParameter))
                .Select(e => (e.Expression as InExpression<string>)?.Values.ToArray())
                .FirstOrDefault(v => v != null);

        private static CompartmentSearchExpression Compartment(SearchOptions options)
            => Assert.Single(Descendants(options.Expression).OfType<CompartmentSearchExpression>());

        private static Expression Name(string value) => Expression.SearchParameter(NameParameter, Expression.StringEquals(FieldName.String, null, value, false));

        private static Expression Code(string value) => Expression.SearchParameter(CodeParameter, Expression.StringEquals(FieldName.TokenCode, null, value, false));

        private static IEnumerable<Expression> Descendants(Expression expression)
        {
            yield return expression;
            IEnumerable<Expression> children = expression switch
            {
                MultiaryExpression multiary => multiary.Expressions,
                SearchParameterExpression parameter => new[] { parameter.Expression },
                ChainedExpression chain => new[] { chain.Expression },
                _ => Array.Empty<Expression>(),
            };

            foreach (Expression descendant in children.SelectMany(Descendants))
            {
                yield return descendant;
            }
        }

        private static string SearchedType(SearchOptions options)
            => Descendants(options.Expression)
                .OfType<SearchParameterExpression>()
                .Where(e => ReferenceEquals(e.Parameter, TypeParameter))
                .Select(e => (e.Expression as StringExpression)?.Value)
                .FirstOrDefault();

        private static Expression Subject(string patientId) => Reference(SubjectParameter, patientId);

        private static Expression Reference(SearchParameterInfo parameter, string patientId)
            => Expression.SearchParameter(
                parameter,
                Expression.And(
                    Expression.StringEquals(FieldName.ReferenceResourceType, null, KnownResourceTypes.Patient, false),
                    Expression.StringEquals(FieldName.ReferenceResourceId, null, patientId, false)));

        private static SearchOptions Search(Expression expression, int pageSize = 10, string token = null, params (SearchParameterInfo, SortOrder)[] sort)
            => new()
            {
                Expression = expression,
                MaxItemCount = pageSize,
                IncludeCount = 100,
                ContinuationToken = token,
                Sort = sort,
                UnsupportedSearchParams = Array.Empty<Tuple<string, string>>(),
            };

        private static IEnumerable<ResourceWrapper> Rows(string type, params long[] surrogateIds)
            => surrogateIds.Select(sid => Wrapper(type, sid.ToString(System.Globalization.CultureInfo.InvariantCulture), sid));

        private static ResourceWrapper Wrapper(string type, string id, long surrogateId)
            => new ResourceWrapper(
                id,
                "1",
                type,
                new RawResource("{}", FhirResourceFormat.Json, isMetaSet: false),
                new ResourceRequest("PUT"),
                DateTimeOffset.UtcNow,
                deleted: false,
                Array.Empty<SearchIndexEntry>(),
                compartmentIndices: null,
                lastModifiedClaims: null) { ResourceSurrogateId = surrogateId };

        private static string PatientOnShard(short shardId)
            => FindId("patient", id => ShardPlacementHash.GetPatientBucket(id), shardId);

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

        private short BucketOnShard(short shardId)
        {
            for (short bucket = 0; ; bucket++)
            {
                if (_map.GetShardId(bucket) == shardId)
                {
                    return bucket;
                }
            }
        }

        private short[] SearchedShards()
            => _shards.Where(s => s.Value.Searches.Count > 0).Select(s => s.Key).OrderBy(s => s).ToArray();

        private IEnumerable<SearchOptions> ObservationSearches(short shardId)
            => _shards[shardId].Searches.Where(o => SearchedType(o) == KnownResourceTypes.Observation);

        private short[] OuterSearchedShards()
            => _shards.Where(s => s.Value.Searches.Any(o => !o.OnlyIds)).Select(s => s.Key).OrderBy(s => s).ToArray();

        private void ServeChain(Func<short, SearchOptions, IEnumerable<ResourceWrapper>> rows)
        {
            foreach ((short shardId, FakeShardStore shard) in _shards)
            {
                shard.OnSearch = options => new SearchResult(rows(shardId, options).Select(r => new SearchResultEntry(r)).ToList(), null, null, options.UnsupportedSearchParams);
            }
        }

        private async Task<List<string>> ReadAllPagesAsync(Expression expression, int pageSize, params (SearchParameterInfo, SortOrder)[] sort)
        {
            var results = new List<string>();
            string token = null;
            for (int page = 0; page < 20; page++)
            {
                SearchResult result = await _service.SearchAsync(Search(expression, pageSize, token, sort), CancellationToken.None);
                Assert.True(result.Results.Count() <= pageSize);
                results.AddRange(result.Results.Select(Key));
                token = result.ContinuationToken;
                if (token == null)
                {
                    return results;
                }
            }

            throw new InvalidOperationException("The search didn't finish.");
        }

        /// <summary>
        /// Makes a shard answer searches like the database: rows in sort order after the continuation token, a page at a time.
        /// </summary>
        /// <summary>
        /// Makes Observations on a shard reference patients through <c>subject</c>, with each patient on its home shard.
        /// </summary>
        private void AddSubjects(short shardId, params (long SurrogateId, string PatientId)[] subjects)
        {
            foreach ((long surrogateId, string patientId) in subjects)
            {
                _shards[shardId].ReferenceTargets.Add((KnownResourceTypes.Observation, surrogateId, SubjectParameter.Url, new ShardResourceKey(KnownResourceTypes.Patient, patientId)));
                short home = (short)ShardMapSnapshot.GetDefaultShardOrdinal(ShardPlacementHash.GetPatientBucket(patientId), 3);
                _shards[home].Resources[new ShardResourceKey(KnownResourceTypes.Patient, patientId)] = Wrapper(KnownResourceTypes.Patient, patientId, 50);
            }
        }

        private void Serve(short shardId, IEnumerable<ResourceWrapper> rows, bool includePatient = false)
        {
            List<ResourceWrapper> all = rows.ToList();
            _shards[shardId].OnSearch = options =>
            {
                bool bySurrogateId = options.Sort?.Count == 1 && options.Sort[0].searchParameterInfo.Name == SearchParameterNames.LastUpdated;
                bool descending = options.Sort?.Count > 0 && options.Sort[0].sortOrder == SortOrder.Descending;
                Func<ResourceWrapper, (short, long)> key = r => (bySurrogateId ? (short)0 : TypeId(r.ResourceTypeName), r.ResourceSurrogateId);

                IEnumerable<ResourceWrapper> candidates = descending ? all.OrderByDescending(key) : all.OrderBy(key);
                if (options.CountOnly)
                {
                    return new SearchResult(all.Count, options.UnsupportedSearchParams);
                }

                SqlContinuationToken token = SqlContinuationToken.FromString(options.ContinuationToken);
                if (token != null)
                {
                    (short, long) after = (bySurrogateId ? (short)0 : token.ResourceTypeId ?? 0, token.ResourceSurrogateId);
                    candidates = candidates.Where(r => descending ? key(r).CompareTo(after) < 0 : key(r).CompareTo(after) > 0);
                }

                List<ResourceWrapper> page = candidates.Take(options.MaxItemCount + 1).ToList();
                string next = null;
                if (page.Count > options.MaxItemCount)
                {
                    page.RemoveAt(page.Count - 1);
                    ResourceWrapper last = page[^1];
                    next = new SqlContinuationToken(bySurrogateId ? new object[] { last.ResourceSurrogateId } : new object[] { TypeId(last.ResourceTypeName), last.ResourceSurrogateId }).ToJson();
                }

                var entries = page.Select(r => new SearchResultEntry(r)).ToList();
                if (includePatient)
                {
                    entries.AddRange(page
                        .Select(r => $"p{r.ResourceSurrogateId % 2}")
                        .Distinct()
                        .Select(id => new SearchResultEntry(Wrapper(KnownResourceTypes.Patient, id, 100), SearchEntryMode.Include)));
                }

                return new SearchResult(entries, next, null, options.UnsupportedSearchParams);
            };
        }

        private static DateTime Day(int day) => new(2024, 1, day, 0, 0, 0, DateTimeKind.Unspecified);

        private static int WordSortGroup(string name)
        {
            int group = Array.FindIndex(WordSortOrder, g => g.Split('|').Contains(name, StringComparer.Ordinal));
            Assert.True(group >= 0, name);
            return group;
        }

        /// <summary>
        /// Makes a shard answer a search sorted by a search parameter like the database: Observations in two phases (the ones
        /// missing the value first when ascending, last when descending), a page at a time, reporting each match's sort value.
        /// The continuation token must have the database's shape: the last sort value (null in the missing phase) and surrogate id.
        /// </summary>
        private void ServeSorted(short shardId, params (long SurrogateId, object Value)[] rows)
        {
            IComparer<string> collation = _shards[shardId].StringCollation;
            _shards[shardId].OnSearch = options =>
            {
                bool descending = options.Sort[0].sortOrder == SortOrder.Descending;
                int sign = descending ? -1 : 1;
                List<(long SurrogateId, object Value)> ordered = rows.ToList();
                ordered.Sort((x, y) =>
                {
                    int result = sign * (x.Value != null).CompareTo(y.Value != null);
                    if (result == 0 && x.Value != null)
                    {
                        result = sign * (x.Value is DateTime a ? a.CompareTo((DateTime)y.Value) : collation.Compare((string)x.Value, (string)y.Value));
                    }

                    return result != 0 ? result : x.SurrogateId.CompareTo(y.SurrogateId);
                });

                int start = 0;
                SqlContinuationToken token = SqlContinuationToken.FromString(options.ContinuationToken);
                if (token != null)
                {
                    int index = ordered.FindIndex(r => r.SurrogateId == token.ResourceSurrogateId);
                    (long _, object value) = ordered[index];
                    Assert.Equal(value is DateTime date ? date.ToString("o") : (string)value, token.SortValue);
                    start = index + 1;
                }

                var collector = ((SqlSearchOptions)options).SortValueCollector;
                List<(long SurrogateId, object Value)> page = ordered.Skip(start).Take(options.MaxItemCount + 1).ToList();
                string next = null;
                if (page.Count > options.MaxItemCount)
                {
                    page.RemoveAt(page.Count - 1);
                    (long sid, object value) = page[^1];
                    next = new SqlContinuationToken(new object[] { value is DateTime date ? date.ToString("o") : value, sid }).ToJson();
                }

                foreach ((long sid, object value) in page.Where(r => r.Value != null))
                {
                    collector.Add(TypeId(KnownResourceTypes.Observation), sid, value);
                }

                var entries = page.Select(r => new SearchResultEntry(Wrapper(KnownResourceTypes.Observation, r.SurrogateId.ToString(System.Globalization.CultureInfo.InvariantCulture), r.SurrogateId))).ToList();
                return new SearchResult(entries, next, null, options.UnsupportedSearchParams);
            };
        }
    }
}
