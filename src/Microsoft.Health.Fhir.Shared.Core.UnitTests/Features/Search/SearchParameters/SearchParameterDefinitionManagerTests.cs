// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Medino;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Extensions;
using Microsoft.Health.Fhir.Core.UnitTests.Features.Context;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using SearchParamType = Microsoft.Health.Fhir.ValueSets.SearchParamType;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Search
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class SearchParameterDefinitionManagerTests : IAsyncLifetime
    {
        private static readonly string ResourceId = "http://hl7.org/fhir/SearchParameter/Resource-id";
        private static readonly string ResourceLastUpdated = "http://hl7.org/fhir/SearchParameter/Resource-lastUpdated";
        private static readonly string ResourceProfile = "http://hl7.org/fhir/SearchParameter/Resource-profile";
        private static readonly string ResourceSecurity = "http://hl7.org/fhir/SearchParameter/Resource-security";
        private static readonly string ResourceQuery = "http://hl7.org/fhir/SearchParameter/Resource-query";
        private static readonly string ResourceTest = "http://hl7.org/fhir/SearchParameter/Resource-test";

        private readonly SearchParameterStatusManager _manager;
        private readonly ISearchParameterStatusDataStore _searchParameterStatusDataStore;
        private readonly SearchParameterDefinitionManager _searchParameterDefinitionManager;
        private readonly IMediator _mediator;
        private readonly SearchParameterInfo[] _searchParameterInfos;
        private readonly SearchParameterInfo _queryParameter;
        private readonly SearchParameterInfo _testSearchParamInfo;
        private readonly ISearchParameterSupportResolver _searchParameterSupportResolver;
        private readonly RequestContextAccessor<IFhirRequestContext> _fhirRequestContextAccessor;
        private readonly IFhirRequestContext _fhirRequestContext = new DefaultFhirRequestContext();
        private readonly ISearchParameterOperations _searchParameterOperations;
        private readonly ISearchService _searchService = Substitute.For<ISearchService>();
        private readonly ISearchParameterComparer<SearchParameterInfo> _searchParameterComparer;
        private readonly IFhirDataStore _fhirDataStore = Substitute.For<IFhirDataStore>();

        public SearchParameterDefinitionManagerTests()
        {
            _searchParameterSupportResolver = Substitute.For<ISearchParameterSupportResolver>();
            _mediator = Substitute.For<IMediator>();
            _searchParameterStatusDataStore = Substitute.For<ISearchParameterStatusDataStore>();
            _searchService = Substitute.For<ISearchService>();
            _fhirDataStore = Substitute.For<IFhirDataStore>();

            _searchService = Substitute.For<ISearchService>();
            var mockScopeProvider = _searchService.CreateMockScopeProvider();
            var mockStatusDataStoreScopeProvider = _searchParameterStatusDataStore.CreateMockScopeProvider();
            var mockFhirDataStoreProvider = _fhirDataStore.CreateMockScopeProvider();

            _searchParameterComparer = Substitute.For<ISearchParameterComparer<SearchParameterInfo>>();
            _searchParameterDefinitionManager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                _mediator,
                mockScopeProvider,
                _searchParameterComparer,
                mockStatusDataStoreScopeProvider,
                mockFhirDataStoreProvider,
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            _fhirRequestContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            _fhirRequestContextAccessor.RequestContext.Returns(_fhirRequestContext);

            _manager = new SearchParameterStatusManager(
                _searchParameterStatusDataStore,
                _searchParameterDefinitionManager,
                _searchParameterSupportResolver,
                _mediator,
                NullLogger<SearchParameterStatusManager>.Instance);

            _searchParameterStatusDataStore.GetSearchParameterStatuses(Arg.Any<CancellationToken>())
                .Returns(new[]
                {
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Enabled,
                        Uri = new Uri(ResourceId),
                    },
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Enabled,
                        Uri = new Uri(ResourceLastUpdated),
                        IsPartiallySupported = true,
                    },
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Disabled,
                        Uri = new Uri(ResourceProfile),
                    },
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Supported,
                        Uri = new Uri(ResourceSecurity),
                    },
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Enabled,
                        Uri = new Uri("http://test/Patient-preexisting2"),
                    },
                });

            _queryParameter = new SearchParameterInfo("_query", "_query", SearchParamType.Token, new Uri(ResourceQuery), baseResourceTypes: new List<string>() { "Patient" });
            _searchParameterInfos = new[]
            {
                new SearchParameterInfo("_id", "_id", SearchParamType.Token, new Uri(ResourceId)),
                new SearchParameterInfo("_lastUpdated", "_lastUpdated", SearchParamType.Token, new Uri(ResourceLastUpdated)),
                new SearchParameterInfo("_profile", "_profile", SearchParamType.Token, new Uri(ResourceProfile)),
                new SearchParameterInfo("_security", "_security", SearchParamType.Token, new Uri(ResourceSecurity)),
                _queryParameter,
            };

            _testSearchParamInfo = new SearchParameterInfo("_test", "_test", SearchParamType.Special, new Uri(ResourceTest));

            _searchParameterSupportResolver
                .IsSearchParameterSupported(Arg.Any<SearchParameterInfo>())
                .Returns((false, false));

            _searchParameterSupportResolver
                .IsSearchParameterSupported(Arg.Is(_searchParameterInfos[4]))
                .Returns((true, false));

            var searchParameterDataStoreValidator = Substitute.For<IDataStoreSearchParameterValidator>();
            searchParameterDataStoreValidator.ValidateSearchParameter(Arg.Any<SearchParameterInfo>(), out Arg.Any<string>()).Returns(true, null);

            var searchService = Substitute.For<ISearchService>();
            var fhirDataStore = Substitute.For<IFhirDataStore>();

            _searchParameterOperations = new SearchParameterOperations(
                _manager,
                _searchParameterDefinitionManager,
                ModelInfoProvider.Instance,
                _searchParameterSupportResolver,
                searchParameterDataStoreValidator,
                searchService.CreateMockScopeProvider(),
                fhirDataStore.CreateMockScopeProvider(),
                NullLogger<SearchParameterOperations>.Instance);
        }

        public async ValueTask InitializeAsync()
        {
            await _searchParameterDefinitionManager.EnsureInitializedAsync(CancellationToken.None);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        [Fact]
        public async Task GivenSupportedParams_WhenGettingSupported_ThenSupportedParamsReturned()
        {
            await _manager.EnsureInitializedAsync(CancellationToken.None);
            var supportedDefinitionManager = new SupportedSearchParameterDefinitionManager(_searchParameterDefinitionManager);
            var paramList = supportedDefinitionManager.GetSearchParametersRequiringReindexing();

            Assert.Collection(
                paramList,
                p =>
                {
                    Assert.True(p.IsSupported);
                    Assert.False(p.IsSearchable);
                },
                p2 =>
                {
                    Assert.True(p2.IsSupported);
                    Assert.False(p2.IsSearchable);
                });
        }

        [Fact]
        public async Task GivenSearchableParams_WhenGettingSearchable_ThenCorrectParamsReturned()
        {
            await _manager.EnsureInitializedAsync(CancellationToken.None);
            var searchableDefinitionManager = new SearchableSearchParameterDefinitionManager(_searchParameterDefinitionManager, _fhirRequestContextAccessor);
            var paramList = searchableDefinitionManager.AllSearchParameters.ToList();

            Assert.Equal(3, paramList.Count);
            Assert.All(paramList, p =>
            {
                Assert.True(p.IsSupported);
                Assert.True(p.IsSearchable);
            });

            // _type (ResourceTypeSearchParameter) is always searchable/supported,
            // even without a status store entry.
            Assert.Single(paramList, p => p.Code == SearchParameterNames.ResourceType);
        }

        [Fact]
        public async Task GivenContextToIncludePatialIndexedParams_WhenGettingSearchable_ThenCorrectParamsReturned()
        {
            await _manager.EnsureInitializedAsync(CancellationToken.None);
            _fhirRequestContext.IncludePartiallyIndexedSearchParams = true;
            var searchableDefinitionManager = new SearchableSearchParameterDefinitionManager(_searchParameterDefinitionManager, _fhirRequestContextAccessor);
            var paramList = searchableDefinitionManager.AllSearchParameters.OrderBy(p => p.Code);

            Assert.Collection(
                paramList,
                p =>
                {
                    Assert.True(p.IsSupported);
                    Assert.True(p.IsSearchable);
                },
                p2 =>
                {
                    Assert.True(p2.IsSupported);
                    Assert.True(p2.IsSearchable);
                },
                p3 =>
                {
                    Assert.True(p3.IsSupported);
                    Assert.False(p3.IsSearchable);
                },
                p4 =>
                {
                    Assert.True(p4.IsSupported);
                    Assert.False(p4.IsSearchable);
                },
                pType =>
                {
                    // _type (ResourceTypeSearchParameter) is always searchable/supported.
                    Assert.Equal("_type", pType.Code);
                    Assert.True(pType.IsSupported);
                    Assert.True(pType.IsSearchable);
                });

            _fhirRequestContext.IncludePartiallyIndexedSearchParams = false;
        }

        [Fact]
        public async Task GivenNoHeaderForPatiallyIndexedParams_WhenSearchingSupportedParameterByName_ThenExceptionThrown()
        {
            await _manager.EnsureInitializedAsync(CancellationToken.None);
            _fhirRequestContext.IncludePartiallyIndexedSearchParams = false;
            var searchableDefinitionManager = new SearchableSearchParameterDefinitionManager(_searchParameterDefinitionManager, _fhirRequestContextAccessor);

            Assert.Throws<SearchParameterNotSupportedException>(() => searchableDefinitionManager.GetSearchParameter(ResourceSecurity));

            _fhirRequestContext.IncludePartiallyIndexedSearchParams = false;
        }

        [Fact]
        public async Task GivenHeaderToIncludePatialIndexedParams_WhenSearchingSupportedParameterByName_ThenSupportedParamsReturned()
        {
            await _manager.EnsureInitializedAsync(CancellationToken.None);
            _fhirRequestContext.IncludePartiallyIndexedSearchParams = true;
            var searchableDefinitionManager = new SearchableSearchParameterDefinitionManager(_searchParameterDefinitionManager, _fhirRequestContextAccessor);

            var param = searchableDefinitionManager.GetSearchParameter(ResourceSecurity);
            SearchParameterInfo expectedSearchParam = _searchParameterInfos[3];
            ValidateSearchParam(expectedSearchParam, param);

            _fhirRequestContext.IncludePartiallyIndexedSearchParams = false;
        }

        [Fact]
        public void GivenASearchParameterDefinitionManager_WhenGettingExistingSearchParameterByName_CorrectParameterIsReturned()
        {
            SearchParameterInfo expectedSearchParam = _searchParameterInfos[0];
            SearchParameterInfo actualSearchParam = _searchParameterDefinitionManager.GetSearchParameter(
                "SearchParameter",
                expectedSearchParam.Code);

            ValidateSearchParam(expectedSearchParam, actualSearchParam);
        }

        [Fact]
        public void GivenASearchParameterDefinitionManager_WhenGettingNonexistentSearchParameterByName_ExceptionIsThrown()
        {
            Assert.Throws<SearchParameterNotSupportedException>(() => _searchParameterDefinitionManager.GetSearchParameter(
                "SearchParameter",
                _testSearchParamInfo.Code));
        }

        [Fact]
        public void GivenASearchParameterDefinitionManager_WhenTryingToGetExistingSearchParameter_ReturnsTrue()
        {
            SearchParameterInfo expectedSearchParam = _searchParameterInfos[0];
            Assert.True(_searchParameterDefinitionManager.TryGetSearchParameter(
                "SearchParameter",
                expectedSearchParam.Code,
                out SearchParameterInfo actualSearchParam));

            ValidateSearchParam(expectedSearchParam, actualSearchParam);
        }

        [Fact]
        public void GivenASearchParameterDefinitionManager_WhenTryingToGetNonexistentSearchParameter_ReturnsFalse()
        {
            Assert.False(_searchParameterDefinitionManager.TryGetSearchParameter(
                "SearchParameter",
                _testSearchParamInfo.Code,
                out SearchParameterInfo _));
        }

        [Fact]
        public void GivenASearchParameterDefinitionManager_WhenGettingExistingSearchParameterByUrl_CorrectParameterIsReturned()
        {
            SearchParameterInfo expectedSearchParam = _searchParameterInfos[0];
            SearchParameterInfo actualSearchParam = _searchParameterDefinitionManager.GetSearchParameter(expectedSearchParam.Url.OriginalString);

            ValidateSearchParam(expectedSearchParam, actualSearchParam);
        }

        [Fact]
        public void GivenCaseVariantDefinitionUris_WhenGettingByUrl_ThenExactCaseUriResolvesToMatchingDefinition()
        {
            var lowerUri = "http://test.org/SearchParameter/foo-bar";
            var upperUri = "http://test.org/SearchParameter/Foo-Bar";

            var lowerDefinition = new SearchParameterInfo(
                name: "foo-bar-lower",
                code: "foo-bar",
                searchParamType: SearchParamType.Token,
                url: new Uri(lowerUri),
                expression: "Patient.identifier",
                baseResourceTypes: new List<string> { "Patient" });

            var upperDefinition = new SearchParameterInfo(
                name: "foo-bar-upper",
                code: "foo-bar",
                searchParamType: SearchParamType.Token,
                url: new Uri(upperUri),
                expression: "Patient.active",
                baseResourceTypes: new List<string> { "Patient" });

            _searchParameterDefinitionManager.UrlLookup = new ConcurrentDictionary<string, SearchParameterInfo>(
                new Dictionary<string, SearchParameterInfo>
                {
                    [lowerUri] = lowerDefinition,
                    [upperUri] = upperDefinition,
                });

            SearchParameterInfo resolvedLower = _searchParameterDefinitionManager.GetSearchParameter(lowerUri);
            SearchParameterInfo resolvedUpper = _searchParameterDefinitionManager.GetSearchParameter(upperUri);

            Assert.Same(lowerDefinition, resolvedLower);
            Assert.Same(upperDefinition, resolvedUpper);

            Assert.False(_searchParameterDefinitionManager.TryGetSearchParameter("http://test.org/SearchParameter/FOO-BAR", out _));
        }

        [Fact]
        public void GivenASearchParameterDefinitionManager_WhenGettingNonexistentSearchParameterByUrl_ExceptionIsThrown()
        {
            Assert.Throws<SearchParameterNotSupportedException>(() => _searchParameterDefinitionManager.GetSearchParameter(_testSearchParamInfo.Url.OriginalString));
        }

        [Fact]
        public void GivenASearchParameterDefinitionManager_WhenGettingSearchParameterHashForExistingResourceType_ThenHashIsReturned()
        {
            // Initialize a search parameter
            var searchParam = new SearchParameter()
            {
                Url = "http://test/Patient-test",
                Type = Hl7.Fhir.Model.SearchParamType.String,
#if Stu3 || R4 || R4B
                Base = new List<ResourceType?>() { ResourceType.Patient },
#else
                Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient},
#endif
                Expression = "Patient.Name",
                Name = "test",
                Code = "test",
            };

            _searchParameterDefinitionManager.AddNewSearchParameters(new List<ITypedElement> { searchParam.ToTypedElement() });

            var searchParamHash = _searchParameterDefinitionManager.GetSearchParameterHashForResourceType("Patient");
            Assert.NotNull(searchParamHash);
        }

        [Fact]
        public async Task GivenASearchParameterDefinitionManager_WhenAddingACompositeSearchParameter_ThenComponentsAreResolvedAndValidated()
        {
#if Stu3
            ResourceReference CreateDefinition(string reference)
            {
                return new ResourceReference(reference);
            }
#else
            string CreateDefinition(string reference)
            {
                return reference;
            }
#endif

            // Initialize a search parameter
            var searchParam = new SearchParameter()
            {
                Url = "http://test/Patient-test",
                Type = Hl7.Fhir.Model.SearchParamType.Composite,
#if Stu3 || R4 || R4B
                Base = new List<ResourceType?>() { ResourceType.Patient },
#else
                Base = new List<VersionIndependentResourceTypesAll?>() { VersionIndependentResourceTypesAll.Patient },
#endif
                Expression = "Patient",
                Name = "test",
                Code = "test",
                Component = new List<SearchParameter.ComponentComponent>
                {
                    new()
                    {
                        Definition = CreateDefinition("http://hl7.org/fhir/SearchParameter/Resource-id"),
                        Expression = "id",
                    },
                    new()
                    {
                        Definition = CreateDefinition("http://hl7.org/fhir/SearchParameter/Resource-lastUpdated"),
                        Expression = "meta.lastUpdated",
                    },
                },
            };

            _searchParameterSupportResolver
                .IsSearchParameterSupported(Arg.Is<SearchParameterInfo>(p => p.Name == "test" && p.Component.All(c => c.ResolvedSearchParameter != null)))
                .Returns((true, false));

            // ValidateSearchParameterAsync only validates; it no longer updates the definition manager cache.
            // Component resolution is verified implicitly: the support resolver mock above returns (true, false)
            // only when all components have ResolvedSearchParameter set, so an unresolved component would cause
            // ValidateSearchParameterAsync to throw SearchParameterNotSupportedException.
            await _searchParameterOperations.ValidateSearchParameterAsync(searchParam.ToTypedElement(), CancellationToken.None);
        }

        [Fact]
        public void GivenASearchParameterDefinitionManager_WhenGettingSearchParameterHashForMissingResourceType_ThenNullIsReturned()
        {
            var searchParamHash = _searchParameterDefinitionManager.GetSearchParameterHashForResourceType("Foo");
            Assert.Null(searchParamHash);
        }

        [Fact]
        public async Task GivenASPDefinitionManager_WhenInitialed_ThenSearchParametersHashHasValues()
        {
            await _searchParameterDefinitionManager.HandleAsync(new Messages.Search.SearchParametersUpdatedNotification(new List<SearchParameterInfo>()), CancellationToken.None);
            var searchParams = _searchParameterDefinitionManager.GetSearchParameters("Patient");
            var patientHash = searchParams.CalculateSearchParameterHash();

            Assert.Equal(patientHash, _searchParameterDefinitionManager.GetSearchParameterHashForResourceType("Patient"));
        }

        [Fact]
        public void GivenASearchParameterDefinitionManager_WhenAddingNewParameter_ThenParameterIsAdded()
        {
            var patientParams = _searchParameterDefinitionManager.GetSearchParameters("Patient");
            var patientParamCount = patientParams.Count();

            // Initialize a search parameter
            var searchParam = new SearchParameter()
            {
                Url = "http://test/Patient-test",
                Type = Hl7.Fhir.Model.SearchParamType.String,
#if Stu3 || R4 || R4B
                Base = new List<ResourceType?>() { ResourceType.Patient },
#else
                Base = new List<VersionIndependentResourceTypesAll?>() { VersionIndependentResourceTypesAll.Patient },
#endif
                Expression = "Patient.name",
                Name = "test",
                Code = "test",
            };

            _searchParameterDefinitionManager.AddNewSearchParameters(new List<ITypedElement> { searchParam.ToTypedElement() });

            var patientParamsWithNew = _searchParameterDefinitionManager.GetSearchParameters("Patient");
            Assert.Equal(patientParamCount + 1, patientParamsWithNew.Count());
        }

        [Fact]
        public async Task GivenExistingSearchParameters_WhenStartingSearchParameterDefinitionManager_ThenExistingParametersAdded()
        {
            // Create some existing search paramters that will be returned when searching for resources
            // of type SearchParameter
            var searchParam = new SearchParameter()
            {
                Id = "id",
                Url = "http://test/Patient-preexisting",
                Type = Hl7.Fhir.Model.SearchParamType.String,
#if Stu3 || R4 || R4B
                Base = new List<ResourceType?>() { ResourceType.Patient },
#else
                Base = new List<VersionIndependentResourceTypesAll?>() { VersionIndependentResourceTypesAll.Patient },
#endif
                Expression = "Patient.name",
                Name = "preexisting",
                Code = "preexisting",
            };
            SearchResult result = GetSearchResultFromSearchParam(searchParam, "token");

            var searchParam2 = new SearchParameter()
            {
                Id = "id2",
                Url = "http://test/Patient-preexisting2",
                Type = Hl7.Fhir.Model.SearchParamType.String,
#if Stu3 || R4 || R4B
                Base = new List<ResourceType?>() { ResourceType.Patient },
#else
                Base = new List<VersionIndependentResourceTypesAll?>() { VersionIndependentResourceTypesAll.Patient },
#endif
                Expression = "Patient.name",
                Name = "preexisting2",
                Code = "preexisting2",
            };
            SearchResult result2 = GetSearchResultFromSearchParam(searchParam2, "token2");

            var searchParam3 = new SearchParameter()
            {
                Id = "QuestionnaireResponse-questionnaire2",
                Url = "http://hl7.org/fhir/SearchParameter/QuestionnaireResponse-questionnaire2",
                Type = Hl7.Fhir.Model.SearchParamType.Reference,
#if Stu3 || R4 || R4B
                Base = new List<ResourceType?>() { ResourceType.QuestionnaireResponse },
#else
                Base = new List<VersionIndependentResourceTypesAll?>() { VersionIndependentResourceTypesAll.QuestionnaireResponse },
#endif
                Expression = "QuestionnaireResponse.questionnaire",
                Name = "questionnaire2",
                Code = "questionnaire2",
            };
            SearchResult result3 = GetSearchResultFromSearchParam(searchParam3, "token3");

            var searchParam4 = new SearchParameter()
            {
                Id = "QuestionnaireResponse-questionnaire",
                Url = "http://hl7.org/fhir/SearchParameter/QuestionnaireResponse-questionnaire",
                Type = Hl7.Fhir.Model.SearchParamType.Reference,
#if Stu3 || R4 || R4B
                Base = new List<ResourceType?>() { ResourceType.QuestionnaireResponse },
#else
                Base = new List<VersionIndependentResourceTypesAll?>() { VersionIndependentResourceTypesAll.QuestionnaireResponse },
#endif
                Expression = "QuestionnaireResponse.questionnaire",
                Name = "questionnaire",
                Code = "questionnaire",
            };
            SearchResult result4 = GetSearchResultFromSearchParam(searchParam4, null);

            var searchService = Substitute.For<ISearchService>();

            searchService.SearchAsync(Arg.Is<SearchOptions>(options => options.ContinuationToken == null), Arg.Any<CancellationToken>())
                .Returns(result);
            searchService.SearchAsync(
                Arg.Is<SearchOptions>(
                    options => options.ContinuationToken == "token"),
                Arg.Any<CancellationToken>())
                .Returns(result2);
            searchService.SearchAsync(
               Arg.Is<SearchOptions>(
                   options => options.ContinuationToken == "token2"),
               Arg.Any<CancellationToken>())
               .Returns(result3);
            searchService.SearchAsync(
               Arg.Is<SearchOptions>(
                   options => options.ContinuationToken == "token3"),
               Arg.Any<CancellationToken>())
               .Returns(result4);

            var dataStoreSearchParamValidator = Substitute.For<IDataStoreSearchParameterValidator>();
            dataStoreSearchParamValidator.ValidateSearchParameter(Arg.Any<SearchParameterInfo>(), out Arg.Any<string>()).Returns(true);

            _searchParameterSupportResolver
                .IsSearchParameterSupported(Arg.Is<SearchParameterInfo>(s => s.Name.StartsWith("preexisting")))
                .Returns((true, false));

            var statusDataStore = Substitute.For<ISearchParameterStatusDataStore>();
            var fhirDataStore = Substitute.For<IFhirDataStore>();
            var searchParameterDefinitionManager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                _mediator,
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                statusDataStore.CreateMockScopeProvider(),
                fhirDataStore.CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            await searchParameterDefinitionManager.EnsureInitializedAsync(CancellationToken.None);

            var statusManager = new SearchParameterStatusManager(
                _searchParameterStatusDataStore,
                searchParameterDefinitionManager,
                _searchParameterSupportResolver,
                _mediator,
                NullLogger<SearchParameterStatusManager>.Instance);

            await statusManager.EnsureInitializedAsync(CancellationToken.None);

            var patientParams = searchParameterDefinitionManager.GetSearchParameters("Patient");
            Assert.False(patientParams.Where(p => p.Name == "preexisting").First().IsSearchable);
            Assert.True(patientParams.Where(p => p.Name == "preexisting2").First().IsSearchable);

            var questionnaireParams = searchParameterDefinitionManager.GetSearchParameters("QuestionnaireResponse");
            Assert.Single(questionnaireParams, p => p.Name == "questionnaire2");
        }

        [Fact]
        public void GivenExistingSearchParameters_WhenDeletingSearchParameter_ThenSearchParameterShouldBeDeleted()
        {
            var searchParameters = new SearchParameterInfo[]
            {
                new SearchParameterInfo(
                    name: "us-core-race",
                    code: "us-core-race",
                    searchParamType: SearchParamType.Token,
                    url: new Uri("http://hl7.org/fhir/us/core/SearchParameter/us-core-race4"),
                    expression: "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp3 | Patient.exp4",
                    baseResourceTypes: new List<string> { "Patient" }),
                new SearchParameterInfo(
                    name: "us-core-race",
                    code: "us-core-race",
                    searchParamType: SearchParamType.Token,
                    url: new Uri("http://hl7.org/fhir/us/core/SearchParameter/us-core-race3"),
                    expression: "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp3",
                    baseResourceTypes: new List<string> { "Patient" }),
                new SearchParameterInfo(
                    name: "us-core-race",
                    code: "us-core-race",
                    searchParamType: SearchParamType.Token,
                    url: new Uri("http://hl7.org/fhir/us/core/SearchParameter/us-core-race2"),
                    expression: "Patient.exp | Patient.exp1 | Patient.exp2",
                    baseResourceTypes: new List<string> { "Patient" }),
                new SearchParameterInfo(
                    name: "us-core-race",
                    code: "us-core-race",
                    searchParamType: SearchParamType.Token,
                    url: new Uri("http://hl7.org/fhir/us/core/SearchParameter/us-core-race1"),
                    expression: "Patient.exp | Patient.exp1",
                    baseResourceTypes: new List<string> { "Patient" }),
                new SearchParameterInfo(
                    name: "us-core-race",
                    code: "us-core-race",
                    searchParamType: SearchParamType.Token,
                    url: new Uri("http://hl7.org/fhir/us/core/SearchParameter/us-core-race"),
                    expression: "Patient.exp",
                    baseResourceTypes: new List<string> { "Patient" }),
            };

            _searchParameterDefinitionManager.UrlLookup = new ConcurrentDictionary<string, SearchParameterInfo>(
                searchParameters.ToDictionary(x => x.Url.OriginalString));
            _searchParameterDefinitionManager.TypeLookup = new ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>>();
            _searchParameterDefinitionManager.TypeLookup.TryAdd(
                "Patient",
                new ConcurrentDictionary<string, ConcurrentQueue<string>>(searchParameters.GroupBy(x => x.Code).ToDictionary(x => x.Key, x => new ConcurrentQueue<string>(x.Select(sp => sp.Url.OriginalString)))));

            for (int i = searchParameters.Length - 1; i >= 0; i--)
            {
                _searchParameterDefinitionManager.DeleteSearchParameter(searchParameters[i].Url.OriginalString);
                Assert.DoesNotContain(
                    _searchParameterDefinitionManager.UrlLookup,
                    _ => _searchParameterDefinitionManager.UrlLookup.TryGetValue(searchParameters[i].Url.OriginalString, out var _));

                if (_searchParameterDefinitionManager.TypeLookup.TryGetValue("Patient", out var patientLookup) &&
                    patientLookup.TryGetValue(searchParameters[i].Code, out var queue))
                {
                    Assert.DoesNotContain(queue, uri => string.Equals(uri, searchParameters[i].Url.OriginalString, StringComparison.OrdinalIgnoreCase));
                }
            }
        }

        [Fact]
        public void GivenTypeLookup_WhenGettingByResourceAndCode_ThenSearchParameterResolvesFromUrlLookup()
        {
            var searchParam = new SearchParameterInfo(
                name: "binding-test",
                code: "binding-test",
                searchParamType: SearchParamType.Token,
                url: new Uri("http://example.org/fhir/SearchParameter/binding-test"),
                expression: "Patient.identifier",
                baseResourceTypes: new List<string> { "Patient" });

            _searchParameterDefinitionManager.UrlLookup = new ConcurrentDictionary<string, SearchParameterInfo>(
                new Dictionary<string, SearchParameterInfo>
                {
                    [searchParam.Url.OriginalString] = searchParam,
                });

            _searchParameterDefinitionManager.TypeLookup = new ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>>(
                new Dictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>>
                {
                    ["Patient"] = new ConcurrentDictionary<string, ConcurrentQueue<string>>(
                        new Dictionary<string, ConcurrentQueue<string>>
                        {
                            ["binding-test"] = new ConcurrentQueue<string>(new[] { searchParam.Url.OriginalString }),
                        }),
                });

            SearchParameterInfo resolved = _searchParameterDefinitionManager.GetSearchParameter("Patient", "binding-test");
            Assert.Same(searchParam, resolved);
        }

        private static void ValidateSearchParam(SearchParameterInfo expectedSearchParam, SearchParameterInfo actualSearchParam)
        {
            Assert.Equal(expectedSearchParam.Code, actualSearchParam.Code);
            Assert.Equal(expectedSearchParam.Type, actualSearchParam.Type);
            Assert.Equal(expectedSearchParam.Url, actualSearchParam.Url);
        }

        private static SearchResult GetSearchResultFromSearchParam(SearchParameter searchParam, string continuationToken)
        {
            var serializer = new FhirJsonSerializer();

            var rawResource = new RawResource(
                    serializer.SerializeToString(searchParam),
                    FhirResourceFormat.Json,
                    false);

            var wrapper = new ResourceWrapper(
                new ResourceElement(
                    rawResource.ToITypedElement(ModelInfoProvider.Instance)),
                rawResource,
                new ResourceRequest("POST"),
                false,
                null,
                null,
                null);
            var searchEntry = new SearchResultEntry(wrapper);
            return new SearchResult(Enumerable.Repeat(searchEntry, 1), continuationToken, null, new List<Tuple<string, string>>());
        }

        /// <summary>
        /// Reproduces the SearchParameterNotSupportedException bug that occurs in production
        /// when the _type parameter has no entry in the Cosmos status store and a background task
        /// (no HTTP request context) accesses SearchOptionsFactory.ResourceTypeSearchParameter.
        ///
        /// The bug chain:
        /// 1. Refactor commit (4493ae1f9) registered ResourceTypeSearchParameter in UrlLookup,
        ///    making _type visible in AllSearchParameters for the first time.
        /// 2. EnsureInitializedAsync iterates AllSearchParameters, finds no status store entry
        ///    for _type, enters the else branch, and calls CheckSearchParameterSupport.
        /// 3. SearchParameterSupportResolver.IsSearchParameterSupported throws
        ///    "No target resources defined" because _type has no BaseResourceTypes/TargetResourceTypes.
        /// 4. The exception is caught → IsSearchable is set to false.
        /// 5. Background task calls SearchableSearchParameterDefinitionManager.GetSearchParameter("Resource", "_type").
        /// 6. No HTTP request context → UsePartialSearchParams returns false.
        /// 7. IsSearchable is false AND UsePartialSearchParams is false → throws SearchParameterNotSupportedException.
        /// </summary>
        [Fact]
        public async Task GivenResourceTypeParamWithNoStatusStoreEntry_WhenBackgroundTaskAccessesSearchableManager_ThenShouldNotThrow()
        {
            // Arrange: Create a status store that has NO entry for _type (Resource-type),
            // matching the actual production condition on failing Cosmos/Gen1 accounts.
            // Only include entries for other parameters — _type is deliberately absent.
            var statusDataStore = Substitute.For<ISearchParameterStatusDataStore>();
            statusDataStore.GetSearchParameterStatuses(Arg.Any<CancellationToken>())
                .Returns(new[]
                {
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Enabled,
                        Uri = new Uri(ResourceId),
                    },
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Enabled,
                        Uri = new Uri(ResourceLastUpdated),
                        IsPartiallySupported = true,
                    },

                    // Note: NO entry for _type (http://hl7.org/fhir/SearchParameter/Resource-type).
                    // This is the actual production condition — the status store simply doesn't
                    // have a row for it, so it hits the else branch in EnsureInitializedAsync.
                });

            var fhirDataStore = Substitute.For<IFhirDataStore>();
            var searchService = Substitute.For<ISearchService>();
            var searchParameterDefinitionManager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                _mediator,
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                statusDataStore.CreateMockScopeProvider(),
                fhirDataStore.CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            await searchParameterDefinitionManager.EnsureInitializedAsync(CancellationToken.None);

            var statusManager = new SearchParameterStatusManager(
                statusDataStore,
                searchParameterDefinitionManager,
                _searchParameterSupportResolver,
                _mediator,
                NullLogger<SearchParameterStatusManager>.Instance);

            await statusManager.EnsureInitializedAsync(CancellationToken.None);

            // Verify the fix: _type.IsSearchable should remain true because it is ResourceTypeSearchParameter,
            // which is a hardcoded parameter with no status store entry and cannot be
            // validated by SearchParameterSupportResolver (throws "No target resources defined").
            // Before the fix, EnsureInitializedAsync set IsSearchable = false for any param
            // not found in the status store (the else branch), which hit _type when the status
            // store had no entry for it.
            var resourceTypeParam = searchParameterDefinitionManager.GetSearchParameter("Resource", SearchParameterNames.ResourceType);
            Assert.True(resourceTypeParam.IsSearchable, "_type should remain searchable even without a status store entry");
            Assert.True(resourceTypeParam.IsSupported, "_type should remain supported even without a status store entry");

            // Simulate a background task context: RequestContext is null (no HTTP request)
            var nullContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            nullContextAccessor.RequestContext.Returns((IFhirRequestContext)null);

            var searchableManager = new SearchableSearchParameterDefinitionManager(
                searchParameterDefinitionManager, nullContextAccessor);

            // Act & Assert: This is the exact call that crashes in production.
            // SearchOptionsFactory.ResourceTypeSearchParameter calls this with ("Resource", "_type").
            // Before the fix, this throws SearchParameterNotSupportedException because:
            //   1. _type has no status store entry → else branch → IsSearchable = false
            //   2. Background task has no RequestContext → UsePartialSearchParams = false
            //   3. Both false → SearchableSearchParameterDefinitionManager throws
            var exception = Record.Exception(() =>
                searchableManager.GetSearchParameter("Resource", SearchParameterNames.ResourceType));

            Assert.Null(exception);
        }

        /// <summary>
        /// Verifies that _type (ResourceTypeSearchParameter) remains searchable and supported
        /// after multiple calls to EnsureInitializedAsync (simulating pod restarts or repeated
        /// initialization), even though _type never gets written to the status store.
        ///
        /// _type is a hardcoded parameter with no corresponding FHIR SearchParameter resource.
        /// The refresh loop in SearchParameterOperations explicitly filters out system-defined
        /// parameters before fetching, so _type is never persisted to the status store.
        /// This test ensures the fix is stable across repeated initialization cycles.
        /// </summary>
        [Fact]
        public async Task GivenResourceTypeParamWithNoStatusStoreEntry_WhenMultipleInitializationCyclesOccur_ThenRemainsSearchable()
        {
            // Arrange: Status store with NO entry for _type.
            // This matches existing Cosmos/Gen1 accounts whose status store was seeded
            // BEFORE the refactor commit added _type to AllSearchParameters.
            // New instances DO have _type in the store (seeded by CosmosDbSearchParameterStatusInitializer
            // via FilebasedSearchParameterStatusDataStore which iterates AllSearchParameters).
            var statusDataStore = Substitute.For<ISearchParameterStatusDataStore>();
            statusDataStore.GetSearchParameterStatuses(Arg.Any<CancellationToken>())
                .Returns(new[]
                {
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Enabled,
                        Uri = new Uri(ResourceId),
                    },
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Enabled,
                        Uri = new Uri(ResourceLastUpdated),
                        IsPartiallySupported = true,
                    },

                    // _type is deliberately absent from the status store.
                });

            var fhirDataStore = Substitute.For<IFhirDataStore>();
            var searchService = Substitute.For<ISearchService>();
            var searchParameterDefinitionManager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                _mediator,
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                statusDataStore.CreateMockScopeProvider(),
                fhirDataStore.CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            await searchParameterDefinitionManager.EnsureInitializedAsync(CancellationToken.None);

            var statusManager = new SearchParameterStatusManager(
                statusDataStore,
                searchParameterDefinitionManager,
                _searchParameterSupportResolver,
                _mediator,
                NullLogger<SearchParameterStatusManager>.Instance);

            // Act: Run EnsureInitializedAsync multiple times, simulating repeated refresh
            // cycles where the status store still has no _type entry.
            for (int i = 0; i < 3; i++)
            {
                await statusManager.EnsureInitializedAsync(CancellationToken.None);

                var resourceTypeParam = searchParameterDefinitionManager.GetSearchParameter(
                    "Resource", SearchParameterNames.ResourceType);
                Assert.True(resourceTypeParam.IsSearchable, $"_type should remain searchable after initialization cycle {i + 1}");
                Assert.True(resourceTypeParam.IsSupported, $"_type should remain supported after initialization cycle {i + 1}");
            }

            // Also verify that ApplySearchParameterStatuses (called during refresh) doesn't
            // affect _type, since it only processes statuses passed to it and _type has none.
            await statusManager.ApplySearchParameterStatuses(
                new[]
                {
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Enabled,
                        Uri = new Uri(ResourceId),
                    },
                },
                CancellationToken.None);

            var typeParamAfterApply = searchParameterDefinitionManager.GetSearchParameter(
                "Resource", SearchParameterNames.ResourceType);
            Assert.True(typeParamAfterApply.IsSearchable, "_type should remain searchable after ApplySearchParameterStatus");
            Assert.True(typeParamAfterApply.IsSupported, "_type should remain supported after ApplySearchParameterStatus");
        }

        /// <summary>
        /// Validates the new instance path: when the status store DOES contain an Enabled entry
        /// for _type (as seeded by CosmosDbSearchParameterStatusInitializer on new instances),
        /// _type should remain searchable and supported through initialization.
        /// </summary>
        [Fact]
        public async Task GivenResourceTypeParamWithEnabledStatusStoreEntry_WhenInitializing_ThenRemainsSearchable()
        {
            // Arrange: Status store WITH an Enabled entry for _type, matching new instances
            // where CosmosDbSearchParameterStatusInitializer seeds all AllSearchParameters.
            var statusDataStore = Substitute.For<ISearchParameterStatusDataStore>();
            statusDataStore.GetSearchParameterStatuses(Arg.Any<CancellationToken>())
                .Returns(new[]
                {
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Enabled,
                        Uri = new Uri(ResourceId),
                    },
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Enabled,
                        Uri = new Uri(ResourceLastUpdated),
                        IsPartiallySupported = true,
                    },
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Enabled,
                        Uri = SearchParameterNames.ResourceTypeUri,
                    },
                });

            var fhirDataStore = Substitute.For<IFhirDataStore>();
            var searchService = Substitute.For<ISearchService>();
            var searchParameterDefinitionManager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                _mediator,
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                statusDataStore.CreateMockScopeProvider(),
                fhirDataStore.CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            await searchParameterDefinitionManager.EnsureInitializedAsync(CancellationToken.None);

            var statusManager = new SearchParameterStatusManager(
                statusDataStore,
                searchParameterDefinitionManager,
                _searchParameterSupportResolver,
                _mediator,
                NullLogger<SearchParameterStatusManager>.Instance);

            await statusManager.EnsureInitializedAsync(CancellationToken.None);

            // Verify: _type should be searchable via the normal if-branch (status found, Enabled).
            var resourceTypeParam = searchParameterDefinitionManager.GetSearchParameter(
                "Resource", SearchParameterNames.ResourceType);
            Assert.True(resourceTypeParam.IsSearchable, "_type should be searchable when status store has Enabled entry");
            Assert.True(resourceTypeParam.IsSupported, "_type should be supported when status store has Enabled entry");

            // Also verify it works from SearchableSearchParameterDefinitionManager in
            // a background task context (null RequestContext).
            var nullContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            nullContextAccessor.RequestContext.Returns((IFhirRequestContext)null);

            var searchableManager = new SearchableSearchParameterDefinitionManager(
                searchParameterDefinitionManager, nullContextAccessor);

            var exception = Record.Exception(() =>
                searchableManager.GetSearchParameter("Resource", SearchParameterNames.ResourceType));

            Assert.Null(exception);
        }

        [Fact]
        public async Task GivenStorageInitializedNotification_WhenHandled_ThenFullChainPublishesSearchParametersInitialized()
        {
            // Tests that handling StorageInitializedNotification triggers definition-stage
            // initialization and publishes SearchParameterDefinitionManagerInitialized.
            // Note: The remainder of the chain (StatusManager → SearchParametersInitializedNotification)
            // is not testable here because the mediator is mocked.
            var notification = new Messages.Storage.StorageInitializedNotification();
            await _searchParameterDefinitionManager.HandleAsync(notification, CancellationToken.None);

            await _mediator.Received().PublishAsync(
                Arg.Any<Messages.Search.SearchParameterDefinitionManagerInitialized>(),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenStorageInitializedNotification_WhenDefinitionStageFails_ThenRetriesTotalThreeTimesAndDoesNotPublish()
        {
            // Simulate definition-stage failure by making the search service throw during SearchAsync,
            // which is called during LoadSearchParamsFromDataStore.
            // Need a fresh definition manager that hasn't been initialized yet
            var statusDataStore = Substitute.For<ISearchParameterStatusDataStore>();
            var fhirDataStore = Substitute.For<IFhirDataStore>();
            var searchService = Substitute.For<ISearchService>();
            var mediator = Substitute.For<IMediator>();

            searchService.SearchAsync(Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
                .Returns<SearchResult>(_ => throw new InvalidOperationException("Simulated search failure"));

            var definitionManager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                mediator,
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                statusDataStore.CreateMockScopeProvider(),
                fhirDataStore.CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            var notification = new Messages.Storage.StorageInitializedNotification();
            await definitionManager.HandleAsync(notification, CancellationToken.None);

            // Should have retried 3 times total and then given up silently
            await searchService.Received(3).SearchAsync(Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>());

            // SearchParameterDefinitionManagerInitialized should never have been published
            await mediator.DidNotReceive().PublishAsync(
                Arg.Any<Messages.Search.SearchParameterDefinitionManagerInitialized>(),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenStorageInitializedNotification_WhenStatusStageFails_ThenRetriesTotalThreeTimesAndDoesNotPublishFinalNotification()
        {
            // The status manager receives SearchParameterDefinitionManagerInitialized and calls
            // EnsureInitializedAsync. If it fails, the exception bubbles back to the definition
            // manager's EnsureInitializedAsync, which resets _initialized and rethrows.
            // The definition manager Handle() retries the whole thing 3 times.
            var statusDataStore = Substitute.For<ISearchParameterStatusDataStore>();
            statusDataStore.GetSearchParameterStatuses(Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
                .Returns(new[]
                {
                    new ResourceSearchParameterStatus
                    {
                        Status = SearchParameterStatus.Enabled,
                        Uri = new Uri(ResourceId),
                    },
                });

            var fhirDataStore = Substitute.For<IFhirDataStore>();
            var searchService = Substitute.For<ISearchService>();
            var mediator = Substitute.For<IMediator>();

            var definitionManager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                mediator,
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                statusDataStore.CreateMockScopeProvider(),
                fhirDataStore.CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            // When SearchParameterDefinitionManagerInitialized is published, simulate a status-stage failure
            mediator.PublishAsync(
                Arg.Any<Messages.Search.SearchParameterDefinitionManagerInitialized>(),
                Arg.Any<CancellationToken>())
                .Returns(_ => throw new InvalidOperationException("Simulated status-stage failure"));

            var notification = new Messages.Storage.StorageInitializedNotification();
            await definitionManager.HandleAsync(notification, CancellationToken.None);

            // The definition manager retries 3 times; each attempt publishes
            // SearchParameterDefinitionManagerInitialized (which then fails in the status manager)
            await mediator.Received(3).PublishAsync(
                Arg.Any<Messages.Search.SearchParameterDefinitionManagerInitialized>(),
                Arg.Any<CancellationToken>());

            // SearchParametersInitializedNotification should never have been published
            // because the status manager failed every time
            await mediator.DidNotReceive().PublishAsync(
                Arg.Any<Messages.Search.SearchParametersInitializedNotification>(),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenDataStorePageWithMultipleValidSearchParameters_WhenInitialized_ThenUsesMaxItemCount100AndBatchesPageBuild()
        {
            var model = CreateDelegatingModelInfoProvider();
            var searchParams = Enumerable.Range(1, 3)
                .Select(i => CreatePatientSearchParameter($"batch-valid-{i}", $"Patient.name"))
                .ToArray();

            SearchOptions capturedOptions = null;
            var searchService = Substitute.For<ISearchService>();
            searchService.SearchAsync(Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    capturedOptions = call.Arg<SearchOptions>();
                    return GetSearchResultFromSearchParams(searchParams, null);
                });

            var manager = new SearchParameterDefinitionManager(
                model,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                Substitute.For<ISearchParameterStatusDataStore>().CreateMockScopeProvider(),
                Substitute.For<IFhirDataStore>().CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            await manager.EnsureInitializedAsync(CancellationToken.None);

            Assert.NotNull(capturedOptions);
            Assert.Equal(100, capturedOptions.MaxItemCount);

            // 1 Build for embedded search-parameters.json + 1 batched Build for the 3-item data store page.
            model.Received(2).GetResourceTypeNames();

            foreach (var sp in searchParams)
            {
                Assert.True(manager.TryGetSearchParameter("Patient", sp.Code, out var resolved));
                Assert.Equal(sp.Url, resolved.Url.OriginalString);
            }
        }

        [Fact]
        public async Task GivenDataStorePageWithValidAndInvalidSearchParameters_WhenInitialized_ThenFallbackLoadsValidSearchParameters()
        {
            var valid1 = CreatePatientSearchParameter("fallback-valid-1", "Patient.name");
            var invalid = CreatePatientSearchParameter("fallback-invalid", string.Empty);
            var valid2 = CreatePatientSearchParameter("fallback-valid-2", "Patient.gender");

            var searchService = Substitute.For<ISearchService>();
            searchService.SearchAsync(Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
                .Returns(GetSearchResultFromSearchParams(new[] { valid1, invalid, valid2 }, null));

            var logger = Substitute.For<ILogger<SearchParameterDefinitionManager>>();
            var manager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                Substitute.For<ISearchParameterStatusDataStore>().CreateMockScopeProvider(),
                Substitute.For<IFhirDataStore>().CreateMockScopeProvider(),
                logger,
                Options.Create(new CoreFeatureConfiguration()));

            await manager.EnsureInitializedAsync(CancellationToken.None);

            Assert.True(manager.TryGetSearchParameter("Patient", "fallback-valid-1", out _));
            Assert.True(manager.TryGetSearchParameter("Patient", "fallback-valid-2", out _));
            Assert.False(manager.TryGetSearchParameter("Patient", "fallback-invalid", out _));
            Assert.False(manager.TryGetSearchParameter(invalid.Url, out _));

            logger.Received().Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<FhirException>(),
                Arg.Any<Func<object, Exception, string>>());
        }

        [Fact]
        public async Task GivenDataStorePageWithUnparseableRawResource_WhenInitialized_ThenFallbackLoadsRemainingValidSearchParameters()
        {
            var valid = CreatePatientSearchParameter("fallback-after-corrupt", "Patient.name");
            var validEntry = GetSearchResultFromSearchParam(valid, null).Results.Single();

            var corruptRawResource = new RawResource("{ invalid json", FhirResourceFormat.Json, false);
            var corruptWrapper = new ResourceWrapper(
                "corrupt-id",
                "1",
                KnownResourceTypes.SearchParameter,
                corruptRawResource,
                new ResourceRequest("POST"),
                DateTimeOffset.UtcNow,
                false,
                null,
                null,
                null);
            var corruptEntry = new SearchResultEntry(corruptWrapper);

            var searchService = Substitute.For<ISearchService>();
            searchService.SearchAsync(Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
                .Returns(new SearchResult(new[] { corruptEntry, validEntry }, null, null, new List<Tuple<string, string>>()));

            var logger = Substitute.For<ILogger<SearchParameterDefinitionManager>>();
            var manager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                Substitute.For<ISearchParameterStatusDataStore>().CreateMockScopeProvider(),
                Substitute.For<IFhirDataStore>().CreateMockScopeProvider(),
                logger,
                Options.Create(new CoreFeatureConfiguration()));

            await manager.EnsureInitializedAsync(CancellationToken.None);

            Assert.True(manager.TryGetSearchParameter("Patient", "fallback-after-corrupt", out _));
            logger.Received().Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception, string>>());
        }

        [Fact]
        public async Task GivenDataStorePageWithDerivedAndBaseResourceTypeSameCode_WhenInitialized_ThenDerivedParameterPrecedenceIsPreserved()
        {
            var derivedParam = CreatePatientSearchParameter("shared-precedence", "Patient.name");
            var baseParam = new SearchParameter
            {
                Id = "shared-precedence-base",
                Url = "http://example.org/fhir/SearchParameter/shared-precedence-base",
                Type = Hl7.Fhir.Model.SearchParamType.Token,
#if Stu3 || R4 || R4B
                Base = new List<ResourceType?> { ResourceType.Resource },
#else
                Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Resource },
#endif
                Expression = "Resource.meta.tag",
                Name = "shared-precedence",
                Code = "shared-precedence",
            };

            var searchService = Substitute.For<ISearchService>();
            searchService.SearchAsync(Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
                .Returns(GetSearchResultFromSearchParams(new[] { derivedParam, baseParam }, null));

            var manager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                Substitute.For<ISearchParameterStatusDataStore>().CreateMockScopeProvider(),
                Substitute.For<IFhirDataStore>().CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            await manager.EnsureInitializedAsync(CancellationToken.None);

            // Because derivedParam appeared before baseParam, Patient resolves to derivedParam while other types inherit baseParam.
            Assert.True(manager.TryGetSearchParameter("Patient", "shared-precedence", out var patientResolved));
            Assert.Equal(derivedParam.Url, patientResolved.Url.OriginalString);

            Assert.True(manager.TryGetSearchParameter("Observation", "shared-precedence", out var observationResolved));
            Assert.Equal(baseParam.Url, observationResolved.Url.OriginalString);
        }

        [Fact]
        public async Task GivenDataStorePageWithLateComparerFailure_WhenInitialized_ThenBisectionFallbackLoadsValidParameters()
        {
            var valid1 = CreatePatientSearchParameter("late-valid-1", "Patient.name");
            var collidingInvalid = CreatePatientSearchParameter("name", "Patient..invalid");
            var valid2 = CreatePatientSearchParameter("late-valid-2", "Patient.gender");

            var searchService = Substitute.For<ISearchService>();
            searchService.SearchAsync(Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
                .Returns(GetSearchResultFromSearchParams(new[] { valid1, collidingInvalid, valid2 }, null));

            var logger = Substitute.For<ILogger<SearchParameterDefinitionManager>>();
            var realComparer = new Shared.Core.Features.Search.Parameters.SearchParameterComparer(
                NullLogger<ISearchParameterComparer<SearchParameterInfo>>.Instance);
            var manager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                realComparer,
                Substitute.For<ISearchParameterStatusDataStore>().CreateMockScopeProvider(),
                Substitute.For<IFhirDataStore>().CreateMockScopeProvider(),
                logger,
                Options.Create(new CoreFeatureConfiguration()));

            await manager.EnsureInitializedAsync(CancellationToken.None);

            Assert.True(manager.TryGetSearchParameter("Patient", "late-valid-1", out _));
            Assert.True(manager.TryGetSearchParameter("Patient", "late-valid-2", out _));
            Assert.False(manager.TryGetSearchParameter(collidingInvalid.Url, out _));
            logger.Received().Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception, string>>());
        }

        [Fact]
        public async Task GivenDataStorePageWithInvalidAndDependentCompositeSearchParameter_WhenInitialized_ThenInvalidIsNotLeakedAndCompositeIsNotLoaded()
        {
            var valid = CreatePatientSearchParameter("comp-sibling-valid", "Patient.name");
            var invalid = CreatePatientSearchParameter("comp-sibling-invalid", string.Empty);
            var composite = new SearchParameter
            {
                Id = "comp-referencing-invalid",
                Url = "http://example.org/fhir/SearchParameter/comp-referencing-invalid",
                Type = Hl7.Fhir.Model.SearchParamType.Composite,
#if Stu3 || R4 || R4B
                Base = new List<ResourceType?> { ResourceType.Patient },
#else
                Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                Expression = "Patient",
                Name = "comp-referencing-invalid",
                Code = "comp-referencing-invalid",
                Component = new List<SearchParameter.ComponentComponent>
                {
                    new SearchParameter.ComponentComponent
                    {
#if Stu3
                        Definition = new ResourceReference(invalid.Url),
#else
                        Definition = invalid.Url,
#endif
                        Expression = "name",
                    },
                },
            };

            var searchService = Substitute.For<ISearchService>();
            searchService.SearchAsync(Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
                .Returns(GetSearchResultFromSearchParams(new[] { valid, invalid, composite }, null));

            var manager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                Substitute.For<ISearchParameterStatusDataStore>().CreateMockScopeProvider(),
                Substitute.For<IFhirDataStore>().CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            await manager.EnsureInitializedAsync(CancellationToken.None);

            Assert.True(manager.TryGetSearchParameter("Patient", "comp-sibling-valid", out _));
            Assert.False(manager.TryGetSearchParameter("Patient", "comp-sibling-invalid", out _));
            Assert.False(manager.TryGetSearchParameter(invalid.Url, out _));
            Assert.False(manager.TryGetSearchParameter("Patient", "comp-referencing-invalid", out _));
            Assert.False(manager.TryGetSearchParameter(composite.Url, out _));
        }

        [Fact]
        public async Task GivenDataStorePageWithNonBaseAndBaseParameters_WhenInitialized_ThenBatchesContiguousNonBaseRunsAndIsolatesBaseParameter()
        {
            var model = CreateDelegatingModelInfoProvider();
            var p1 = CreatePatientSearchParameter("run-1-a", "Patient.name");
            var p2 = CreatePatientSearchParameter("run-1-b", "Patient.gender");
            var baseParam = CreateBaseSearchParameter("run-base", "Resource.meta.tag", isDomainResource: false);
            var p3 = CreatePatientSearchParameter("run-2-a", "Patient.birthDate");
            var p4 = CreatePatientSearchParameter("run-2-b", "Patient.active");

            var searchService = Substitute.For<ISearchService>();
            searchService.SearchAsync(Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
                .Returns(GetSearchResultFromSearchParams(new[] { p1, p2, baseParam, p3, p4 }, null));

            var manager = new SearchParameterDefinitionManager(
                model,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                Substitute.For<ISearchParameterStatusDataStore>().CreateMockScopeProvider(),
                Substitute.For<IFhirDataStore>().CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            await manager.EnsureInitializedAsync(CancellationToken.None);

            // 1 embedded + 1 for [p1, p2] + 1 for [baseParam] + 1 for [p3, p4] = 4 Builds (not 6).
            model.Received(4).GetResourceTypeNames();

            foreach (var sp in new[] { p1, p2, p3, p4 })
            {
                Assert.True(manager.TryGetSearchParameter("Patient", sp.Code, out var resolved));
                Assert.Equal(sp.Url, resolved.Url.OriginalString);
            }

            Assert.True(manager.TryGetSearchParameter("Observation", baseParam.Code, out var resolvedBase));
            Assert.Equal(baseParam.Url, resolvedBase.Url.OriginalString);
        }

        [Fact]
        public async Task GivenDataStorePageWithCollidingDomainAndBaseResourceParameters_WhenInitialized_ThenExactDerivedTypeQueuesArePreserved()
        {
            const string code = "shared-tag-manager";
            var paramA = CreateBaseSearchParameter(code, "Resource.meta.tag", isDomainResource: true, idSuffix: "a");
            var paramB = CreateBaseSearchParameter(code, "Resource.meta.security", isDomainResource: false, idSuffix: "b");
            var paramS = CreateBaseSearchParameter(code, "Resource.meta.tag | Resource.meta.security", isDomainResource: false, idSuffix: "s");

            var searchService = Substitute.For<ISearchService>();
            searchService.SearchAsync(Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
                .Returns(GetSearchResultFromSearchParams(new[] { paramA, paramB, paramS }, null));

            var realComparer = new Shared.Core.Features.Search.Parameters.SearchParameterComparer(
                NullLogger<ISearchParameterComparer<SearchParameterInfo>>.Instance);
            var manager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                realComparer,
                Substitute.For<ISearchParameterStatusDataStore>().CreateMockScopeProvider(),
                Substitute.For<IFhirDataStore>().CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));

            await manager.EnsureInitializedAsync(CancellationToken.None);

            Assert.True(manager.TryGetSearchParameter(KnownResourceTypes.Patient, code, out var patientPrimary));
            Assert.Equal(paramS.Url, patientPrimary.Url.OriginalString);

            Assert.Equal(
                new[] { paramS.Url, paramB.Url },
                manager.GetSearchParameters(KnownResourceTypes.Resource).Where(sp => sp.Code == code).Select(sp => sp.Url.OriginalString).ToArray());
            Assert.Equal(
                new[] { paramS.Url, paramA.Url, paramB.Url },
                manager.GetSearchParameters(KnownResourceTypes.DomainResource).Where(sp => sp.Code == code).Select(sp => sp.Url.OriginalString).ToArray());
            Assert.Equal(
                new[] { paramS.Url, paramA.Url, paramB.Url },
                manager.GetSearchParameters(KnownResourceTypes.Patient).Where(sp => sp.Code == code).Select(sp => sp.Url.OriginalString).ToArray());
            Assert.Equal(
                new[] { paramS.Url, paramB.Url },
                manager.GetSearchParameters(KnownResourceTypes.Binary).Where(sp => sp.Code == code).Select(sp => sp.Url.OriginalString).ToArray());
        }

        [Fact]
        public async Task GivenCanceledTokenDuringDataStoreLoad_WhenInitialized_ThenOperationCanceledExceptionPropagatesAndLogsAborted()
        {
            using var cts = new CancellationTokenSource();
            var p1 = CreatePatientSearchParameter("cancel-1", "Patient.name");

            var searchService = Substitute.For<ISearchService>();
            searchService.SearchAsync(Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    cts.Cancel();
                    return GetSearchResultFromSearchParams(new[] { p1 }, null);
                });

            var logger = new CapturingLogger<SearchParameterDefinitionManager>();
            var manager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                Substitute.For<ISearchParameterStatusDataStore>().CreateMockScopeProvider(),
                Substitute.For<IFhirDataStore>().CreateMockScopeProvider(),
                logger,
                Options.Create(new CoreFeatureConfiguration()));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.EnsureInitializedAsync(cts.Token));

            var abortLog = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("LoadSearchParamsFromDataStore: Aborted", StringComparison.Ordinal));
            Assert.Equal(0, abortLog.Properties["Loaded"]);
            Assert.Equal(1, abortLog.Properties["Pages"]);
            Assert.True((long)abortLog.Properties["ElapsedMilliseconds"] >= 0);
        }

        [Fact]
        public async Task GivenMultiPageDataStoreWithValidInvalidAndCorruptEntries_WhenInitialized_ThenLogsStructuredCompletionCounters()
        {
            var valid1 = CreatePatientSearchParameter("log-valid-1", "Patient.name");
            var invalid = CreatePatientSearchParameter("log-invalid", string.Empty);
            var valid2 = CreatePatientSearchParameter("log-valid-2", "Patient.gender");

            var baseParam = CreateBaseSearchParameter("log-base", "Resource.meta.tag", isDomainResource: false);
            var valid3 = CreatePatientSearchParameter("log-valid-3", "Patient.active");

            var corruptWrapper = new ResourceWrapper(
                "log-corrupt-id",
                "1",
                KnownResourceTypes.SearchParameter,
                new RawResource("{ invalid json", FhirResourceFormat.Json, false),
                new ResourceRequest("POST"),
                DateTimeOffset.UtcNow,
                false,
                null,
                null,
                null);
            var page2Entries = new List<SearchResultEntry> { new SearchResultEntry(corruptWrapper) };
            page2Entries.AddRange(GetSearchResultFromSearchParams(new[] { baseParam, valid3 }, null).Results);

            var searchService = Substitute.For<ISearchService>();
            searchService.SearchAsync(Arg.Is<SearchOptions>(o => o.ContinuationToken == null), Arg.Any<CancellationToken>())
                .Returns(GetSearchResultFromSearchParams(new[] { valid1, invalid, valid2 }, "page-2"));
            searchService.SearchAsync(Arg.Is<SearchOptions>(o => o.ContinuationToken == "page-2"), Arg.Any<CancellationToken>())
                .Returns(new SearchResult(page2Entries, null, null, new List<Tuple<string, string>>()));

            var logger = new CapturingLogger<SearchParameterDefinitionManager>();
            var manager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                Substitute.For<ISearchParameterStatusDataStore>().CreateMockScopeProvider(),
                Substitute.For<IFhirDataStore>().CreateMockScopeProvider(),
                logger,
                Options.Create(new CoreFeatureConfiguration()));

            await manager.EnsureInitializedAsync(CancellationToken.None);

            Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("LoadSearchParamsFromDataStore: Starting", StringComparison.Ordinal));

            var completionLog = Assert.Single(logger.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("LoadSearchParamsFromDataStore: Total search parameters loaded = 4", StringComparison.Ordinal));
            Assert.Equal(4, completionLog.Properties["Loaded"]);
            Assert.Equal(2, completionLog.Properties["Failed"]);
            Assert.Equal(2, completionLog.Properties["Pages"]);
            Assert.Equal(1, completionLog.Properties["BaseTypeIsolated"]);
            Assert.True((int)completionLog.Properties["Bisections"] >= 1);
            Assert.True((long)completionLog.Properties["ElapsedMilliseconds"] >= 0);
        }

        [Fact]
        public async Task GivenDataStorePageWithStructurallyMalformedBaseJson_WhenInitialized_ThenMalformedEntryIsSkippedAndValidParametersLoad()
        {
            var validBefore = CreatePatientSearchParameter("malformed-before", "Patient.name");
            var validAfter = CreatePatientSearchParameter("malformed-after", "Patient.gender");

            // Syntactically valid JSON whose _base array contains a non-object element,
            // which only throws when Firely lazily traverses child elements (e.g. Children("base")).
            const string malformedJson =
                """{"resourceType":"SearchParameter","id":"malformed-base","url":"http://example.org/fhir/SearchParameter/malformed-base","name":"malformed-base","status":"active","code":"malformed-base","type":"string","expression":"Patient.name","base":["Patient"],"_base":[123]}""";

            var malformedWrapper = new ResourceWrapper(
                "malformed-base",
                "1",
                KnownResourceTypes.SearchParameter,
                new RawResource(malformedJson, FhirResourceFormat.Json, false),
                new ResourceRequest("POST"),
                DateTimeOffset.UtcNow,
                false,
                null,
                null,
                null);

            var entries = new List<SearchResultEntry>();
            entries.AddRange(GetSearchResultFromSearchParams(new[] { validBefore }, null).Results);
            entries.Add(new SearchResultEntry(malformedWrapper));
            entries.AddRange(GetSearchResultFromSearchParams(new[] { validAfter }, null).Results);

            var searchService = Substitute.For<ISearchService>();
            searchService.SearchAsync(Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
                .Returns(new SearchResult(entries, null, null, new List<Tuple<string, string>>()));

            var logger = new CapturingLogger<SearchParameterDefinitionManager>();
            var manager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                _searchParameterComparer,
                Substitute.For<ISearchParameterStatusDataStore>().CreateMockScopeProvider(),
                Substitute.For<IFhirDataStore>().CreateMockScopeProvider(),
                logger,
                Options.Create(new CoreFeatureConfiguration()));

            await manager.EnsureInitializedAsync(CancellationToken.None);

            Assert.True(manager.TryGetSearchParameter("Patient", "malformed-before", out _));
            Assert.True(manager.TryGetSearchParameter("Patient", "malformed-after", out _));
            Assert.False(manager.TryGetSearchParameter("Patient", "malformed-base", out _));

            var completionLog = Assert.Single(logger.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("LoadSearchParamsFromDataStore: Total search parameters loaded = 2", StringComparison.Ordinal));
            Assert.Equal(2, completionLog.Properties["Loaded"]);
            Assert.Equal(1, completionLog.Properties["Failed"]);
        }

        private static SearchParameter CreateBaseSearchParameter(string code, string expression, bool isDomainResource, string idSuffix = null)
        {
            string id = string.IsNullOrEmpty(idSuffix) ? code : $"{code}-{idSuffix}";
            return new SearchParameter
            {
                Id = id,
                Url = $"http://example.org/fhir/SearchParameter/{id}",
                Type = Hl7.Fhir.Model.SearchParamType.Token,
#if Stu3 || R4 || R4B
                Base = new List<ResourceType?> { isDomainResource ? ResourceType.DomainResource : ResourceType.Resource },
#else
                Base = new List<VersionIndependentResourceTypesAll?> { isDomainResource ? VersionIndependentResourceTypesAll.DomainResource : VersionIndependentResourceTypesAll.Resource },
#endif
                Expression = expression,
                Name = code,
                Code = code,
            };
        }

        private static SearchParameter CreatePatientSearchParameter(string code, string expression)
        {
            return new SearchParameter
            {
                Id = code,
                Url = $"http://example.org/fhir/SearchParameter/{code}",
                Type = Hl7.Fhir.Model.SearchParamType.String,
#if Stu3 || R4 || R4B
                Base = new List<ResourceType?> { ResourceType.Patient },
#else
                Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                Expression = expression,
                Name = code,
                Code = code,
            };
        }

        private static SearchResult GetSearchResultFromSearchParams(IEnumerable<SearchParameter> searchParams, string continuationToken)
        {
            var serializer = new FhirJsonSerializer();
            var entries = searchParams.Select(sp =>
            {
                var rawResource = new RawResource(
                    serializer.SerializeToString(sp),
                    FhirResourceFormat.Json,
                    false);

                var wrapper = new ResourceWrapper(
                    new ResourceElement(rawResource.ToITypedElement(ModelInfoProvider.Instance)),
                    rawResource,
                    new ResourceRequest("POST"),
                    false,
                    null,
                    null,
                    null);

                return new SearchResultEntry(wrapper);
            }).ToList();

            return new SearchResult(entries, continuationToken, null, new List<Tuple<string, string>>());
        }

        private static IModelInfoProvider CreateDelegatingModelInfoProvider()
        {
            var inner = ModelInfoProvider.Instance;
            var model = Substitute.For<IModelInfoProvider>();
            model.Version.Returns(_ => inner.Version);
            model.SupportedVersion.Returns(_ => inner.SupportedVersion);
            model.StructureDefinitionSummaryProvider.Returns(_ => inner.StructureDefinitionSummaryProvider);
            model.GetResourceTypeNames().Returns(_ => inner.GetResourceTypeNames());
            model.GetCompartmentTypeNames().Returns(_ => inner.GetCompartmentTypeNames());
            model.GetTypeForFhirType(Arg.Any<string>()).Returns(call => inner.GetTypeForFhirType(call.Arg<string>()));
            model.GetFhirTypeNameForType(Arg.Any<Type>()).Returns(call => inner.GetFhirTypeNameForType(call.Arg<Type>()));
            model.IsKnownResource(Arg.Any<string>()).Returns(call => inner.IsKnownResource(call.Arg<string>()));
            model.IsKnownCompartmentType(Arg.Any<string>()).Returns(call => inner.IsKnownCompartmentType(call.Arg<string>()));
            model.ToTypedElement(Arg.Any<RawResource>()).Returns(call => inner.ToTypedElement(call.Arg<RawResource>()));
            model.ToTypedElement(Arg.Any<ISourceNode>()).Returns(call => inner.ToTypedElement(call.Arg<ISourceNode>()));
            return model;
        }

        private sealed class CapturingLogger<T> : ILogger<T>
        {
            public List<(LogLevel Level, string Message, Dictionary<string, object> Properties)> Entries { get; } = new();

            public IDisposable BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                var props = new Dictionary<string, object>(StringComparer.Ordinal);
                if (state is IEnumerable<KeyValuePair<string, object>> kvps)
                {
                    foreach (KeyValuePair<string, object> kvp in kvps)
                    {
                        props[kvp.Key] = kvp.Value;
                    }
                }

                Entries.Add((logLevel, formatter(state, exception), props));
            }
        }
    }
}
