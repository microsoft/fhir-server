// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Hl7.Fhir.Specification;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Shared.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using static Hl7.Fhir.Model.OperationOutcome;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Definition
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class SearchParameterDefinitionBuilderTests
    {
        private readonly FhirJsonParser _jsonParser = new FhirJsonParser();

        private readonly string _invalidEntriesFile = "SearchParametersWithInvalidEntries.json";
        private readonly string _invalidDefinitionsFile = "SearchParametersWithInvalidDefinitions.json";
        private readonly string _validEntriesFile = "SearchParameters.json";
        private readonly ConcurrentDictionary<string, SearchParameterInfo> _uriDictionary;
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> _resourceTypeDictionary;
        private readonly ISearchParameterComparer<SearchParameterInfo> _searchParameterComparer;

        public SearchParameterDefinitionBuilderTests()
        {
            _uriDictionary = new ConcurrentDictionary<string, SearchParameterInfo>();
            _resourceTypeDictionary = new ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>>();
            _searchParameterComparer = new SearchParameterComparer(Substitute.For<ILogger<ISearchParameterComparer<SearchParameterInfo>>>());
        }

        [Theory]
        [InlineData("Slot.start", TemporalType.Instant)]
        [InlineData("Slot.start.first()", TemporalType.Unknown)]
        public void GivenWrapperAndActiveModel_WhenConstructed_ThenTemporalTypeIsDerived(string expression, TemporalType expected)
        {
            SearchParameterWrapper wrapper = CreateWrapper(expression);

            var parameter = new SearchParameterInfo(wrapper, ModelInfoProvider.Instance);

            Assert.Equal(expected, parameter.TemporalType);
        }

        [Fact]
        public void GivenWrapperAndDifferentModel_WhenConstructed_ThenSuppliedModelDeterminesTemporalType()
        {
            SearchParameterWrapper wrapper = CreateWrapper("Slot.start");
            var model = Substitute.For<IModelInfoProvider>();

            var parameter = new SearchParameterInfo(wrapper, model);

            Assert.Equal(TemporalType.Unknown, parameter.TemporalType);
        }

        [Fact]
        public void GivenWrapperWithoutModel_WhenConstructed_ThenTemporalTypeIsUnknown()
        {
            SearchParameterWrapper wrapper = CreateWrapper("Slot.start");

            var parameter = new SearchParameterInfo(wrapper);

            Assert.Equal(TemporalType.Unknown, parameter.TemporalType);
        }

        [Theory]
        [InlineData("Slot-start", TemporalType.Instant)]
        [InlineData("Resource-lastUpdated", TemporalType.Instant)]
        [InlineData("individual-birthdate", TemporalType.Date)]
        [InlineData("ClaimResponse-payment-date", TemporalType.Date)]
#if R5
        [InlineData("Basic-created", TemporalType.DateTime)]
#else
        [InlineData("Basic-created", TemporalType.Date)]
#endif
        [InlineData("Schedule-date", TemporalType.Period)]
#if !R5
        [InlineData("Appointment-date", TemporalType.Instant)]
#endif
        public void GivenBundledDefinition_WhenLoadedAgain_ThenDerivedTemporalTypeAndInstanceAreRetained(
            string canonicalName,
            TemporalType expected)
        {
            var bundle = SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters("search-parameters.json", ModelInfoProvider.Instance);
            var entries = bundle.Entries.Select(e => e.Resource).ToList();
            SearchParameterDefinitionBuilder.Build(
                entries,
                _uriDictionary,
                _resourceTypeDictionary,
                ModelInfoProvider.Instance,
                _searchParameterComparer,
                NullLogger.Instance,
                isSystemDefined: true,
                enableTemporalClassification: true);
            SearchParameterInfo original = _uriDictionary[$"http://hl7.org/fhir/SearchParameter/{canonicalName}"];

            SearchParameterDefinitionBuilder.Build(
                entries,
                _uriDictionary,
                _resourceTypeDictionary,
                ModelInfoProvider.Instance,
                _searchParameterComparer,
                NullLogger.Instance);

            SearchParameterInfo retained = _uriDictionary[original.Url.OriginalString];
            Assert.Same(original, retained);
            Assert.Equal(expected, retained.TemporalType);
            Assert.True(retained.IsSystemDefined);
            Assert.Equal(ValueSets.SearchParamType.Date, retained.Type);
        }

        [Fact]
        public void GivenCustomDefinitionWithSubmittedTemporalType_WhenBuilt_ThenTemporalTypeIsUnknown()
        {
            const string url = "http://example.org/SearchParameter/custom-start";
            var parser = new FhirJsonParser(new ParserSettings { AcceptUnknownMembers = true });
            var resource = parser.Parse<SearchParameter>("""
                {
                  "resourceType": "SearchParameter",
                  "url": "http://example.org/SearchParameter/custom-start",
                  "name": "custom-start",
                  "code": "custom-start",
                  "status": "active",
                  "base": ["Slot"],
                  "type": "date",
                  "expression": "Slot.start",
                  "temporalType": "Period"
                }
                """);

            SearchParameterDefinitionBuilder.Build(
                new[] { resource.ToTypedElement() },
                _uriDictionary,
                _resourceTypeDictionary,
                ModelInfoProvider.Instance,
                _searchParameterComparer,
                NullLogger.Instance,
                enableTemporalClassification: true);

            Assert.Equal(TemporalType.Unknown, _uriDictionary[url].TemporalType);
            Assert.False(_uriDictionary[url].IsSystemDefined);
            Assert.DoesNotContain("TemporalType", Newtonsoft.Json.JsonConvert.SerializeObject(_uriDictionary[url]));
            Assert.DoesNotContain("TemporalType", System.Text.Json.JsonSerializer.Serialize(_uriDictionary[url]));
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public void GivenDisabledOrCustomClassification_WhenBuilding_ThenModelMetadataIsNotAccessed(
            bool isSystemDefined,
            bool enableTemporalClassification)
        {
            var model = CreateSlotModel();
            model.StructureDefinitionSummaryProvider.Provide("Slot")
                .Returns(_ => throw new InvalidOperationException("Classification must not run"));

            SearchParameterDefinitionBuilder.Build(
                new[] { CreateSlotSearchParameter().ToTypedElement() },
                _uriDictionary,
                _resourceTypeDictionary,
                model,
                _searchParameterComparer,
                NullLogger.Instance,
                isSystemDefined: isSystemDefined,
                enableTemporalClassification: enableTemporalClassification);

            Assert.Equal(TemporalType.Unknown, _uriDictionary["http://example.org/SearchParameter/test-start"].TemporalType);
            model.StructureDefinitionSummaryProvider.DidNotReceive().Provide("Slot");
        }

        [Theory]
        [InlineData("SearchParametersWithInvalidBase.json", "SearchParameter[http://hl7.org/fhir/SearchParameter/DomainResource-text].resource.base is not defined.")]
        public void GivenAnInvalidSearchParameterDefinitionFile_WhenBuilt_ThenInvalidDefinitionExceptionShouldBeThrown(string fileName, string expectedIssue)
        {
            BuildAndVerify(fileName, expectedIssue);
        }

        [Theory]
        [InlineData("Entry 1 is not a SearchParameter resource.")]
        [InlineData("SearchParameter[3].url is invalid.")]
        public void GivenASearchParameterDefinitionFileWithInvalidEntries_WhenBuilt_ThenInvalidDefinitionExceptionShouldBeThrown(string expectedIssue)
        {
            BuildAndVerify(_invalidEntriesFile, expectedIssue);
        }

        [Theory]
        [InlineData("SearchParameter[http://hl7.org/fhir/SearchParameter/DocumentReference-relationship].component is null or empty.")]
        [InlineData("SearchParameter[http://hl7.org/fhir/SearchParameter/Group-characteristic-value].component[1].definition.reference is null or empty or does not refer to a valid SearchParameter resource.")]
        [InlineData("SearchParameter[http://hl7.org/fhir/SearchParameter/Observation-code-value-quantity].component[0] cannot refer to a composite SearchParameter.")]
        [InlineData("SearchParameter[http://hl7.org/fhir/SearchParameter/Observation-code-value-string].component[1].expression is null or empty.")]
        [InlineData("SearchParameter[http://hl7.org/fhir/SearchParameter/Observation-device].resource.base is not defined.")]
        [InlineData("SearchParameter[http://hl7.org/fhir/SearchParameter/Observation-related].resource.expression is null or empty.")]
        public void GivenASearchParameterDefinitionFileWithInvalidDefinitions_WhenBuilt_ThenInvalidDefinitionExceptionShouldBeThrown(string expectedIssue)
        {
            BuildAndVerify(_invalidDefinitionsFile, expectedIssue);
        }

        [Fact]
        public void GivenAValidSearchParameterDefinitionFile_WhenBuilt_ThenUriDictionaryShouldContainAllSearchParameters()
        {
            var bundle = SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters(
                _validEntriesFile,
                ModelInfoProvider.Instance,
                $"{typeof(Definitions).Namespace}.DefinitionFiles",
                typeof(EmbeddedResourceManager).Assembly);

            SearchParameterDefinitionBuilder.Build(bundle.Entries.Select(e => e.Resource).ToList(), _uriDictionary, _resourceTypeDictionary, ModelInfoProvider.Instance, _searchParameterComparer, NullLogger.Instance);

            Assert.Equal(7, _uriDictionary.Count);

            Bundle staticBundle = Definitions.GetDefinition("SearchParameters");
            var expectedUrls = staticBundle.Entry
                .Select(entry => entry.FullUrl)
                .Concat(new[] { SearchParameterNames.ResourceTypeUri.OriginalString })
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase);

            Assert.Equal(
                expectedUrls,
                _uriDictionary.Values.Select(value => value.Url.ToString()).OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        }

        [Fact]
        public void GivenVectorSearchParameterExtension_WhenWrapped_ThenVectorConfigurationIsParsed()
        {
            // Arrange
            const string searchParameterJson = "{\"resourceType\":\"SearchParameter\",\"url\":\"https://example.org/fhir/SearchParameter/observation-note-vector\",\"name\":\"ObservationNoteVector\",\"status\":\"active\",\"code\":\"note-vector\",\"base\":[\"Observation\"],\"type\":\"special\",\"expression\":\"Observation.note.text\",\"extension\":[{\"url\":\"http://microsoft.com/fhir/StructureDefinition/vector-search-config\",\"extension\":[{\"url\":\"extractionPolicy\",\"valueCode\":\"perValueRow\"},{\"url\":\"maxInputTokens\",\"valueInteger\":1200},{\"url\":\"minimumScore\",\"valueDecimal\":0.65},{\"url\":\"chunkSizeTokens\",\"valueInteger\":400},{\"url\":\"chunkOverlapTokens\",\"valueInteger\":40},{\"url\":\"distanceMetric\",\"valueCode\":\"cosine\"}]}]}";

            // Exercise the definition reader's typed-element boundary, not POCO enum validation:
            // "special" is not a STU3 POCO enum value; these fixtures do not establish HTTP acceptance.
            ITypedElement searchParameter = FhirJsonNode.Parse(searchParameterJson)
                .ToTypedElement(ModelInfoProvider.StructureDefinitionSummaryProvider);

            // Act
            var searchParameterInfo = new SearchParameterInfo(new SearchParameterWrapper(searchParameter));

            // Assert
            Assert.Equal("active", searchParameterInfo.DefinitionStatus);
            Assert.NotNull(searchParameterInfo.VectorConfig);
            Assert.Equal(VectorTextExtractionPolicy.PerValueRow, searchParameterInfo.VectorConfig.ExtractionPolicy);
            Assert.Equal(1200, searchParameterInfo.VectorConfig.MaxInputTokens);
            Assert.Equal(0.65m, searchParameterInfo.VectorConfig.MinimumScore);
            Assert.Equal(400, searchParameterInfo.VectorConfig.ChunkSizeTokens);
            Assert.Equal(40, searchParameterInfo.VectorConfig.ChunkOverlapTokens);
            Assert.Equal("cosine", searchParameterInfo.VectorConfig.DistanceMetric);
        }

        [Theory]
        [InlineData("chunkSizeTokens", "valueInteger", "0")]
        [InlineData("chunkSizeTokens", "valueInteger", "3")]
        [InlineData("chunkOverlapTokens", "valueInteger", "-1")]
        [InlineData("distanceMetric", "valueCode", "euclidean")]
        [InlineData("sourceStrategy", "valueCode", "directText")]
        [InlineData("unsupportedSetting", "valueCode", "value")]
        public void GivenInvalidVectorIndexSetting_WhenWrapped_ThenDefinitionIsRejected(string setting, string valueType, string value)
        {
            // Arrange
            string searchParameterJson = $"{{\"resourceType\":\"SearchParameter\",\"url\":\"https://example.org/fhir/SearchParameter/observation-note-vector\",\"name\":\"ObservationNoteVector\",\"status\":\"active\",\"code\":\"note-vector\",\"base\":[\"Observation\"],\"type\":\"special\",\"expression\":\"Observation.note.text\",\"extension\":[{{\"url\":\"http://microsoft.com/fhir/StructureDefinition/vector-search-config\",\"extension\":[{{\"url\":\"{setting}\",\"{valueType}\":{(valueType == "valueCode" ? $"\"{value}\"" : value)}}}]}}]}}";
            ITypedElement searchParameter = FhirJsonNode.Parse(searchParameterJson)
                .ToTypedElement(ModelInfoProvider.StructureDefinitionSummaryProvider);

            // Act
            Action wrap = () => new SearchParameterInfo(new SearchParameterWrapper(searchParameter));

            // Assert
            Assert.Throws<InvalidDefinitionException>(wrap);
        }

        [Fact]
        public void GivenChunkOverlapNotSmallerThanChunkSize_WhenWrapped_ThenDefinitionIsRejected()
        {
            // Arrange
            const string searchParameterJson = "{\"resourceType\":\"SearchParameter\",\"url\":\"https://example.org/fhir/SearchParameter/observation-note-vector\",\"name\":\"ObservationNoteVector\",\"status\":\"active\",\"code\":\"note-vector\",\"base\":[\"Observation\"],\"type\":\"special\",\"expression\":\"Observation.note.text\",\"extension\":[{\"url\":\"http://microsoft.com/fhir/StructureDefinition/vector-search-config\",\"extension\":[{\"url\":\"chunkSizeTokens\",\"valueInteger\":100},{\"url\":\"chunkOverlapTokens\",\"valueInteger\":100}]}]}";
            ITypedElement searchParameter = FhirJsonNode.Parse(searchParameterJson)
                .ToTypedElement(ModelInfoProvider.StructureDefinitionSummaryProvider);

            // Act
            Action wrap = () => new SearchParameterInfo(new SearchParameterWrapper(searchParameter));

            // Assert
            Assert.Throws<InvalidDefinitionException>(wrap);
        }

        [Fact]
        public void GivenChunkSizeAboveProviderLimit_WhenWrapped_ThenDefinitionIsRejected()
        {
            // Arrange
            string searchParameterJson = $"{{\"resourceType\":\"SearchParameter\",\"url\":\"https://example.org/fhir/SearchParameter/observation-note-vector\",\"name\":\"ObservationNoteVector\",\"status\":\"active\",\"code\":\"note-vector\",\"base\":[\"Observation\"],\"type\":\"special\",\"expression\":\"Observation.note.text\",\"extension\":[{{\"url\":\"http://microsoft.com/fhir/StructureDefinition/vector-search-config\",\"extension\":[{{\"url\":\"chunkSizeTokens\",\"valueInteger\":{VectorSearchConfiguration.MaxEmbeddingInputTokens + 1}}}]}}]}}";
            ITypedElement searchParameter = FhirJsonNode.Parse(searchParameterJson)
                .ToTypedElement(ModelInfoProvider.StructureDefinitionSummaryProvider);

            // Act
            Action wrap = () => new SearchParameterInfo(new SearchParameterWrapper(searchParameter));

            // Assert
            Assert.Throws<InvalidDefinitionException>(wrap);
        }

        [Theory]
        [InlineData("-0.01")]
        [InlineData("1.01")]
        public void GivenInvalidVectorMinimumScore_WhenWrapped_ThenDefinitionIsRejected(string minimumScore)
        {
            // Arrange
            string searchParameterJson = $"{{\"resourceType\":\"SearchParameter\",\"url\":\"https://example.org/fhir/SearchParameter/observation-note-vector\",\"name\":\"ObservationNoteVector\",\"status\":\"active\",\"code\":\"note-vector\",\"base\":[\"Observation\"],\"type\":\"special\",\"expression\":\"Observation.note.text\",\"extension\":[{{\"url\":\"http://microsoft.com/fhir/StructureDefinition/vector-search-config\",\"extension\":[{{\"url\":\"minimumScore\",\"valueDecimal\":{minimumScore}}}]}}]}}";
            ITypedElement searchParameter = FhirJsonNode.Parse(searchParameterJson)
                .ToTypedElement(ModelInfoProvider.StructureDefinitionSummaryProvider);

            // Act
            Action wrap = () => new SearchParameterInfo(new SearchParameterWrapper(searchParameter));

            // Assert
            Assert.Throws<InvalidDefinitionException>(wrap);
        }

        [Theory]
        [InlineData("unsupported")]
        [InlineData("999")]
        [InlineData("1")]
        [InlineData("firstValue,concatenate")]
        public void GivenUnsupportedVectorExtractionPolicy_WhenWrapped_ThenDefinitionIsRejected(string extractionPolicy)
        {
            // Arrange
            ITypedElement searchParameter = CreateVectorSearchParameter($"{{\"url\":\"extractionPolicy\",\"valueCode\":\"{extractionPolicy}\"}}");

            // Act
            Action wrap = () => new SearchParameterInfo(new SearchParameterWrapper(searchParameter));

            // Assert
            Assert.Throws<InvalidDefinitionException>(wrap);
        }

        [Theory]
        [InlineData("firstValue", VectorTextExtractionPolicy.FirstValue)]
        [InlineData("concatenate", VectorTextExtractionPolicy.Concatenate)]
        [InlineData("perValueRow", VectorTextExtractionPolicy.PerValueRow)]
        public void GivenDocumentedVectorExtractionPolicy_WhenWrapped_ThenPolicyIsParsed(string extractionPolicy, VectorTextExtractionPolicy expectedPolicy)
        {
            // Arrange
            ITypedElement searchParameter = CreateVectorSearchParameter($"{{\"url\":\"extractionPolicy\",\"valueCode\":\"{extractionPolicy}\"}}");

            // Act
            var searchParameterInfo = new SearchParameterInfo(new SearchParameterWrapper(searchParameter));

            // Assert
            Assert.Equal(expectedPolicy, searchParameterInfo.VectorConfig.ExtractionPolicy);
        }

        [Theory]
        [InlineData("fr-FR")]
        [InlineData("de-DE")]
        public void GivenServerCultureUsesDecimalComma_WhenVectorMinimumScoreWrapped_ThenScoreIsParsedInvariantly(string cultureName)
        {
            // Arrange
            ITypedElement searchParameter = CreateVectorSearchParameter("{\"url\":\"minimumScore\",\"valueDecimal\":0.65}");
            CultureInfo originalCulture = CultureInfo.CurrentCulture;

            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);

                // Act
                var searchParameterInfo = new SearchParameterInfo(new SearchParameterWrapper(searchParameter));

                // Assert
                Assert.Equal(0.65m, searchParameterInfo.VectorConfig.MinimumScore);
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }
        }

        [Theory]
        [InlineData("extractionPolicy")]
        [InlineData("maxInputTokens")]
        [InlineData("minimumScore")]
        [InlineData("chunkSizeTokens")]
        [InlineData("chunkOverlapTokens")]
        [InlineData("distanceMetric")]
        public void GivenVectorSettingWithoutValue_WhenWrapped_ThenDefinitionIsRejected(string setting)
        {
            // Arrange
            ITypedElement searchParameter = CreateVectorSearchParameter($"{{\"url\":\"{setting}\"}}");

            // Act
            Action wrap = () => new SearchParameterInfo(new SearchParameterWrapper(searchParameter));

            // Assert
            Assert.Throws<InvalidDefinitionException>(wrap);
        }

        private static ITypedElement CreateVectorSearchParameter(string vectorSetting)
        {
            string searchParameterJson = $"{{\"resourceType\":\"SearchParameter\",\"url\":\"https://example.org/fhir/SearchParameter/observation-note-vector\",\"name\":\"ObservationNoteVector\",\"status\":\"active\",\"code\":\"note-vector\",\"base\":[\"Observation\"],\"type\":\"special\",\"expression\":\"Observation.note.text\",\"extension\":[{{\"url\":\"http://microsoft.com/fhir/StructureDefinition/vector-search-config\",\"extension\":[{vectorSetting}]}}]}}";
            return FhirJsonNode.Parse(searchParameterJson)
                .ToTypedElement(ModelInfoProvider.StructureDefinitionSummaryProvider);
        }

        [Fact]
        public void GivenAValidSearchParameterDefinitionFile_WhenBuilt_ThenAllResourceTypesShouldBeIncluded()
        {
            var bundle = SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters(
                _validEntriesFile,
                ModelInfoProvider.Instance,
                $"{typeof(Definitions).Namespace}.DefinitionFiles",
                typeof(EmbeddedResourceManager).Assembly);

            SearchParameterDefinitionBuilder.Build(bundle.Entries.Select(e => e.Resource).ToList(), _uriDictionary, _resourceTypeDictionary, ModelInfoProvider.Instance, _searchParameterComparer, NullLogger.Instance);

            Assert.Equal(
                ModelInfoProvider.GetResourceTypeNames().Concat(new[] { "Resource", "DomainResource" }).OrderBy(x => x).ToArray(),
                _resourceTypeDictionary.Select(x => x.Key).OrderBy(x => x).ToArray());
        }

        [Fact]
        public void GivenAValidSearchParameterDefinitionFile_WhenBuilt_ThenCorrectListOfSearchParametersIsBuiltForEntriesWithSingleBase()
        {
            var bundle = SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters(
                _validEntriesFile,
                ModelInfoProvider.Instance,
                $"{typeof(Definitions).Namespace}.DefinitionFiles",
                typeof(EmbeddedResourceManager).Assembly);

            SearchParameterDefinitionBuilder.Build(bundle.Entries.Select(e => e.Resource).ToList(), _uriDictionary, _resourceTypeDictionary, ModelInfoProvider.Instance, _searchParameterComparer, NullLogger.Instance);
            IDictionary<string, ConcurrentQueue<string>> searchParametersDictionary = _resourceTypeDictionary[ResourceType.Account.ToString()];

            ValidateSearchParameters(
                searchParametersDictionary,
                ("_type", SearchParamType.Token, "Resource.type().name"),
                ("_id", SearchParamType.Token, "Resource.id"),
                ("balance", SearchParamType.Quantity, "Account.balance"),
                ("identifier", SearchParamType.Token, "Account.identifier"));
        }

