// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Hl7.Fhir.ElementModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Shared.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Definition
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class SearchParameterDefinitionBuildSessionTests
    {
        private static readonly string[] ExcludedResourceCodes = { "_text", "_content", "_query", "_list", "_has", "_filter" };

        private readonly ConcurrentDictionary<string, SearchParameterInfo> _urlLookup = new();
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> _typeLookup = new();
        private readonly ISearchParameterComparer<SearchParameterInfo> _comparer =
            new SearchParameterComparer(Substitute.For<ILogger<ISearchParameterComparer<SearchParameterInfo>>>());

        [Fact]
        public void GivenInterleavedValidAndInvalidApplies_WhenPublished_ThenOnlyValidSearchParametersArePublished()
        {
            var expected = CreateLookups();
            BuildSpec(expected.UrlLookup, expected.TypeLookup);
            BuildSpec(_urlLookup, _typeLookup);
            ITypedElement identifier = CustomSearchParameter("identifier-copy", new[] { "Patient" }, "Patient.identifier");
            ITypedElement gender = CustomSearchParameter("gender-copy", new[] { "DomainResource" }, "DomainResource.text.status");
            ITypedElement composite = CustomCompositeSearchParameter("composite", "Patient", "identifier-copy", "gender-copy");
            ITypedElement missingComponent = CustomCompositeSearchParameter("broken-composite", "Patient", "identifier-copy", "missing");
            ITypedElement missingExpression = CustomSearchParameter("no-expression", new[] { "Patient" }, expression: null);

            SearchParameterDefinitionBuildSession session = CreateSession();
            session.Apply(new[] { identifier });
            Assert.Throws<InvalidDefinitionException>(() => session.Apply(new[] { missingComponent }));
            session.Apply(new[] { gender });
            Assert.Throws<InvalidDefinitionException>(() => session.Apply(new[] { missingExpression }));
            session.Apply(new[] { composite });

            Assert.False(_urlLookup.ContainsKey(Url("identifier-copy")));
            Assert.DoesNotContain("composite", _typeLookup["Patient"].Keys);

            session.Publish();
            foreach (ITypedElement searchParameter in new[] { identifier, gender, composite })
            {
                Build(expected.UrlLookup, expected.TypeLookup, new[] { searchParameter });
            }

            Assert.False(_urlLookup.ContainsKey(Url("broken-composite")));
            Assert.False(_urlLookup.ContainsKey(Url("no-expression")));
            Assert.Equal(
                new[] { Url("identifier-copy"), Url("gender-copy") },
                _urlLookup[Url("composite")].Component.Select(c => c.ResolvedSearchParameter.Url.OriginalString));
            AssertSameLookups(expected.UrlLookup, expected.TypeLookup);
        }

        [Theory]
        [InlineData("Patient")]
        [InlineData("DomainResource")]
        [InlineData("Resource")]
        public void GivenACustomSearchParameter_WhenBuiltIncrementally_ThenLookupsMatchAFullRebuild(string baseType)
        {
            ITypedElement custom = CustomSearchParameter("custom-code", new[] { baseType }, $"{baseType}.id");
            BuildSpec(_urlLookup, _typeLookup);
            Build(_urlLookup, _typeLookup, new[] { custom });

            var rebuilt = CreateLookups();
            List<ITypedElement> all = SpecSearchParameters();
            all.Add(custom);
            Build(rebuilt.UrlLookup, rebuilt.TypeLookup, all, isSystemDefined: true);

            AssertSameLookups(rebuilt.UrlLookup, rebuilt.TypeLookup, compareSystemDefined: false);
            Assert.Equal(baseType == "Resource", _typeLookup["Bundle"].ContainsKey("custom-code"));
            Assert.Equal(baseType != "Patient", _typeLookup["Observation"].ContainsKey("custom-code"));
            Assert.Equal(new[] { Url("custom-code") }, _typeLookup["Patient"]["custom-code"]);
        }

        [Fact]
        public void GivenTheSpecSearchParameters_WhenBuilt_ThenExcludedEntriesAreSkippedAndTypeIsTheStaticDefinition()
        {
            BuildSpec(_urlLookup, _typeLookup);

            foreach (string type in new[] { "Resource", "DomainResource", "Patient", "Bundle" })
            {
                Assert.Empty(_typeLookup[type].Keys.Intersect(ExcludedResourceCodes));
            }

            string typeUrl = SearchParameterInfo.ResourceTypeSearchParameter.Url.OriginalString;
            Assert.Same(SearchParameterInfo.ResourceTypeSearchParameter, _urlLookup[typeUrl]);
            Assert.True(_urlLookup[typeUrl].IsSystemDefined);
            Assert.All(
                ModelInfoProvider.Instance.GetResourceTypeNames().Concat(new[] { "Resource", "DomainResource" }),
                type => Assert.Equal(new[] { typeUrl }, _typeLookup[type]["_type"]));
        }

        [Fact]
        public void GivenAConcreteTypeSearchParameter_WhenBuilt_ThenUnrelatedResourceTypesKeepTheirPublishedBuckets()
        {
            BuildSpec(_urlLookup, _typeLookup);
            ConcurrentDictionary<string, ConcurrentQueue<string>> observation = _typeLookup["Observation"];
            ConcurrentQueue<string> observationType = observation["_type"];
            ConcurrentQueue<string> patientType = _typeLookup["Patient"]["_type"];

            Build(_urlLookup, _typeLookup, new[] { CustomSearchParameter("custom-code", new[] { "Patient" }, "Patient.id") });

            Assert.Same(observation, _typeLookup["Observation"]);
            Assert.Same(observationType, observation["_type"]);
            Assert.Same(patientType, _typeLookup["Patient"]["_type"]);
            Assert.Contains("custom-code", _typeLookup["Patient"].Keys);
        }

        [Fact]
        public void GivenADeletedSearchParameterLeavingEmptyQueues_WhenReAdded_ThenLookupsMatchTheOriginal()
        {
            ITypedElement custom = CustomSearchParameter("custom-code", new[] { "DomainResource" }, "DomainResource.id");
            var expected = CreateLookups();
            BuildSpec(expected.UrlLookup, expected.TypeLookup);
            Build(expected.UrlLookup, expected.TypeLookup, new[] { custom });
            BuildSpec(_urlLookup, _typeLookup);
            Build(_urlLookup, _typeLookup, new[] { custom });

            // Mirror SearchParameterDefinitionManager.DeleteSearchParameter, which leaves an empty ConcurrentQueue in TypeLookup.
            _urlLookup.TryRemove(Url("custom-code"), out _);
            foreach (ConcurrentDictionary<string, ConcurrentQueue<string>> buckets in _typeLookup.Values)
            {
                if (buckets.TryGetValue("custom-code", out ConcurrentQueue<string> existing))
                {
                    buckets.TryUpdate("custom-code", new ConcurrentQueue<string>(), existing);
                }
            }

            Build(_urlLookup, _typeLookup, new[] { custom });

            AssertSameLookups(expected.UrlLookup, expected.TypeLookup);
        }

        [Fact]
        public void GivenFailedApplyTouchingExistingParameters_WhenApplyThrows_ThenExistingParametersAreNotMutated()
        {
            BuildSpec(_urlLookup, _typeLookup);
            ITypedElement custom = CustomSearchParameter("custom-immutable", new[] { "Patient" }, "Patient.id");
            Build(_urlLookup, _typeLookup, new[] { custom }, isSystemDefined: false);
            SearchParameterInfo existingCustom = _urlLookup[Url("custom-immutable")];
            Assert.False(existingCustom.IsSystemDefined);

            ITypedElement missingExpression = CustomSearchParameter("broken-param", new[] { "Patient" }, expression: null);

            SearchParameterDefinitionBuildSession session = CreateSession();
            Assert.Throws<InvalidDefinitionException>(() => session.Apply(new[] { custom, missingExpression }, isSystemDefined: true));

            Assert.False(existingCustom.IsSystemDefined);
            Assert.False(_urlLookup.ContainsKey(Url("broken-param")));
        }

        [Fact]
        public void GivenPropagationFailureTouchingExistingParameters_WhenApplyThrows_ThenExistingParametersAreNotMutated()
        {
            BuildSpec(_urlLookup, _typeLookup);
            ITypedElement custom = CustomSearchParameter("custom-immutable", new[] { "Patient" }, "Patient.id");
            Build(_urlLookup, _typeLookup, new[] { custom }, isSystemDefined: false);
            SearchParameterInfo existingCustom = _urlLookup[Url("custom-immutable")];
            Assert.False(existingCustom.IsSystemDefined);

            // Passes validation (non-empty expression), then collides on the same code during Propagation and fails expression parsing.
            ITypedElement collidingMalformed = CustomSearchParameterWithCode("custom-malformed", "custom-immutable", new[] { "Patient" }, "Patient.id..(");

            SearchParameterDefinitionBuildSession session = CreateSession();
            Assert.Throws<FormatException>(() => session.Apply(new[] { custom, collidingMalformed }, isSystemDefined: true));

            Assert.False(existingCustom.IsSystemDefined);
            Assert.False(_urlLookup.ContainsKey(Url("custom-malformed")));

            // Publishing the session after a failed Apply must also leave existing definitions untouched.
            session.Publish();
            Assert.False(existingCustom.IsSystemDefined);
            Assert.False(_urlLookup.ContainsKey(Url("custom-malformed")));
        }

        [Fact]
        public void GivenInheritedCodeCollisionAcrossHierarchy_WhenBuiltIncrementally_ThenLookupsMatchAFullRebuild()
        {
            // Declare overlapping search parameters with the same code across Resource, DomainResource, and Patient
            // so inheritance propagation resolves collisions across multiple levels.
            ITypedElement resourceParam = CustomSearchParameterWithCode("collision-resource", "shared-code", new[] { "Resource" }, "Resource.id");
            ITypedElement domainParam = CustomSearchParameterWithCode("collision-domain", "shared-code", new[] { "DomainResource" }, "DomainResource.id");
            ITypedElement patientParam = CustomSearchParameterWithCode("collision-patient", "shared-code", new[] { "Patient" }, "Patient.id");

            BuildSpec(_urlLookup, _typeLookup);
            Build(_urlLookup, _typeLookup, new[] { resourceParam });
            Build(_urlLookup, _typeLookup, new[] { domainParam, patientParam });

            var rebuilt = CreateLookups();
            List<ITypedElement> all = SpecSearchParameters();
            all.Add(resourceParam);
            all.Add(domainParam);
            all.Add(patientParam);
            Build(rebuilt.UrlLookup, rebuilt.TypeLookup, all, isSystemDefined: true);

            AssertSameLookups(rebuilt.UrlLookup, rebuilt.TypeLookup, compareSystemDefined: false);
        }

        [Fact]
        public void GivenASessionWithNothingApplied_WhenPublished_ThenLookupsAreUnchanged()
        {
            BuildSpec(_urlLookup, _typeLookup);
            var before = _typeLookup.ToDictionary(t => t.Key, t => t.Value.ToDictionary(b => b.Key, b => b.Value));
            int urlCount = _urlLookup.Count;

            CreateSession().Publish();

            Assert.Equal(urlCount, _urlLookup.Count);
            Assert.All(before, t => Assert.All(t.Value, b => Assert.Same(b.Value, _typeLookup[t.Key][b.Key])));
        }

        private static (ConcurrentDictionary<string, SearchParameterInfo> UrlLookup, ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> TypeLookup) CreateLookups()
            => (new ConcurrentDictionary<string, SearchParameterInfo>(), new ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>>());

        private static List<ITypedElement> SpecSearchParameters()
        {
            var searchParameters = new List<ITypedElement>();
            foreach (string file in new[] { "search-parameters.json", "ms-search-parameters.json" })
            {
                searchParameters.AddRange(SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters(file, ModelInfoProvider.Instance).Entries.Select(e => e.Resource));
            }

            return searchParameters;
        }

        private static string Url(string id) => $"http://example.org/fhir/SearchParameter/{id}";

        private static ITypedElement CustomSearchParameter(string id, string[] baseTypes, string expression)
            => CustomSearchParameterWithCode(id, id, baseTypes, expression);

        private static ITypedElement CustomSearchParameterWithCode(string id, string code, string[] baseTypes, string expression)
        {
            string expressionJson = expression == null ? string.Empty : $",\"expression\":\"{expression}\"";
            return ToTypedElement(
                $"{{\"resourceType\":\"SearchParameter\",\"id\":\"{id}\",\"url\":\"{Url(id)}\",\"name\":\"{id}\",\"status\":\"active\",\"description\":\"d\"," +
                $"\"code\":\"{code}\",\"base\":[{string.Join(",", baseTypes.Select(b => $"\"{b}\""))}],\"type\":\"token\"{expressionJson}}}");
        }

        private static ITypedElement CustomCompositeSearchParameter(string id, string baseType, params string[] componentIds)
        {
            IEnumerable<string> components = componentIds.Select(c =>
            {
                string definition = ModelInfoProvider.Instance.Version == FhirSpecification.Stu3 ? $"{{\"reference\":\"{Url(c)}\"}}" : $"\"{Url(c)}\"";
                return $"{{\"definition\":{definition},\"expression\":\"id\"}}";
            });

            return ToTypedElement(
                $"{{\"resourceType\":\"SearchParameter\",\"id\":\"{id}\",\"url\":\"{Url(id)}\",\"name\":\"{id}\",\"status\":\"active\",\"description\":\"d\"," +
                $"\"code\":\"{id}\",\"base\":[\"{baseType}\"],\"type\":\"composite\",\"expression\":\"{baseType}\",\"component\":[{string.Join(",", components)}]}}");
        }

        private static ITypedElement ToTypedElement(string json)
            => new RawResource(json, FhirResourceFormat.Json, isMetaSet: false).ToITypedElement(ModelInfoProvider.Instance);

        private void BuildSpec(
            ConcurrentDictionary<string, SearchParameterInfo> urlLookup,
            ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> typeLookup)
            => Build(urlLookup, typeLookup, SpecSearchParameters(), isSystemDefined: true);

        private void Build(
            ConcurrentDictionary<string, SearchParameterInfo> urlLookup,
            ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> typeLookup,
            IReadOnlyCollection<ITypedElement> searchParameters,
            bool isSystemDefined = false)
            => SearchParameterDefinitionBuilder.Build(searchParameters, urlLookup, typeLookup, ModelInfoProvider.Instance, _comparer, NullLogger.Instance, isSystemDefined);

        private SearchParameterDefinitionBuildSession CreateSession()
            => SearchParameterDefinitionBuilder.CreateSession(_urlLookup, _typeLookup, ModelInfoProvider.Instance, _comparer, NullLogger.Instance);

        private void AssertSameLookups(
            ConcurrentDictionary<string, SearchParameterInfo> expectedUrlLookup,
            ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> expectedTypeLookup,
            bool compareSystemDefined = true)
        {
            Assert.Equal(expectedUrlLookup.Keys.OrderBy(k => k, StringComparer.Ordinal), _urlLookup.Keys.OrderBy(k => k, StringComparer.Ordinal));
            if (compareSystemDefined)
            {
                Assert.All(expectedUrlLookup, e => Assert.Equal(e.Value.IsSystemDefined, _urlLookup[e.Key].IsSystemDefined));
            }

            Assert.Equal(expectedTypeLookup.Keys.OrderBy(k => k, StringComparer.Ordinal), _typeLookup.Keys.OrderBy(k => k, StringComparer.Ordinal));
            foreach (KeyValuePair<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> type in expectedTypeLookup)
            {
                Assert.Equal(type.Value.Keys.OrderBy(k => k, StringComparer.Ordinal), _typeLookup[type.Key].Keys.OrderBy(k => k, StringComparer.Ordinal));
                Assert.All(type.Value, bucket => Assert.Equal(bucket.Value, _typeLookup[type.Key][bucket.Key]));
            }
        }
    }
}
