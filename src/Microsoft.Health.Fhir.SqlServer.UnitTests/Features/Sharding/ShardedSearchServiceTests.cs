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
        private static readonly string[] TypeNames = { "Group", KnownResourceTypes.Observation, KnownResourceTypes.Patient, KnownResourceTypes.Practitioner, KnownResourceTypes.SearchParameter };

        private static readonly SearchParameterInfo TypeParameter = new(SearchParameterNames.ResourceType, SearchParameterNames.ResourceType, SearchParamType.Token);
        private static readonly SearchParameterInfo IdParameter = new(SearchParameterNames.Id, SearchParameterNames.Id, SearchParamType.Token);
        private static readonly SearchParameterInfo LastUpdatedParameter = new(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated, SearchParamType.Date);
        private static readonly SearchParameterInfo DateParameter = new("date", "date", SearchParamType.Date);
        private static readonly SearchParameterInfo SubjectParameter = new("subject", "subject", SearchParamType.Reference, targetResourceTypes: new[] { "Group", KnownResourceTypes.Patient });

        private readonly ShardMapSnapshot _map = ShardMapSnapshot.CreateDefault(new short[] { 0, 1, 2 });
        private readonly List<string> _log = new();
        private readonly Dictionary<short, FakeShardStore> _shards;
        private readonly FakeShardStore _catalog;
        private readonly TestMeterFactory _meterFactory = new();
        private readonly ShardedSearchService _service;

        public ShardedSearchServiceTests()
        {
            ModelInfoProvider.SetProvider(MockModelInfoProviderBuilder.Create(FhirSpecification.R4).AddKnownTypes("Practitioner", "SearchParameter", "Group").Build());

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

            var readiness = new ShardReadiness();
            readiness.SetReady();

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
                new ShardingMetrics(_meterFactory),
                NullLogger<ShardedFhirDataStore>.Instance);

            ISearchParameterDefinitionManager definitions = Substitute.For<ISearchParameterDefinitionManager>();
            definitions.GetSearchParameter(KnownResourceTypes.Resource, SearchParameterNames.ResourceType).Returns(TypeParameter);

            _service = new ShardedSearchService(
                Substitute.For<ISearchOptionsFactory>(),
                dataStore,
                provider,
                shardMap,
                readiness,
                placement,
                resolver,
                model,
                () => definitions,
                Substitute.For<RequestContextAccessor<IFhirRequestContext>>(),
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
        public async Task GivenAPatientCompartmentSearch_WhenThePatientHasNoPointers_ThenOnlyThePatientShardIsSearched()
        {
            string patientId = PatientOnShard(2);

            await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), Expression.CompartmentSearch(KnownResourceTypes.Patient, patientId))), CancellationToken.None);

            Assert.Equal(new short[] { 2 }, SearchedShards());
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
                Assert.Equal(new[] { "Group", KnownResourceTypes.Observation, KnownResourceTypes.Patient }, types.Values);
            }
        }

        [Fact]
        public async Task GivenACustomSortOverSeveralShards_WhenSearched_ThenTheSearchIsNotSupported()
        {
            await Assert.ThrowsAsync<SearchOperationNotSupportedException>(
                () => _service.SearchAsync(Search(Types(KnownResourceTypes.Observation), sort: (DateParameter, SortOrder.Ascending)), CancellationToken.None));
        }

        [Fact]
        public async Task GivenACustomSortOnOneShard_WhenSearched_ThenTheShardSortsTheResults()
        {
            Serve(0, Rows(KnownResourceTypes.Practitioner, 1));

            SearchResult result = await _service.SearchAsync(Search(Types(KnownResourceTypes.Practitioner), sort: (DateParameter, SortOrder.Ascending)), CancellationToken.None);

            Assert.Single(result.Results);
        }

        [Fact]
        public async Task GivenIncludes_WhenAShardIsPartlyConsumed_ThenItIsQueriedAgainForTheConsumedMatchesAndIncludesAreDeduplicated()
        {
            Serve(0, Rows(KnownResourceTypes.Observation, 1, 3, 5), includePatient: true);
            Serve(1, Rows(KnownResourceTypes.Observation, 2, 4), includePatient: true);
            Expression include = Expression.Include(new[] { KnownResourceTypes.Observation }, SubjectParameter, KnownResourceTypes.Observation, KnownResourceTypes.Patient, null, wildCard: false, reversed: false, iterate: false);

            SearchResult result = await _service.SearchAsync(Search(Expression.And(Types(KnownResourceTypes.Observation), include), pageSize: 3), CancellationToken.None);

            Assert.Equal(new[] { "Observation/1", "Observation/2", "Observation/3" }, result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Match).Select(Key));
            Assert.Equal(new[] { "Patient/p1", "Patient/p0" }, result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Include).Select(Key));
            Assert.Equal(new[] { 3, 2 }, _shards[0].Searches.Select(s => s.MaxItemCount));
            Assert.Equal(new[] { 3, 1 }, _shards[1].Searches.Select(s => s.MaxItemCount));
        }

        private static short TypeId(string type) => (short)(Array.IndexOf(TypeNames, type) + 1);

        private static string Key(SearchResultEntry entry) => $"{entry.Resource.ResourceTypeName}/{entry.Resource.ResourceId}";

        private static Expression Types(params string[] types)
            => Expression.SearchParameter(
                TypeParameter,
                types.Length == 1 ? Expression.StringEquals(FieldName.TokenCode, null, types[0], false) : Expression.In(FieldName.TokenCode, null, types));

        private static Expression Id(string id) => Expression.SearchParameter(IdParameter, Expression.StringEquals(FieldName.TokenCode, null, id, false));

        private static Expression Subject(string patientId)
            => Expression.SearchParameter(
                SubjectParameter,
                Expression.And(
                    Expression.StringEquals(FieldName.ReferenceResourceType, null, KnownResourceTypes.Patient, false),
                    Expression.StringEquals(FieldName.ReferenceResourceId, null, patientId, false)));

        private static SearchOptions Search(Expression expression, int pageSize = 10, string token = null, params (SearchParameterInfo, SortOrder)[] sort)
            => new()
            {
                Expression = expression,
                MaxItemCount = pageSize,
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
    }
}