#if R5
        [Fact]
        public void GivenR5SystemSearchParameters_WhenBuilt_ThenResourceTypeCodeResolvesToTokenDefinition()
        {
            var bundle = SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters(
                "search-parameters.json",
                ModelInfoProvider.Instance);

            SearchParameterDefinitionBuilder.Build(
                bundle.Entries.Select(e => e.Resource).ToList(),
                _uriDictionary,
                _resourceTypeDictionary,
                ModelInfoProvider.Instance,
                _searchParameterComparer,
                NullLogger.Instance,
                isSystemDefined: true);

            var resourceTypeByUrl = _uriDictionary.Values
                .Where(x => x.Url != null && string.Equals(x.Url.OriginalString, SearchParameterNames.ResourceTypeUri.OriginalString, StringComparison.OrdinalIgnoreCase))
                .ToList();

            Assert.NotEmpty(resourceTypeByUrl);
            Assert.Contains(resourceTypeByUrl, sp => sp.Type == SearchParamType.Token.ToValueSet());

            Assert.True(_resourceTypeDictionary.TryGetValue(KnownResourceTypes.Resource, out var resourceLookup));
            Assert.True(resourceLookup.TryGetValue(SearchParameterNames.ResourceType, out var queue));

            SearchParameterInfo typeParam = _uriDictionary[queue.First()];
            Assert.Equal(SearchParamType.Token.ToValueSet(), typeParam.Type);
        }
