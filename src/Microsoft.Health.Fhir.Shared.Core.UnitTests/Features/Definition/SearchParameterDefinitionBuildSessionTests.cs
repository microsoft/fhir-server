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

            // Passes validation (non-empty expression), then collides on the same code during bucket merging and fails expression parsing.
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
        public void GivenAnAbortedApply_WhenPublished_ThenOldProfileAndComponentReferencesAreUnchanged()
        {
            var profile = CustomSearchParameterWithCode("old-profile", "_profile", ["Resource"], "Resource.meta.profile");
            var first = CustomSearchParameter("first", ["Patient"], "Patient.id");
            var second = CustomSearchParameter("second", ["Patient"], "Patient.identifier");
            var original = CustomCompositeSearchParameter("composite", "Patient", "first");
            Build(_urlLookup, _typeLookup, [profile, first, second, original]);

            var profileInfo = _urlLookup[Url("old-profile")];
            profileInfo.Type = Microsoft.Health.Fhir.ValueSets.SearchParamType.Reference;
            var originalComponent = _urlLookup[Url("composite")].Component.Single();
            var oldQueue = _typeLookup["Patient"]["first"];
            var replacement = CustomCompositeSearchParameter("composite", "Patient", "second");
            var collision = CustomSearchParameterWithCode("bad-collision", "first", ["Patient"], "Patient.id..(");

            var session = CreateSession();
            Assert.Throws<FormatException>(() => session.Apply([profile, replacement, collision], isSystemDefined: true));
            session.Publish();

            Assert.Equal(Microsoft.Health.Fhir.ValueSets.SearchParamType.Reference, profileInfo.Type);
            Assert.False(profileInfo.IsSystemDefined);
            Assert.Same(_urlLookup[Url("first")], originalComponent.ResolvedSearchParameter);
            Assert.Same(oldQueue, _typeLookup["Patient"]["first"]);
            Assert.False(_urlLookup.ContainsKey(Url("bad-collision")));
        }

        [Fact]
        public void GivenAnExistingReferenceProfile_WhenOnlyAnotherProfileIsBuilt_ThenTheOldTypeStillParticipatesInTheMerge()
        {
            var oldProfile = CustomSearchParameterWithCode("old-profile", "_profile", ["Patient"], "Patient.meta.profile");
            Build(_urlLookup, _typeLookup, [oldProfile]);
            var published = _urlLookup[Url("old-profile")];
            published.Type = Microsoft.Health.Fhir.ValueSets.SearchParamType.Reference;
            var newProfile = ToTypedElement($"{{\"resourceType\":\"SearchParameter\",\"url\":\"{Url("new-profile")}\",\"name\":\"NewProfile\",\"status\":\"active\",\"code\":\"_profile\",\"base\":[\"Patient\"],\"type\":\"uri\",\"expression\":\"Patient.meta.profile\"}}");

            Build(_urlLookup, _typeLookup, [newProfile]);

            Assert.Equal(Microsoft.Health.Fhir.ValueSets.SearchParamType.Reference, published.Type);
            Assert.Equal(new[] { Url("old-profile") }, _typeLookup["Patient"]["_profile"]);

            Build(_urlLookup, _typeLookup, [oldProfile, newProfile]);

            Assert.Equal(Microsoft.Health.Fhir.ValueSets.SearchParamType.Uri, published.Type);
            Assert.Equal(new[] { Url("old-profile"), Url("new-profile") }, _typeLookup["Patient"]["_profile"]);
        }

        [Fact]
        public void GivenMixedSuccessfulAndFailedApplies_WhenPublished_ThenOnlySuccessfulApplyDeferredMutationsTakeEffect()
        {
            var profile = CustomSearchParameterWithCode("old-profile", "_profile", ["Resource"], "Resource.meta.profile");
            var first = CustomSearchParameter("first", ["Patient"], "Patient.id");
            var second = CustomSearchParameter("second", ["Patient"], "Patient.identifier");
            var original = CustomCompositeSearchParameter("composite", "Patient", "first");
            Build(_urlLookup, _typeLookup, [profile, first, second, original]);

            var profileInfo = _urlLookup[Url("old-profile")];
            profileInfo.Type = Microsoft.Health.Fhir.ValueSets.SearchParamType.Reference;
            var originalComponent = _urlLookup[Url("composite")].Component.Single();

            var validCustom = CustomSearchParameter("valid-custom", ["Patient"], "Patient.name");
            var replacement = CustomCompositeSearchParameter("composite", "Patient", "second");
            var badCollision = CustomSearchParameterWithCode("bad-collision", "first", ["Patient"], "Patient.id..(");

            var session = CreateSession();
            session.Apply([validCustom], isSystemDefined: false);
            Assert.Throws<FormatException>(() => session.Apply([profile, replacement, badCollision], isSystemDefined: true));
            session.Publish();

            Assert.True(_urlLookup.ContainsKey(Url("valid-custom")));
            Assert.Equal(new[] { Url("valid-custom") }, _typeLookup["Patient"]["valid-custom"]);
            Assert.Equal(Microsoft.Health.Fhir.ValueSets.SearchParamType.Reference, profileInfo.Type);
            Assert.False(profileInfo.IsSystemDefined);
            Assert.Same(_urlLookup[Url("first")], originalComponent.ResolvedSearchParameter);
            Assert.False(_urlLookup.ContainsKey(Url("bad-collision")));
        }

        [Fact]
        public void GivenMissingUrl_WhenApplyThrows_ThenInvalidDefinitionUriIsReported()
        {
            ITypedElement missingUrl = ToTypedElement("{\"resourceType\":\"SearchParameter\",\"name\":\"no-url\",\"status\":\"active\",\"code\":\"no-url\",\"base\":[\"Patient\"],\"type\":\"token\",\"expression\":\"Patient.id\"}");

            var session = CreateSession();
            var ex = Assert.Throws<InvalidDefinitionException>(() => session.Apply([missingUrl]));

            Assert.Contains(ex.Issues, issue => issue.Diagnostics.Contains("url is invalid", StringComparison.Ordinal));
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
        public void GivenManyEqualPriorityUrls_WhenAnUnrelatedDefinitionIsApplied_ThenQueueOrderMatchesTheLegacyRebuild()
        {
            var tied = Enumerable.Range(0, 20)
                .Select(i => CustomSearchParameterWithCode($"tie-{i}", "shared", ["Patient"], "Patient.id")).ToArray();
            var session = CreateSession();
            session.Apply(tied);
            session.Apply([CustomSearchParameter("elsewhere", ["Observation"], "Observation.id")]);
            session.Publish();

            // Captured from the pre-optimization builder: a second visit sorts the tied queue again.
            int[] legacyOrder = [0, 6, 5, 8, 7, 1, 2, 3, 4, 13, 16, 15, 17, 9, 10, 11, 12, 14, 18, 19];
            Assert.Equal(legacyOrder.Select(i => Url($"tie-{i}")), _typeLookup["Patient"]["shared"]);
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

        [Fact]
        public void GivenAConcreteTypeSearchParameter_WhenBuilt_ThenUnrelatedResourceTypesAreNotRebuilt()
        {
            BuildSpec(_urlLookup, _typeLookup);
            ConcurrentDictionary<string, ConcurrentQueue<string>> observation = _typeLookup["Observation"];
            var observationQueues = observation.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

            Build(_urlLookup, _typeLookup, [CustomSearchParameter("custom-code", ["Patient"], "Patient.id")]);

            Assert.Same(observation, _typeLookup["Observation"]);
            Assert.Equal(observationQueues.Count, _typeLookup["Observation"].Count);
            Assert.All(observationQueues, kvp => Assert.Same(kvp.Value, _typeLookup["Observation"][kvp.Key]));
            Assert.Contains("custom-code", _typeLookup["Patient"].Keys);
        }

        [Fact]
        public void GivenMultiEntryBucketHeadDeleted_WhenSubsequentUnrelatedBuildRuns_ThenPreviouslyRejectedInheritedCandidateIsRetried()
        {
            ITypedElement head = CustomSearchParameterWithCode("head", "shared-code", ["Patient"], "Patient.id | Patient.meta");
            ITypedElement tail = CustomSearchParameterWithCode("tail", "shared-code", ["Patient"], "Patient.id");
            ITypedElement ancestor = CustomSearchParameterWithCode("ancestor", "shared-code", ["Resource"], "Patient.id | Patient.language");
            ITypedElement unrelated = CustomSearchParameter("unrelated", ["Observation"], "Observation.id");

            BuildSpec(_urlLookup, _typeLookup);
            Build(_urlLookup, _typeLookup, [head, tail]);
            Build(_urlLookup, _typeLookup, [ancestor]);

            // Ancestor was blocked at Patient while head led the bucket.
            Assert.Equal([Url("head"), Url("tail")], _typeLookup["Patient"]["shared-code"]);

            // Simulate DeleteSearchParameter(head): remove head from bucket and UrlLookup, leaving singleton [tail].
            _typeLookup["Patient"]["shared-code"] = new ConcurrentQueue<string>([Url("tail")]);
            _urlLookup.TryRemove(Url("head"), out _);

            // An unrelated build must still replay shared-code and inherit ancestor now that head is gone.
            Build(_urlLookup, _typeLookup, [unrelated]);

            var rebuilt = CreateLookups();
            List<ITypedElement> all = SpecSearchParameters();
            all.Add(tail);
            all.Add(ancestor);
            all.Add(unrelated);
            Build(rebuilt.UrlLookup, rebuilt.TypeLookup, all, isSystemDefined: true);

            Assert.Equal([Url("ancestor"), Url("tail")], _typeLookup["Patient"]["shared-code"]);
            AssertSameLookups(rebuilt.UrlLookup, rebuilt.TypeLookup, compareSystemDefined: false);
        }

        [Fact]
        public void GivenUriEqualUrlsWithDifferentCodes_WhenBuilt_ThenBothSearchParametersAreRegistered()
        {
            const string urlOne = "http://example.org/fhir/SearchParameter/shared#one";
            const string urlTwo = "http://example.org/fhir/SearchParameter/shared#two";

            ITypedElement first = ToTypedElement(
                $"{{\"resourceType\":\"SearchParameter\",\"id\":\"one\",\"url\":\"{urlOne}\",\"name\":\"one\",\"status\":\"active\",\"description\":\"d\",\"code\":\"code-one\",\"base\":[\"Patient\"],\"type\":\"token\",\"expression\":\"Patient.id\"}}");
            ITypedElement second = ToTypedElement(
                $"{{\"resourceType\":\"SearchParameter\",\"id\":\"two\",\"url\":\"{urlTwo}\",\"name\":\"two\",\"status\":\"active\",\"description\":\"d\",\"code\":\"code-two\",\"base\":[\"Patient\"],\"type\":\"token\",\"expression\":\"Patient.id\"}}");

            Build(_urlLookup, _typeLookup, [first, second]);

            Assert.Equal([urlOne], _typeLookup["Patient"]["code-one"]);
            Assert.Equal([urlTwo], _typeLookup["Patient"]["code-two"]);
        }

        [Fact]
        public void GivenTheSpecSearchParameters_WhenBuiltAgain_ThenNoResourceTypeIsRebuilt()
        {
            BuildSpec(_urlLookup, _typeLookup);
            var before = _typeLookup.ToDictionary(
                t => t.Key,
                t => (Dictionary: t.Value, Queues: t.Value.ToDictionary(b => b.Key, b => b.Value)));

            BuildSpec(_urlLookup, _typeLookup);

            Assert.All(before, t =>
            {
                Assert.Same(t.Value.Dictionary, _typeLookup[t.Key]);
                Assert.Equal(t.Value.Queues.Count, _typeLookup[t.Key].Count);
                Assert.All(t.Value.Queues, b => Assert.Same(b.Value, _typeLookup[t.Key][b.Key]));
            });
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