#endif

        [Theory]
        [InlineData(ResourceType.MedicationRequest)]
        [InlineData(ResourceType.MedicationAdministration)]
        [InlineData(ResourceType.Medication)]
        [InlineData(ResourceType.MedicationDispense)]
        public void GivenAValidSearchParameterDefinitionFile_WhenBuilt_ThenCorrectListOfSearchParametersIsBuiltForEntriesWithMultipleBase(ResourceType resourceType)
        {
            var bundle = SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters(
                _validEntriesFile,
                ModelInfoProvider.Instance,
                $"{typeof(Definitions).Namespace}.DefinitionFiles",
                typeof(EmbeddedResourceManager).Assembly);

            SearchParameterDefinitionBuilder.Build(bundle.Entries.Select(e => e.Resource).ToList(), _uriDictionary, _resourceTypeDictionary, ModelInfoProvider.Instance, _searchParameterComparer, NullLogger.Instance);

            IDictionary<string, ConcurrentQueue<string>> searchParametersDictionary = _resourceTypeDictionary[resourceType.ToString()];

            ValidateSearchParameters(
                searchParametersDictionary,
                ("_type", SearchParamType.Token, "Resource.type().name"),
                ("_id", SearchParamType.Token, "Resource.id"),
                ("identifier", SearchParamType.Token, "MedicationRequest.identifier | MedicationAdministration.identifier | Medication.identifier | MedicationDispense.identifier"));
        }

        [Fact]
        public void GivenExistingSearchParameterWithSameUrl_WhenBuilt_ThenStaticResourceTypeDefinitionOverwrites()
        {
            var existingParam = new SearchParameterInfo(
                name: "existing-resource-type",
                code: SearchParameterNames.ResourceType,
                searchParamType: Microsoft.Health.Fhir.ValueSets.SearchParamType.Special,
                url: SearchParameterNames.ResourceTypeUri,
                expression: "Resource.meta",
                baseResourceTypes: new List<string> { KnownResourceTypes.Resource });

            _uriDictionary[SearchParameterNames.ResourceTypeUri.OriginalString] = existingParam;

            SearchParameterDefinitionBuilder.Build(
                new List<ITypedElement>(),
                _uriDictionary,
                _resourceTypeDictionary,
                ModelInfoProvider.Instance,
                _searchParameterComparer,
                NullLogger.Instance,
                isSystemDefined: true);

            // The static ResourceTypeSearchParameter always overwrites any pre-existing entry
            // for the _type URL, ensuring the Token-typed definition is the single source of truth.
            Assert.True(_uriDictionary.TryGetValue(SearchParameterNames.ResourceTypeUri.OriginalString, out var resolved));
            Assert.Same(SearchParameterInfo.ResourceTypeSearchParameter, resolved);
        }

        [Fact]
        public void GivenValidSearchParameterDefinitionFile_WhenBuilt_ThenInjectedResourceTypeParameterIsSystemDefined()
        {
            var bundle = SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters(
                _validEntriesFile,
                ModelInfoProvider.Instance,
                $"{typeof(Definitions).Namespace}.DefinitionFiles",
                typeof(EmbeddedResourceManager).Assembly);

            SearchParameterDefinitionBuilder.Build(
                bundle.Entries.Select(e => e.Resource).ToList(),
                _uriDictionary,
                _resourceTypeDictionary,
                ModelInfoProvider.Instance,
                _searchParameterComparer,
                NullLogger.Instance);

            Assert.True(_uriDictionary.TryGetValue(SearchParameterNames.ResourceTypeUri.OriginalString, out var resolved));
            Assert.True(resolved.IsSystemDefined);
        }

        [Fact]
        public void GivenSystemDefinedResourceTypeParameter_WhenBuiltAgainAsNonSystem_ThenSystemDefinedRemainsTrue()
        {
            SearchParameterDefinitionBuilder.Build(
                new List<ITypedElement>(),
                _uriDictionary,
                _resourceTypeDictionary,
                ModelInfoProvider.Instance,
                _searchParameterComparer,
                NullLogger.Instance,
                isSystemDefined: true);

            var resourceTypeSearchParameter = new SearchParameter
            {
                Url = SearchParameterNames.ResourceTypeUri.OriginalString,
                Code = SearchParameterNames.ResourceType,
                Name = SearchParameterNames.ResourceType,
                Type = SearchParamType.Token,
                Expression = "Resource.type().name",
#if R4 || R4B || Stu3
                Base = new List<ResourceType?> { ResourceType.Resource },
#else
                Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Resource },
#endif
            };

            SearchParameterDefinitionBuilder.Build(
                new List<ITypedElement> { resourceTypeSearchParameter.ToTypedElement() },
                _uriDictionary,
                _resourceTypeDictionary,
                ModelInfoProvider.Instance,
                _searchParameterComparer,
                NullLogger.Instance,
                isSystemDefined: false);

            Assert.True(_uriDictionary.TryGetValue(SearchParameterNames.ResourceTypeUri.OriginalString, out var resolved));
            Assert.True(resolved.IsSystemDefined);
        }

        [Fact]
        public void GivenRepeatedBuildCalls_WhenBuilding_ThenBaseTypeLookupIsCachedAndIncrementalDefinitionsArePreserved()
        {
            var model = Substitute.For<IModelInfoProvider>();
            model.Version.Returns(ModelInfoProvider.Instance.Version);
            model.GetResourceTypeNames().Returns(new[] { "Resource", "DomainResource", "Patient", "Observation" });
            model.GetTypeForFhirType(Arg.Any<string>()).Returns(call => ModelInfoProvider.Instance.GetTypeForFhirType(call.Arg<string>()));
            model.GetFhirTypeNameForType(Arg.Any<Type>()).Returns(call => ModelInfoProvider.Instance.GetFhirTypeNameForType(call.Arg<Type>()));

            SearchParameter resourceTag1 = CreateSearchParameter("http://example.org/SearchParameter/resource-tag", "resource-tag", SearchParamType.Token, "Resource.meta.tag", KnownResourceTypes.Resource);
            SearchParameter patientCustom = CreateSearchParameter("http://example.org/SearchParameter/patient-custom", "patient-custom", SearchParamType.String, "Patient.name", KnownResourceTypes.Patient);
            SearchParameter resourceTag2 = CreateSearchParameter("http://example.org/SearchParameter/resource-tag-2", "resource-tag-2", SearchParamType.Token, "Resource.meta.security", KnownResourceTypes.Resource);
            SearchParameter observationCustom = CreateSearchParameter("http://example.org/SearchParameter/observation-custom", "observation-custom", SearchParamType.Token, "Observation.code", KnownResourceTypes.Observation);

            SearchParameterDefinitionBuilder.Build(
                new List<ITypedElement> { resourceTag1.ToTypedElement(), patientCustom.ToTypedElement() },
                _uriDictionary,
                _resourceTypeDictionary,
                model,
                _searchParameterComparer,
                NullLogger.Instance);

            SearchParameterDefinitionBuilder.Build(
                new List<ITypedElement> { resourceTag2.ToTypedElement(), observationCustom.ToTypedElement() },
                _uriDictionary,
                _resourceTypeDictionary,
                model,
                _searchParameterComparer,
                NullLogger.Instance);

            // Base type resolution is cached per IModelInfoProvider across Build calls,
            // while definitionsBuiltInThisCall is scoped per Build so the second call's Resource parameter propagates.
            model.Received(1).GetTypeForFhirType("Resource");
            model.Received(1).GetTypeForFhirType("DomainResource");
            model.Received(1).GetTypeForFhirType("Patient");
            model.Received(1).GetTypeForFhirType("Observation");

            Assert.True(_resourceTypeDictionary["Patient"].ContainsKey("resource-tag"));
            Assert.True(_resourceTypeDictionary["Patient"].ContainsKey("resource-tag-2"));
            Assert.True(_resourceTypeDictionary["Patient"].ContainsKey("patient-custom"));
            Assert.True(_resourceTypeDictionary["Observation"].ContainsKey("resource-tag"));
            Assert.True(_resourceTypeDictionary["Observation"].ContainsKey("resource-tag-2"));
            Assert.True(_resourceTypeDictionary["Observation"].ContainsKey("observation-custom"));
        }

        [Fact]
        public void GivenTwoModelInfoProviders_WhenBuilding_ThenBaseTypeLookupIsIsolatedPerProvider()
        {
            var standardProvider = Substitute.For<IModelInfoProvider>();
            standardProvider.Version.Returns(ModelInfoProvider.Instance.Version);
            standardProvider.GetResourceTypeNames().Returns(new[] { "Resource", "DomainResource", "Patient" });
            standardProvider.GetTypeForFhirType(Arg.Any<string>()).Returns(call => ModelInfoProvider.Instance.GetTypeForFhirType(call.Arg<string>()));
            standardProvider.GetFhirTypeNameForType(Arg.Any<Type>()).Returns(call => ModelInfoProvider.Instance.GetFhirTypeNameForType(call.Arg<Type>()));

            // Second provider resolves Patient directly to Resource (skipping DomainResource) to verify cache isolation.
            var alternateProvider = Substitute.For<IModelInfoProvider>();
            alternateProvider.Version.Returns(ModelInfoProvider.Instance.Version);
            alternateProvider.GetResourceTypeNames().Returns(new[] { "Resource", "DomainResource", "Patient" });
            alternateProvider.GetTypeForFhirType("Patient").Returns(typeof(Binary));
            alternateProvider.GetTypeForFhirType("DomainResource").Returns(ModelInfoProvider.Instance.GetTypeForFhirType("DomainResource"));
            alternateProvider.GetTypeForFhirType("Resource").Returns(ModelInfoProvider.Instance.GetTypeForFhirType("Resource"));
            alternateProvider.GetFhirTypeNameForType(Arg.Any<Type>()).Returns(call => ModelInfoProvider.Instance.GetFhirTypeNameForType(call.Arg<Type>()));

            SearchParameter domainParam = CreateSearchParameter("http://example.org/SearchParameter/domain-custom", "domain-custom", SearchParamType.Token, "DomainResource.language", KnownResourceTypes.DomainResource);
            SearchParameter resourceParam = CreateSearchParameter("http://example.org/SearchParameter/resource-custom", "resource-custom", SearchParamType.Token, "Resource.meta.tag", KnownResourceTypes.Resource);

            var inputs = new List<ITypedElement> { domainParam.ToTypedElement(), resourceParam.ToTypedElement() };

            SearchParameterDefinitionBuilder.Build(inputs, _uriDictionary, _resourceTypeDictionary, standardProvider, _searchParameterComparer, NullLogger.Instance);

            var alternateUriDictionary = new ConcurrentDictionary<string, SearchParameterInfo>();
            var alternateTypeDictionary = new ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>>();
            SearchParameterDefinitionBuilder.Build(inputs, alternateUriDictionary, alternateTypeDictionary, alternateProvider, _searchParameterComparer, NullLogger.Instance);

            standardProvider.Received(1).GetTypeForFhirType("Patient");
            alternateProvider.Received(1).GetTypeForFhirType("Patient");

            Assert.True(_resourceTypeDictionary["Patient"].ContainsKey("domain-custom"));
            Assert.True(_resourceTypeDictionary["Patient"].ContainsKey("resource-custom"));
            Assert.False(alternateTypeDictionary["Patient"].ContainsKey("domain-custom"));
            Assert.True(alternateTypeDictionary["Patient"].ContainsKey("resource-custom"));
        }

        [Fact]
        public void GivenCollidingResourceLevelSearchParameters_WhenBuildingMultipleDerivedTypes_ThenBaseTypesAreOnlyBuiltOncePerCall()
        {
            var model = Substitute.For<IModelInfoProvider>();
            model.Version.Returns(ModelInfoProvider.Instance.Version);
            model.GetResourceTypeNames().Returns(new[] { "Patient", "Observation", "Account", "Encounter" });
            model.GetTypeForFhirType(Arg.Any<string>()).Returns(call => ModelInfoProvider.Instance.GetTypeForFhirType(call.Arg<string>()));
            model.GetFhirTypeNameForType(Arg.Any<Type>()).Returns(call => ModelInfoProvider.Instance.GetFhirTypeNameForType(call.Arg<Type>()));

            int compareExpressionCalls = 0;
            var countingComparer = Substitute.For<ISearchParameterComparer<SearchParameterInfo>>();
            countingComparer.CompareExpression(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>())
                .Returns(call =>
                {
                    compareExpressionCalls++;
                    return _searchParameterComparer.CompareExpression(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<bool>(2));
                });

            SearchParameter resourceParam1 = CreateSearchParameter("http://example.org/SearchParameter/shared-tag-1", "shared-tag", SearchParamType.Token, "Resource.meta.tag", KnownResourceTypes.Resource);
            SearchParameter resourceParam2 = CreateSearchParameter("http://example.org/SearchParameter/shared-tag-2", "shared-tag", SearchParamType.Token, "Resource.meta.tag | Resource.meta.security", KnownResourceTypes.Resource);

            SearchParameterDefinitionBuilder.Build(
                new List<ITypedElement> { resourceParam1.ToTypedElement(), resourceParam2.ToTypedElement() },
                _uriDictionary,
                _resourceTypeDictionary,
                model,
                countingComparer,
                NullLogger.Instance);

            // Unmemoized, Resource and DomainResource are rebuilt once per derived type and this exceeds 12 calls.
            Assert.InRange(compareExpressionCalls, 1, 12);

            foreach (string derivedType in new[] { "Patient", "Observation", "Account", "Encounter" })
            {
                Assert.True(_resourceTypeDictionary[derivedType].TryGetValue("shared-tag", out ConcurrentQueue<string> urls));
                Assert.Equal(
                    new[]
                    {
                        "http://example.org/SearchParameter/shared-tag-2",
                        "http://example.org/SearchParameter/shared-tag-1",
                    },
                    urls.ToArray());
            }
        }

        [Theory]
        [MemberData(nameof(GetSearchParameterConflictsData))]
        public void GivenSearchParametersWithConflicts_WhenBuilt_ThenResourceTypeDictionaryShouldContainSuperSetSearchParameters(
            string resourceType,
            string code,
            SearchParameter[] searchParameters,
            string[] searchParametersShouldBeAdded)
        {
            var bundle = SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters(
                _validEntriesFile,
                ModelInfoProvider.Instance,
                $"{typeof(Definitions).Namespace}.DefinitionFiles",
                typeof(EmbeddedResourceManager).Assembly);
            SearchParameterDefinitionBuilder.Build(
                bundle.Entries.Select(e => e.Resource).ToList(),
                _uriDictionary,
                _resourceTypeDictionary,
                ModelInfoProvider.Instance,
                _searchParameterComparer,
                NullLogger.Instance);

            SearchParameterDefinitionBuilder.Build(
                searchParameters.Select(x => x.ToTypedElement()).ToList(),
                _uriDictionary,
                _resourceTypeDictionary,
                ModelInfoProvider.Instance,
                _searchParameterComparer,
                NullLogger.Instance);
            Assert.Equal(searchParametersShouldBeAdded.Length, _resourceTypeDictionary[resourceType][code].Count);

            var actualUrls = _resourceTypeDictionary[resourceType][code]
                .Select(url => _uriDictionary[url].Url.OriginalString)
                .ToArray();

            Assert.Equal(searchParametersShouldBeAdded, actualUrls);
        }

        [Theory]
        [MemberData(nameof(GetSearchParameterConflictsDataForReject))]
        public void GivenSearchParametersWithConflicts_WhenBuilt_ThenConflictingSearchParametersShouldBeRejected(
            string resourceType,
            string code,
            SearchParameter[] searchParameters,
            SearchParameter[] conflictingSearchParameters)
        {
            SearchParameterDefinitionBuilder.Build(
                searchParameters.Select(x => x.ToTypedElement()).ToList(),
                _uriDictionary,
                _resourceTypeDictionary,
                ModelInfoProvider.Instance,
                _searchParameterComparer,
                NullLogger.Instance);

            SearchParameterDefinitionBuilder.Build(
                conflictingSearchParameters.Select(x => x.ToTypedElement()).ToList(),
                _uriDictionary,
                _resourceTypeDictionary,
                ModelInfoProvider.Instance,
                _searchParameterComparer,
                NullLogger.Instance);
            Assert.Single(_resourceTypeDictionary[resourceType][code]);
            Assert.Collection(
                _resourceTypeDictionary[resourceType][code],
                x => string.Equals(searchParameters.First().Url, _uriDictionary[x].Url.OriginalString, StringComparison.OrdinalIgnoreCase));
        }

        private SearchParameter CreateSlotSearchParameter() => _jsonParser.Parse<SearchParameter>("""
            {
              "resourceType": "SearchParameter",
              "url": "http://example.org/SearchParameter/test-start",
              "name": "test-start",
              "code": "test-start",
              "status": "active",
              "base": ["Slot"],
              "type": "date",
              "expression": "Slot.start"
            }
            """);

        private static IModelInfoProvider CreateSlotModel()
        {
            var model = Substitute.For<IModelInfoProvider>();
            model.Version.Returns(ModelInfoProvider.Instance.Version);
            model.GetResourceTypeNames().Returns(new[] { "Slot" });
            model.GetTypeForFhirType("Slot").Returns(typeof(Slot));
            model.GetFhirTypeNameForType(Arg.Any<Type>()).Returns((string)null);
            model.IsKnownResource("Slot", false).Returns(true);
            return model;
        }

        private SearchParameterWrapper CreateWrapper(string expression)
        {
            SearchParameter resource = _jsonParser.Parse<SearchParameter>(
                $$"""
                {
                  "resourceType": "SearchParameter",
                  "url": "http://example.org/SearchParameter/test-start",
                  "name": "test-start",
                  "code": "test-start",
                  "status": "active",
                  "base": ["Slot"],
                  "type": "date",
                  "expression": "{{expression}}"
                }
                """);
            return new SearchParameterWrapper(resource.ToTypedElement());
        }

        private void BuildAndVerify(string filename, string expectedIssue)
        {
            var bundle = SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters(
                filename,
                ModelInfoProvider.Instance,
                $"{typeof(Definitions).Namespace}.DefinitionFiles",
                typeof(EmbeddedResourceManager).Assembly);

            InvalidDefinitionException ex = Assert.Throws<InvalidDefinitionException>(
                () => SearchParameterDefinitionBuilder.Build(bundle.Entries.Select(e => e.Resource).ToList(), _uriDictionary, _resourceTypeDictionary, ModelInfoProvider.Instance, _searchParameterComparer, NullLogger.Instance));

            Assert.Contains(ex.Issues, issue =>
                issue.Severity == IssueSeverity.Fatal.ToString() &&
                issue.Code == IssueType.Invalid.ToString() &&
                issue.Diagnostics.StartsWith(expectedIssue));
        }

        private void ValidateSearchParameters(
            IDictionary<string, ConcurrentQueue<string>> searchParametersDictionary,
            params (string, SearchParamType, string)[] expectedEntries)
        {
            Assert.Equal(expectedEntries.Length, searchParametersDictionary.Count);

            foreach ((string code, SearchParamType searchParameterType, string expression) in expectedEntries)
            {
                Assert.True(searchParametersDictionary.TryGetValue(code, out ConcurrentQueue<string> q));

                var searchParameter = q.Select(url => _uriDictionary[url]).FirstOrDefault();
                Assert.Equal(code, searchParameter?.Code);
                Assert.Equal(searchParameterType.ToValueSet(), searchParameter?.Type);
                Assert.Equal(expression, searchParameter?.Expression);
            }
        }

        public static IEnumerable<object[]> GetSearchParameterConflictsData()
        {
            var data = new[]
            {
                new object[]
                {
                    "Patient",
                    "us-core-race",
                    new SearchParameter[]
                    {
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race1",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race2",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp3",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race3",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp3 | Patient.exp4",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race4",
                        },
                    },
                    new string[]
                    {
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race4",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race3",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race2",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race1",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race",
                    },
                },
                new object[]
                {
                    "Patient",
                    "us-core-race",
                    new SearchParameter[]
                    {
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race2",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp3 | Patient.exp4",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race4",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp3",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race3",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race1",
                        },
                    },
                    new string[]
                    {
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race4",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race3",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race2",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race1",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race",
                    },
                },
                new object[]
                {
                    "Patient",
                    "us-core-race",
                    new SearchParameter[]
                    {
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race2",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp3 | Patient.exp4",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race4",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp3 | Patient.unknown",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race3",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race1",
                        },
                    },
                    new string[]
                    {
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race4",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race2",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race1",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race",
                    },
                },
                new object[]
                {
                    "Patient",
                    "us-core-race",
                    new SearchParameter[]
                    {
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp20",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race2",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp3 | Patient.exp4",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race4",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp3",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race3",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race1",
                        },
                    },
                    new string[]
                    {
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race2",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race1",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race",
                    },
                },
                new object[]
                {
                    "Patient",
                    "us-core-race",
                    new SearchParameter[]
                    {
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp1",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race1",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp2",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race2",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp3",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race3",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp4",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race4",
                        },
                    },
                    new string[]
                    {
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race",
                    },
                },
                new object[]
                {
                    "Patient",
                    "us-core-race",
                    new SearchParameter[]
                    {
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race1",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race2",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp3 | Patient.exp4",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race3",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Patient },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Patient },
#endif
                            Code = "us-core-race",
                            Expression = "Patient.exp | Patient.exp1 | Patient.exp2 | Patient.exp3 | Patient.exp4",
                            Name = "us-core-race",
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-race4",
                        },
                    },
                    new string[]
                    {
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race3",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race4",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race2",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race1",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-race",
                    },
                },
                new object[]
                {
                    "Practitioner",
                    "_id",
                    new SearchParameter[]
                    {
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Practitioner },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Practitioner },
#endif
                            Code = "_id",
                            Expression = "Practitioner.id",
                            Name = "USCorePractitionerId",
                            Type = SearchParamType.Token,
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-practitioner-id",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Practitioner },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Practitioner },
#endif
                            Code = "_id",
                            Expression = "Practitioner.id",
                            Name = "USCorePractitionerId",
                            Type = SearchParamType.Token,
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-practitioner-id1",
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.Practitioner },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.Practitioner },
#endif
                            Code = "_id",
                            Expression = "Practitioner.id",
                            Name = "USCorePractitionerId",
                            Type = SearchParamType.Token,
                            Url = "http://hl7.org/fhir/us/core/SearchParameter/us-core-practitioner-id2",
                        },
                    },
                    new string[]
                    {
                        "http://hl7.org/fhir/SearchParameter/Resource-id",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-practitioner-id",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-practitioner-id1",
                        "http://hl7.org/fhir/us/core/SearchParameter/us-core-practitioner-id2",
                    },
                },
            };

            foreach (var d in data)
            {
                yield return d;
            }
        }

        public static IEnumerable<object[]> GetSearchParameterConflictsDataForReject()
        {
            var data = new[]
            {
                new object[]
                {
                    // Conficts on type.
                    "DocumentReference",
                    "relationship",
                    new SearchParameter[]
                    {
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.DocumentReference },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.DocumentReference },
#endif
                            Code = "relationship",
                            Expression = "DocumentReference.relatesTo",
                            Name = "relationship",
                            Url = "http://hl7.org/fhir/SearchParameter/DocumentReference-relationship",
                            Type = SearchParamType.Composite,
                            Component = new List<SearchParameter.ComponentComponent>
                            {
                                new SearchParameter.ComponentComponent()
                                {
                                    Definition = CreateDefinition("http://hl7.org/fhir/SearchParameter/DocumentReference-relatesto"),
                                    Expression = "target",
                                },
                                new SearchParameter.ComponentComponent()
                                {
                                    Definition = CreateDefinition("http://hl7.org/fhir/SearchParameter/DocumentReference-relation"),
                                    Expression = "code",
                                },
                            },
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.DocumentReference },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.DocumentReference },
#endif
                            Code = "relatesto",
                            Expression = "DocumentReference.relatesTo.target",
                            Name = "relatesto",
                            Url = "http://hl7.org/fhir/SearchParameter/DocumentReference-relatesto",
                            Type = SearchParamType.Reference,
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.DocumentReference },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.DocumentReference },
#endif
                            Code = "relation",
                            Expression = "DocumentReference.relatesTo.code",
                            Name = "relation",
                            Url = "http://hl7.org/fhir/SearchParameter/DocumentReference-relation",
                            Type = SearchParamType.Token,
                        },
                    },
                    new SearchParameter[]
                    {
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.DocumentReference },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.DocumentReference },
#endif
                            Code = "relationship",
                            Expression = "DocumentReference.relatesTo",
                            Name = "relationship",
                            Url = "http://hl7.org/fhir/SearchParameter/DocumentReference-relationship0",
                            Type = SearchParamType.Token,
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.DocumentReference },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.DocumentReference },
#endif
                            Code = "relationship",
                            Expression = "DocumentReference.relatesTo",
                            Name = "relationship",
                            Url = "http://hl7.org/fhir/SearchParameter/DocumentReference-relationship1",
                        },
                    },
                },
                new object[]
                {
                    // Conficts on components.
                    "DocumentReference",
                    "relationship",
                    new SearchParameter[]
                    {
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.DocumentReference },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.DocumentReference },
#endif
                            Code = "relationship",
                            Expression = "DocumentReference.relatesTo",
                            Name = "relationship",
                            Url = "http://hl7.org/fhir/SearchParameter/DocumentReference-relationship",
                            Type = SearchParamType.Composite,
                            Component = new List<SearchParameter.ComponentComponent>
                            {
                                new SearchParameter.ComponentComponent()
                                {
                                    Definition = CreateDefinition("http://hl7.org/fhir/SearchParameter/DocumentReference-relatesto"),
                                    Expression = "target",
                                },
                                new SearchParameter.ComponentComponent()
                                {
                                    Definition = CreateDefinition("http://hl7.org/fhir/SearchParameter/DocumentReference-relation"),
                                    Expression = "code",
                                },
                            },
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.DocumentReference },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.DocumentReference },
#endif
                            Code = "relatesto",
                            Expression = "DocumentReference.relatesTo.target",
                            Name = "relatesto",
                            Url = "http://hl7.org/fhir/SearchParameter/DocumentReference-relatesto",
                            Type = SearchParamType.Reference,
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.DocumentReference },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.DocumentReference },
#endif
                            Code = "relation",
                            Expression = "DocumentReference.relatesTo.code",
                            Name = "relation",
                            Url = "http://hl7.org/fhir/SearchParameter/DocumentReference-relation",
                            Type = SearchParamType.Token,
                        },
                    },
                    new SearchParameter[]
                    {
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.DocumentReference },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.DocumentReference },
#endif
                            Code = "relationship",
                            Expression = "DocumentReference.relatesTo",
                            Name = "relationship",
                            Url = "http://hl7.org/fhir/SearchParameter/DocumentReference-relationship0",
                            Type = SearchParamType.Composite,
                            Component = new List<SearchParameter.ComponentComponent>
                            {
                                new SearchParameter.ComponentComponent()
                                {
                                    Definition = CreateDefinition("http://hl7.org/fhir/SearchParameter/DocumentReference-relatesto"),
                                    Expression = "target",
                                },
                                new SearchParameter.ComponentComponent()
                                {
                                    Definition = CreateDefinition("http://hl7.org/fhir/SearchParameter/DocumentReference-relation"),
                                    Expression = "relation",
                                },
                            },
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.DocumentReference },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.DocumentReference },
#endif
                            Code = "relationship",
                            Expression = "DocumentReference.relatesTo",
                            Name = "relationship",
                            Url = "http://hl7.org/fhir/SearchParameter/DocumentReference-relationship2",
                            Type = SearchParamType.Composite,
                            Component = new List<SearchParameter.ComponentComponent>
                            {
                                new SearchParameter.ComponentComponent()
                                {
                                    Definition = CreateDefinition("http://hl7.org/fhir/SearchParameter/DocumentReference-relatesto"),
                                    Expression = "target",
                                },
                                new SearchParameter.ComponentComponent()
                                {
                                    Definition = CreateDefinition("http://hl7.org/fhir/SearchParameter/DocumentReference-relation"),
                                    Expression = "code",
                                },
                                new SearchParameter.ComponentComponent()
                                {
                                    Definition = CreateDefinition("http://hl7.org/fhir/SearchParameter/DocumentReference-relatesto"),
                                    Expression = "target",
                                },
                            },
                        },
                        new SearchParameter()
                        {
#if R4 || R4B || Stu3
                            Base = new List<ResourceType?> { ResourceType.DocumentReference },
#else
                            Base = new List<VersionIndependentResourceTypesAll?> { VersionIndependentResourceTypesAll.DocumentReference },
#endif
                            Code = "relationship",
                            Expression = "DocumentReference.relatesTo",
                            Name = "relationship",
                            Url = "http://hl7.org/fhir/SearchParameter/DocumentReference-relationship3",
                            Type = SearchParamType.Composite,
                            Component = new List<SearchParameter.ComponentComponent>
                            {
                                new SearchParameter.ComponentComponent()
                                {
                                    Definition = CreateDefinition("http://hl7.org/fhir/SearchParameter/DocumentReference-relatesto"),
                                    Expression = "target",
                                },
                            },
                        },
                    },
                },
            };

            foreach (var d in data)
            {
                yield return d;
            }
        }

        private static SearchParameter CreateSearchParameter(string url, string code, SearchParamType type, string expression, string baseType)
        {
            return new SearchParameter
            {
                Url = url,
                Code = code,
                Name = code,
                Type = type,
                Expression = expression,
#if R4 || R4B || Stu3
                Base = new List<ResourceType?> { Enum.Parse<ResourceType>(baseType) },
#else
                Base = new List<VersionIndependentResourceTypesAll?> { Enum.Parse<VersionIndependentResourceTypesAll>(baseType) },
#endif
            };
        }

#if Stu3
        private static ResourceReference CreateDefinition(string reference)
        {
            return new ResourceReference(reference);
        }
#else
        private static string CreateDefinition(string reference)
        {
            return reference;
        }
#endif
    }
}
