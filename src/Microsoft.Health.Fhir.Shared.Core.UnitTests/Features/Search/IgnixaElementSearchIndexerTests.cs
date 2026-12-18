// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ignixa.Abstractions;
using Ignixa.Serialization;
using Ignixa.Serialization.SourceNodes;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Ignixa;
using Microsoft.Health.Fhir.Ignixa.Features.Search;
using Microsoft.Health.Fhir.Ignixa.Features.Search.Converters;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using SearchParamType = Microsoft.Health.Fhir.ValueSets.SearchParamType;

namespace Microsoft.Health.Fhir.Shared.Core.UnitTests.Features.Search
{
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Import)]
    [Trait(Traits.Category, Categories.Search)]
    public class IgnixaElementSearchIndexerTests
    {
        private readonly IgnixaSchemaContext _schemaContext;
        private readonly IReferenceSearchValueParser _referenceParser;
        private readonly CodeSystemResolver _codeSystemResolver;
        private readonly IgnixaElementToSearchValueConverterManager _converterManager;
        private readonly IgnixaLightweightReferenceResolver _referenceResolver;

        public IgnixaElementSearchIndexerTests()
        {
            var modelInfoProvider = new VersionSpecificModelInfoProvider();
            ModelInfoProvider.SetProvider(modelInfoProvider);
            _schemaContext = new IgnixaSchemaContext(modelInfoProvider);

            var requestContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            requestContextAccessor.RequestContext.BaseUri.Returns(new Uri("https://unittest/"));
            var instanceConfig = Substitute.For<IFhirServerInstanceConfiguration>();
            instanceConfig.BaseUri.Returns(new Uri("https://unittest/"));
            _referenceParser = new ReferenceSearchValueParser(requestContextAccessor, instanceConfig, ResourceIdPolicy.Standard);

            _codeSystemResolver = new CodeSystemResolver(modelInfoProvider);
            _codeSystemResolver.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

            _converterManager = new IgnixaElementToSearchValueConverterManager(
                _codeSystemResolver,
                _referenceParser,
                modelInfoProvider);
            _referenceResolver = new IgnixaLightweightReferenceResolver(_referenceParser, _schemaContext);
        }

        [Theory]
        [InlineData("Observation.code.empty() | Patient.birthDate.empty()", "true")]
        [InlineData("Observation.code.exists() | Patient.active", "false")]
        [InlineData("Observation.code.hasValue() | Patient.active", "false")]
        public void GivenUnionBranchWithNonStrictFunction_WhenExtract_ThenBranchIsNotPruned(string expression, string expectedCode)
        {
            var sp = CreateSearchParam("non-strict", SearchParamType.Token, expression);
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { sp });

            IElement patient = ParseElement("""{"resourceType":"Patient","id":"p1"}""");
            IReadOnlyCollection<SearchIndexEntry> entries = indexer.Extract(patient);

            TokenSearchValue token = Assert.IsType<TokenSearchValue>(Assert.Single(entries).Value);
            Assert.Equal(expectedCode, token.Code);
        }

        [Fact]
        public void GivenUnionBranchWithCountFunction_WhenExtract_ThenCountZeroBranchIsNotPruned()
        {
            var sp = CreateSearchParam("count-branch", SearchParamType.Number, "Observation.code.count() | Patient.multipleBirth.ofType(integer)");
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { sp });

            IElement patient = ParseElement("""{"resourceType":"Patient","id":"p1"}""");
            IReadOnlyCollection<SearchIndexEntry> entries = indexer.Extract(patient);

            NumberSearchValue num = Assert.IsType<NumberSearchValue>(Assert.Single(entries).Value);
            Assert.Equal(0m, num.Low);
        }

        [Fact]
        public void GivenParenthesizedUnionWithResourceAndDomainResource_WhenExtract_ThenMatchingAndBaseBranchesSurvive()
        {
            var sp = CreateSearchParam(
                "mixed-union",
                SearchParamType.Token,
                "(Practitioner.name.where(use = 'official').family | (Patient.name.where(use = 'official').family | Resource.id))");
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { sp });

            IElement patient = ParseElement("""{"resourceType":"Patient","id":"p-union","name":[{"use":"official","family":"Ada"},{"use":"nickname","family":"Ignored"}]}""");
            IReadOnlyCollection<SearchIndexEntry> entries = indexer.Extract(patient);

            string[] values = entries.Select(e => Assert.IsType<TokenSearchValue>(e.Value).Code).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "Ada", "p-union" }, values);
        }

        [Fact]
        public void GivenUnionTargetingOnlyOtherResourceTypes_WhenExtract_ThenAllPrunedShortCircuitsCleanly()
        {
            var sp = CreateSearchParam("other-only", SearchParamType.String, "Practitioner.name.family | Organization.name");
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { sp });

            IElement patient = ParseElement("""{"resourceType":"Patient","id":"p1","name":[{"family":"Smith"}]}""");
            IReadOnlyCollection<SearchIndexEntry> entries = indexer.Extract(patient);

            Assert.Empty(entries);
        }

        [Fact]
        public void GivenMultiBranchUnionWithCompiledAndInterpreterFallbackBranches_WhenExtract_ThenBothBranchesReturnValues()
        {
            // Patient.name.family compiles to a delegate; iif(...) falls back to AST interpreter evaluation.
            var sp = CreateSearchParam(
                "mixed-compile",
                SearchParamType.String,
                "Patient.name.family | Patient.name.given | iif(Patient.active = true, 'is-active', 'inactive')");
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { sp });

            IElement patient = ParseElement("""{"resourceType":"Patient","id":"p1","active":true,"name":[{"family":"Lovelace","given":["Ada"]}]}""");
            IReadOnlyCollection<SearchIndexEntry> entries = indexer.Extract(patient);

            string[] values = entries.Select(e => Assert.IsType<StringSearchValue>(e.Value).String).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "Ada", "Lovelace", "is-active" }, values);
        }

        [Fact]
        public void GivenSharedUnionExpressionAcrossResourceTypes_WhenExtractCalledForBoth_ThenCacheIsIsolatedPerResourceType()
        {
            var sp = CreateSearchParam("shared-name", SearchParamType.String, "Patient.name.family | Practitioner.name.family");
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { sp });

            IElement patient = ParseElement("""{"resourceType":"Patient","id":"p1","name":[{"family":"PatientFamily"}]}""");
            IElement practitioner = ParseElement("""{"resourceType":"Practitioner","id":"pr1","name":[{"family":"PractitionerFamily"}]}""");

            string patientVal = Assert.IsType<StringSearchValue>(Assert.Single(indexer.Extract(patient)).Value).String;
            string practitionerVal = Assert.IsType<StringSearchValue>(Assert.Single(indexer.Extract(practitioner)).Value).String;

            Assert.Equal("PatientFamily", patientVal);
            Assert.Equal("PractitionerFamily", practitionerVal);
        }

        [Fact]
        public void GivenInvalidFhirPathSyntax_WhenExtractCalledTwice_ThenLogsWarningOnceAndExtractsValidParameters()
        {
            var badSp = CreateSearchParam("bad-expr", SearchParamType.String, "Patient.name.where(invalid === )");
            var goodSp = CreateSearchParam("good-expr", SearchParamType.String, "Patient.name.family");
            var logger = new RecordingLogger<IgnixaElementSearchIndexer>();
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { badSp, goodSp }, logger: logger);

            IElement p1 = ParseElement("""{"resourceType":"Patient","id":"p1","name":[{"family":"First"}]}""");
            IElement p2 = ParseElement("""{"resourceType":"Patient","id":"p2","name":[{"family":"Second"}]}""");

            string first = Assert.IsType<StringSearchValue>(Assert.Single(indexer.Extract(p1)).Value).String;
            string second = Assert.IsType<StringSearchValue>(Assert.Single(indexer.Extract(p2)).Value).String;

            Assert.Equal("First", first);
            Assert.Equal("Second", second);
            Assert.Equal(1, logger.WarningCount);
        }

        [Fact]
        public void GivenRuntimeEvaluationFailure_WhenExtract_ThenThrowsSearchParameterEvaluationException()
        {
            // Compiled path: FHIRPath single() throws InvalidOperationException on a multi-item collection.
            var compiledSp = CreateSearchParam("eval-err-compiled", SearchParamType.Reference, "Observation.performer.single()");
            IgnixaElementSearchIndexer compiledIndexer = CreateIndexer(new[] { compiledSp });
            IElement multiPerformerObs = ParseElement("""{"resourceType":"Observation","id":"o1","status":"final","code":{"text":"bp"},"performer":[{"reference":"Patient/1"},{"reference":"Patient/2"}]}""");

            SearchParameterEvaluationException compiledEx = Assert.Throws<SearchParameterEvaluationException>(() => compiledIndexer.Extract(multiPerformerObs));
            Assert.Contains(compiledSp.Url.AbsoluteUri, compiledEx.Message, StringComparison.Ordinal);

            // Interpreter / resolve() path: single() inside an expression using resolve() (which bypasses
            // delegate compilation) throws InvalidOperationException and wraps in SearchParameterEvaluationException.
            var interpreterSp = CreateSearchParam("eval-err-interpreter", SearchParamType.Reference, "Observation.performer.where(resolve() is Patient).single()");
            IgnixaElementSearchIndexer interpreterIndexer = CreateIndexer(new[] { interpreterSp });

            SearchParameterEvaluationException interpreterEx = Assert.Throws<SearchParameterEvaluationException>(() => interpreterIndexer.Extract(multiPerformerObs));
            Assert.Contains(interpreterSp.Url.AbsoluteUri, interpreterEx.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenOperationCanceledDuringEvaluation_WhenExtract_ThenPropagatesWithoutWrapping()
        {
            var sp = CreateSearchParam("cancel-ref", SearchParamType.Reference, "Observation.subject.where(resolve() is Patient)");
            var throwingParser = Substitute.For<IReferenceSearchValueParser>();
            throwingParser.Parse(Arg.Any<string>()).Returns(_ => throw new OperationCanceledException("cancelled"));
            var resolver = new IgnixaLightweightReferenceResolver(throwingParser, _schemaContext);
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { sp }, referenceResolver: resolver);

            IElement obs = ParseElement("""{"resourceType":"Observation","id":"o1","status":"final","code":{"text":"bp"},"subject":{"reference":"Patient/1"}}""");

            Assert.Throws<OperationCanceledException>(() => indexer.Extract(obs));
        }

        [Fact]
        public void GivenConverterReturningNullSearchValue_WhenExtract_ThenThrowsBadRequestException()
        {
            var sp = CreateSearchParam("null-ref", SearchParamType.Reference, "Observation.subject");
            var nullParser = Substitute.For<IReferenceSearchValueParser>();
            nullParser.Parse(Arg.Any<string>()).Returns((ReferenceSearchValue)null);

            var manager = new IgnixaElementToSearchValueConverterManager(_codeSystemResolver, nullParser, ModelInfoProvider.Instance);
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { sp }, converterManager: manager);

            IElement obs = ParseElement("""{"resourceType":"Observation","id":"o1","status":"final","code":{"text":"bp"},"subject":{"reference":"Patient/1"}}""");

            Assert.Throws<BadRequestException>(() => indexer.Extract(obs));
        }

        [Fact]
        public void GivenCompositeWithResourceReferenceAndInvalidComponent_WhenExtract_ThenFiltersInvalidAndSupportsPercentResource()
        {
            // Component 1: code from component; Component 2: %resource.status (valid on root).
            var codeComp = CreateSearchParam("code-comp", SearchParamType.Token, "Observation.code");
            var statusComp = CreateSearchParam("status-comp", SearchParamType.Token, "Observation.status");
            var validComposite = new SearchParameterInfo(
                "comp-valid",
                "comp-valid",
                SearchParamType.Composite,
                new Uri("http://example.org/SearchParameter/comp-valid"),
                expression: "Observation.component",
                components: new[]
                {
                    new SearchParameterComponentInfo(codeComp.Url, "code") { ResolvedSearchParameter = codeComp },
                    new SearchParameterComponentInfo(statusComp.Url, "%resource.status") { ResolvedSearchParameter = statusComp },
                });

            // A token with only Display/Text and no Code or System is invalid as a composite component
            // (TokenSearchValue.IsValidAsCompositeComponent == false when Code is null/empty).
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { validComposite });

            const string json = """
                {
                  "resourceType": "Observation",
                  "id": "obs-comp",
                  "status": "final",
                  "code": { "coding": [{ "code": "bp" }] },
                  "component": [
                    { "code": { "coding": [{ "system": "http://loinc.org", "code": "8480-6" }] } },
                    { "code": { "text": "text-only-no-code" } }
                  ]
                }
                """;

            IReadOnlyCollection<SearchIndexEntry> entries = indexer.Extract(ParseElement(json));

            CompositeSearchValue comp = Assert.IsType<CompositeSearchValue>(Assert.Single(entries).Value);
            Assert.Equal(2, comp.Components.Count);
            Assert.Equal("8480-6", Assert.IsType<TokenSearchValue>(Assert.Single(comp.Components[0])).Code);
            Assert.Equal("final", Assert.IsType<TokenSearchValue>(Assert.Single(comp.Components[1])).Code);
        }

        [Fact]
        public void GivenSingleAndMultiTargetReferenceParams_WhenExtract_ThenBareReferenceInfersTypeOnlyForSingleTarget()
        {
            var singleTargetSp = new SearchParameterInfo(
                "patient-only",
                "patient-only",
                SearchParamType.Reference,
                new Uri("http://example.org/SearchParameter/patient-only"),
                expression: "Observation.subject",
                targetResourceTypes: new[] { "Patient" });
            var multiTargetSp = new SearchParameterInfo(
                "pract-or-org",
                "pract-or-org",
                SearchParamType.Reference,
                new Uri("http://example.org/SearchParameter/pract-or-org"),
                expression: "Observation.subject",
                targetResourceTypes: new[] { "Practitioner", "Organization" });

            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { singleTargetSp, multiTargetSp });

            string overlongBareId = new string('a', 65);
            string json = $$"""
                {
                  "resourceType": "Observation",
                  "id": "obs-bare-ref",
                  "status": "final",
                  "code": { "coding": [{ "code": "1" }] },
                  "subject": { "reference": "{{overlongBareId}}" }
                }
                """;

            IReadOnlyCollection<SearchIndexEntry> entries = indexer.Extract(ParseElement(json));

            // Single allowed target fills in the missing ResourceType while preserving OverlongResourceIdLength.
            ReferenceSearchValue singleRef = Assert.IsType<ReferenceSearchValue>(
                Assert.Single(entries, e => e.SearchParameter.Code == "patient-only").Value);
            Assert.Equal("Patient", singleRef.ResourceType);
            Assert.Equal(65, singleRef.OverlongResourceIdLength);
            Assert.Equal(64, singleRef.MaxResourceIdLength);

            // Multi-target param leaves ResourceType empty when the reference string does not specify a type.
            ReferenceSearchValue multiRef = Assert.IsType<ReferenceSearchValue>(
                Assert.Single(entries, e => e.SearchParameter.Code == "pract-or-org").Value);
            Assert.True(string.IsNullOrEmpty(multiRef.ResourceType));
            Assert.Equal(65, multiRef.OverlongResourceIdLength);
        }

        [Fact]
        public void GivenDuplicateTruncatedOverlongReferences_WhenExtract_ThenDistinctKeepsLargestOverlongLength()
        {
            var sp = CreateSearchParam("performer", SearchParamType.Reference, "Observation.performer");
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { sp });

            // Standard ResourceIdPolicy max length is 64 chars. Both IDs share the same 64-char prefix so
            // they collapse into the same SearchIndexEntry key; Distinct must preserve the larger length (75 > 70).
            string prefix64 = new string('a', 64);
            string id70 = prefix64 + "123456";
            string id75 = prefix64 + "12345678901";
            string json = $$"""
                {
                  "resourceType": "Observation",
                  "id": "obs-long",
                  "status": "final",
                  "code": { "coding": [{ "code": "1" }] },
                  "performer": [
                    { "reference": "Practitioner/{{id70}}" },
                    { "reference": "Practitioner/{{id75}}" }
                  ]
                }
                """;

            IReadOnlyCollection<SearchIndexEntry> entries = indexer.Extract(ParseElement(json));

            ReferenceSearchValue merged = Assert.IsType<ReferenceSearchValue>(Assert.Single(entries).Value);
            Assert.Equal(prefix64, merged.ResourceId);
            Assert.Equal(75, merged.OverlongResourceIdLength);
        }

        [Fact]
        public void GivenDuplicateCompositeWithOverlongReferenceComponent_WhenMerged_ThenKeepsLargestOverlongLength()
        {
            string prefix64 = new string('b', 64);
            var code = new TokenSearchValue("http://loinc.org", "8480-6", null);
            var keptRef = new ReferenceSearchValue(ReferenceKind.InternalOrExternal, null, "Practitioner", prefix64)
            {
                OverlongResourceIdLength = 70,
                MaxResourceIdLength = 64,
            };
            var duplicateRef = new ReferenceSearchValue(ReferenceKind.InternalOrExternal, null, "Practitioner", prefix64)
            {
                OverlongResourceIdLength = 78,
                MaxResourceIdLength = 64,
            };

            var keptComposite = new CompositeSearchValue(new IReadOnlyList<ISearchValue>[] { new ISearchValue[] { code }, new ISearchValue[] { keptRef } });
            var duplicateComposite = new CompositeSearchValue(new IReadOnlyList<ISearchValue>[] { new ISearchValue[] { code }, new ISearchValue[] { duplicateRef } });

            CompositeSearchValue merged = Assert.IsType<CompositeSearchValue>(
                IgnixaElementSearchIndexer.MergeOverlongResourceIdLength(keptComposite, duplicateComposite));
            ReferenceSearchValue mergedRef = Assert.IsType<ReferenceSearchValue>(Assert.Single(merged.Components[1]));
            Assert.Equal(prefix64, mergedRef.ResourceId);
            Assert.Equal(78, mergedRef.OverlongResourceIdLength);
            Assert.Equal(64, mergedRef.MaxResourceIdLength);
        }

        [Fact]
        public async Task GivenConcurrentExtractCalls_WhenSharedIndexerRunsAcrossThreads_ThenResultsAreDeterministic()
        {
            var sp = CreateSearchParam("name-or-id", SearchParamType.Token, "Patient.name.family | Practitioner.name.family | Resource.id");
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { sp });

            var errors = new ConcurrentBag<Exception>();
            Task[] tasks = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
            {
                try
                {
                    for (int j = 0; j < 25; j++)
                    {
                        bool isPatient = (i + j) % 2 == 0;
                        string json = isPatient
                            ? $$$"""{"resourceType":"Patient","id":"p-{{{i}}}-{{{j}}}","name":[{"family":"Fam{{{i}}}"}]}"""
                            : $$$"""{"resourceType":"Practitioner","id":"pr-{{{i}}}-{{{j}}}","name":[{"family":"Doc{{{i}}}"}]}""";

                        IReadOnlyCollection<SearchIndexEntry> entries = indexer.Extract(ParseElement(json));
                        string[] values = entries.Select(e => Assert.IsType<TokenSearchValue>(e.Value).Code).OrderBy(s => s, StringComparer.Ordinal).ToArray();
                        string[] expected = isPatient
                            ? new[] { $"Fam{i}", $"p-{i}-{j}" }.OrderBy(s => s, StringComparer.Ordinal).ToArray()
                            : new[] { $"Doc{i}", $"pr-{i}-{j}" }.OrderBy(s => s, StringComparer.Ordinal).ToArray();
                        Assert.Equal(expected, values);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            })).ToArray();

            await Task.WhenAll(tasks);
            Assert.Empty(errors);
        }

        [Fact]
        public void GivenJsonElementExtract_WhenEvaluatingStandardAndCompositeParameters_ThenMatchesIElementOracle()
        {
            string dateTypeCast = ModelInfoProvider.Version == FhirSpecification.R5 ? "dateTime" : "DateTime";
            var codeParam = CreateSearchParam("code", SearchParamType.Token, "Observation.code");
            var valQtyParam = CreateSearchParam("value-quantity", SearchParamType.Quantity, "Observation.value.as(Quantity)");
            var valDateParam = CreateSearchParam("value-date", SearchParamType.Date, $"Observation.value.as({dateTypeCast})");

            var compositeQty = new SearchParameterInfo(
                "combo-code-value-quantity",
                "combo-code-value-quantity",
                SearchParamType.Composite,
                new Uri("http://example.org/SearchParameter/combo-code-value-quantity"),
                expression: "Observation | Observation.component",
                components: new[]
                {
                    new SearchParameterComponentInfo(codeParam.Url, "code") { ResolvedSearchParameter = codeParam },
                    new SearchParameterComponentInfo(valQtyParam.Url, "value.as(Quantity)") { ResolvedSearchParameter = valQtyParam },
                });

            var compositeDate = new SearchParameterInfo(
                "combo-code-value-date",
                "combo-code-value-date",
                SearchParamType.Composite,
                new Uri("http://example.org/SearchParameter/combo-code-value-date"),
                expression: "Observation | Observation.component",
                components: new[]
                {
                    new SearchParameterComponentInfo(codeParam.Url, "code") { ResolvedSearchParameter = codeParam },
                    new SearchParameterComponentInfo(valDateParam.Url, $"value.as({dateTypeCast})") { ResolvedSearchParameter = valDateParam },
                });

            SearchParameterInfo[] obsParams =
            {
                codeParam,
                valQtyParam,
                valDateParam,
                CreateSearchParam("patient", SearchParamType.Reference, "Observation.subject.where(resolve() is Patient)"),
                CreateSearchParam("_lastUpdated", SearchParamType.Date, "Resource.meta.lastUpdated"),
                compositeQty,
                compositeDate,
            };

            const string obsJson = """
                {
                  "resourceType": "Observation",
                  "id": "obs-bp",
                  "meta": { "versionId": "2", "lastUpdated": "2024-06-01T12:00:00.000+00:00" },
                  "status": "final",
                  "code": { "coding": [{ "system": "http://loinc.org", "code": "85354-9" }] },
                  "subject": { "reference": "Patient/p-123" },
                  "valueDateTime": "2024-06-01T10:00:00Z",
                  "component": [
                    {
                      "code": { "coding": [{ "system": "http://loinc.org", "code": "8480-6" }] },
                      "valueQuantity": { "value": 120, "unit": "mmHg", "system": "http://unitsofmeasure.org", "code": "mm[Hg]" }
                    },
                    {
                      "code": { "coding": [{ "system": "http://loinc.org", "code": "8462-4" }] },
                      "valueDateTime": "2024-06-01T11:00:00Z"
                    }
                  ]
                }
                """;

            IgnixaElementSearchIndexer obsIndexer = CreateIndexer(obsParams);
            IReadOnlyCollection<SearchIndexEntry> expectedObs = obsIndexer.Extract(ParseElement(obsJson));

            using JsonDocument obsDoc = JsonDocument.Parse(obsJson);
            IReadOnlyCollection<SearchIndexEntry> actualObs = obsIndexer.Extract(
                obsDoc.RootElement,
                "Observation",
                new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero),
                "2");

            AssertSearchIndicesEqual(expectedObs, actualObs);

            SearchParameterInfo[] patientParams =
            {
                CreateSearchParam("language", SearchParamType.Token, "Patient.communication.language"),
                CreateSearchParam("deceased", SearchParamType.Token, "Patient.deceased.exists() and Patient.deceased != false"),
                CreateSearchParam("official-family", SearchParamType.String, "Patient.name.where(use = 'official').family"),
            };

            string[] patientCases =
            {
                """{"resourceType":"Patient","id":"p1","name":[{"use":"official","family":"Smith"},{"use":"nickname","family":"Smitty"}],"communication":[{"language":{"coding":[{"system":"urn:ietf:bcp:47","code":"en"}]}}]}""",
                """{"resourceType":"Patient","id":"p2","deceasedBoolean":false}""",
                """{"resourceType":"Patient","id":"p3","deceasedBoolean":true}""",
                """{"resourceType":"Patient","id":"p4","deceasedDateTime":"2020-01-01"}""",
            };

            IgnixaElementSearchIndexer patientIndexer = CreateIndexer(patientParams);
            foreach (string patientJson in patientCases)
            {
                IReadOnlyCollection<SearchIndexEntry> expected = patientIndexer.Extract(ParseElement(patientJson));
                using JsonDocument doc = JsonDocument.Parse(patientJson);
                IReadOnlyCollection<SearchIndexEntry> actual = patientIndexer.Extract(doc.RootElement, "Patient");

                AssertSearchIndicesEqual(expected, actual);
            }
        }

        [Fact]
        public void GivenCompositeRootWithWherePropertyEqualsAndWhereResolveIs_WhenJsonElementExtract_ThenMatchesIElementOracle()
        {
            var familyParam = CreateSearchParam("family", SearchParamType.String, "family");
            var givenParam = CreateSearchParam("given", SearchParamType.String, "given");
            var officialNameComposite = new SearchParameterInfo(
                "official-name-pair",
                "official-name-pair",
                SearchParamType.Composite,
                new Uri("http://example.org/SearchParameter/official-name-pair"),
                expression: "Patient.name.where(use = 'official')",
                components: new[]
                {
                    new SearchParameterComponentInfo(familyParam.Url, "family") { ResolvedSearchParameter = familyParam },
                    new SearchParameterComponentInfo(givenParam.Url, "given") { ResolvedSearchParameter = givenParam },
                });

            var officialConditionalComposite = new SearchParameterInfo(
                "official-name-conditional",
                "official-name-conditional",
                SearchParamType.Composite,
                new Uri("http://example.org/SearchParameter/official-name-conditional"),
                expression: "Patient.name.where(use = 'official')",
                components: new[]
                {
                    new SearchParameterComponentInfo(familyParam.Url, "family") { ResolvedSearchParameter = familyParam },
                    new SearchParameterComponentInfo(givenParam.Url, "iif(given.exists(), given.first(), 'none')") { ResolvedSearchParameter = givenParam },
                });

            const string patientJson = """
                {
                  "resourceType": "Patient",
                  "id": "p-comp-where",
                  "name": [
                    { "use": "nickname", "family": "Ignored", "given": ["Nick"] },
                    { "use": "official", "family": "Lovelace", "given": ["Ada"] }
                  ]
                }
                """;

            IgnixaElementSearchIndexer directIndexer = CreateIndexer(new[] { officialNameComposite });
            IReadOnlyCollection<SearchIndexEntry> expectedDirect = directIndexer.Extract(ParseElement(patientJson));
            using JsonDocument patientDoc = JsonDocument.Parse(patientJson);
            IReadOnlyCollection<SearchIndexEntry> actualDirect = directIndexer.Extract(patientDoc.RootElement, "Patient");

            Assert.Single(actualDirect);
            AssertSearchIndicesEqual(expectedDirect, actualDirect);

            IgnixaElementSearchIndexer conditionalIndexer = CreateIndexer(new[] { officialConditionalComposite });
            IReadOnlyCollection<SearchIndexEntry> expectedConditional = conditionalIndexer.Extract(ParseElement(patientJson));
            IReadOnlyCollection<SearchIndexEntry> actualConditional = conditionalIndexer.Extract(patientDoc.RootElement, "Patient");

            Assert.Single(actualConditional);
            AssertSearchIndicesEqual(expectedConditional, actualConditional);

            var refParam = CreateSearchParam("ref", SearchParamType.String, "reference");
            var displayParam = CreateSearchParam("disp", SearchParamType.String, "display");
            var resolveRootComposite = new SearchParameterInfo(
                "patient-subject-pair",
                "patient-subject-pair",
                SearchParamType.Composite,
                new Uri("http://example.org/SearchParameter/patient-subject-pair"),
                expression: "Observation.subject.where(resolve() is Patient)",
                components: new[]
                {
                    new SearchParameterComponentInfo(refParam.Url, "reference") { ResolvedSearchParameter = refParam },
                    new SearchParameterComponentInfo(displayParam.Url, "display") { ResolvedSearchParameter = displayParam },
                });

            const string obsJson = """
                {
                  "resourceType": "Observation",
                  "id": "obs-resolve-root",
                  "status": "final",
                  "code": { "coding": [{ "code": "1" }] },
                  "subject": { "reference": "Patient/p-1", "display": "Ada Lovelace" }
                }
                """;

            IgnixaElementSearchIndexer obsIndexer = CreateIndexer(new[] { resolveRootComposite });
            IReadOnlyCollection<SearchIndexEntry> expectedObs = obsIndexer.Extract(ParseElement(obsJson));
            using JsonDocument obsDoc = JsonDocument.Parse(obsJson);
            IReadOnlyCollection<SearchIndexEntry> actualObs = obsIndexer.Extract(obsDoc.RootElement, "Observation");

            Assert.Single(actualObs);
            AssertSearchIndicesEqual(expectedObs, actualObs);
        }

        [Fact]
        public void GivenMetaOverrides_WhenJsonElementExtractRuns_ThenBuiltinsAndCompositeMetaMatchCanonicalElement()
        {
            var lastUpdatedParam = CreateSearchParam("_lastUpdated", SearchParamType.Date, "Resource.meta.lastUpdated");
            var versionIdParam = CreateSearchParam("_versionId", SearchParamType.Token, "Resource.meta.versionId");
            var tagParam = CreateSearchParam("_tag", SearchParamType.Token, "Resource.meta.tag");

            var metaVersionComp = CreateSearchParam("mv", SearchParamType.Token, "versionId");
            var metaDateComp = CreateSearchParam("md", SearchParamType.Date, "lastUpdated");
            var metaComposite = new SearchParameterInfo(
                "meta-pair",
                "meta-pair",
                SearchParamType.Composite,
                new Uri("http://example.org/SearchParameter/meta-pair"),
                expression: "Resource.meta",
                components: new[]
                {
                    new SearchParameterComponentInfo(metaVersionComp.Url, "versionId") { ResolvedSearchParameter = metaVersionComp },
                    new SearchParameterComponentInfo(metaDateComp.Url, "lastUpdated") { ResolvedSearchParameter = metaDateComp },
                });

            var overrideInstant = new DateTimeOffset(2026, 4, 15, 10, 20, 30, TimeSpan.Zero);
            const string inputWithoutMeta = """{"resourceType":"Patient","id":"p-meta"}""";
            const string canonicalWithMeta = """{"resourceType":"Patient","id":"p-meta","meta":{"versionId":"1","lastUpdated":"2026-04-15T10:20:30.000+00:00"}}""";

            IgnixaElementSearchIndexer builtinIndexer = CreateIndexer(new[] { lastUpdatedParam, versionIdParam, tagParam });
            IReadOnlyCollection<SearchIndexEntry> expectedBuiltins = builtinIndexer.Extract(ParseElement(canonicalWithMeta));
            using JsonDocument inputDoc = JsonDocument.Parse(inputWithoutMeta);
            IReadOnlyCollection<SearchIndexEntry> actualBuiltins = builtinIndexer.Extract(
                inputDoc.RootElement,
                "Patient",
                overrideInstant,
                "1");

            AssertSearchIndicesEqual(expectedBuiltins, actualBuiltins);

            IgnixaElementSearchIndexer compositeIndexer = CreateIndexer(new[] { metaComposite });
            IReadOnlyCollection<SearchIndexEntry> expectedComp = compositeIndexer.Extract(ParseElement(canonicalWithMeta));
            IReadOnlyCollection<SearchIndexEntry> actualComp = compositeIndexer.Extract(
                inputDoc.RootElement,
                "Patient",
                overrideInstant,
                "1");

            Assert.Single(actualComp);
            AssertSearchIndicesEqual(expectedComp, actualComp);
        }

        [Fact]
        public void GivenExtensionAndBooleanStringEdgeCases_WhenJsonElementExtract_ThenMatchesIElementOracle()
        {
            var extStringParam = CreateSearchParam("ext-str", SearchParamType.String, "Patient.extension.where(url = 'http://example.org/ext')");
            var extDateParam = CreateSearchParam("ext-date", SearchParamType.Date, "Patient.extension.where(url = 'http://example.org/ext')");
            var activeParam = CreateSearchParam("active", SearchParamType.Token, "Patient.active");

            // 1. Extension with string value under Date search param emits nothing on both paths.
            const string extStringJson = """{"resourceType":"Patient","id":"p-ext1","extension":[{"url":"http://example.org/ext","valueString":"hello"}]}""";
            IgnixaElementSearchIndexer extIndexer = CreateIndexer(new[] { extStringParam, extDateParam });
            IReadOnlyCollection<SearchIndexEntry> expectedExt = extIndexer.Extract(ParseElement(extStringJson));
            using JsonDocument extDoc = JsonDocument.Parse(extStringJson);
            IReadOnlyCollection<SearchIndexEntry> actualExt = extIndexer.Extract(extDoc.RootElement, "Patient");

            AssertSearchIndicesEqual(expectedExt, actualExt);

            // 2. Duplicate valueString key in raw JSON uses last-wins semantics matching canonical deduplicated output.
            const string dupExtJson = """{"resourceType":"Patient","id":"p-ext2","extension":[{"url":"http://example.org/ext","valueString":"first","valueString":"second"}]}""";
            using JsonDocument dupExtDoc = JsonDocument.Parse(dupExtJson);
            string canonicalDupExt = Microsoft.Health.Fhir.Ignixa.Features.Persistence.IgnixaResourceJsonWriter.Write(
                dupExtDoc.RootElement,
                _schemaContext.Schema,
                out bool diverged);
            Assert.True(diverged);

            IReadOnlyCollection<SearchIndexEntry> expectedDupExt = extIndexer.Extract(ParseElement(canonicalDupExt));
            IReadOnlyCollection<SearchIndexEntry> actualDupExt = extIndexer.Extract(dupExtDoc.RootElement, "Patient");

            AssertSearchIndicesEqual(expectedDupExt, actualDupExt);
            Assert.Equal("second", Assert.IsType<StringSearchValue>(Assert.Single(actualDupExt).Value).String);

            // 3. Extension with valueAge converts cleanly via Quantity converter.
            var extQtyParam = CreateSearchParam("ext-qty", SearchParamType.Quantity, "Patient.extension.where(url = 'http://example.org/age')");
            const string ageExtJson = """{"resourceType":"Patient","id":"p-ext3","extension":[{"url":"http://example.org/age","valueAge":{"value":42,"unit":"a","system":"http://unitsofmeasure.org","code":"a"}}]}""";
            IgnixaElementSearchIndexer ageExtIndexer = CreateIndexer(new[] { extQtyParam });
            IReadOnlyCollection<SearchIndexEntry> expectedAgeExt = ageExtIndexer.Extract(ParseElement(ageExtJson));
            using JsonDocument ageExtDoc = JsonDocument.Parse(ageExtJson);
            IReadOnlyCollection<SearchIndexEntry> actualAgeExt = ageExtIndexer.Extract(ageExtDoc.RootElement, "Patient");

            AssertSearchIndicesEqual(expectedAgeExt, actualAgeExt);

            // 4. Boolean string representation matches Ignixa SchemaAwareElement + IgnixaTokenConverters.AppendBoolean.
            IgnixaElementSearchIndexer boolIndexer = CreateIndexer(new[] { activeParam });
            foreach (string boolCase in new[]
            {
                """{"resourceType":"Patient","id":"p-b1","active":"true"}""",
                """{"resourceType":"Patient","id":"p-b2","active":"false"}""",
                """{"resourceType":"Patient","id":"p-b3","active":"not-a-bool"}""",
            })
            {
                IReadOnlyCollection<SearchIndexEntry> expectedBool = boolIndexer.Extract(ParseElement(boolCase));
                using JsonDocument boolDoc = JsonDocument.Parse(boolCase);
                IReadOnlyCollection<SearchIndexEntry> actualBool = boolIndexer.Extract(boolDoc.RootElement, "Patient");

                AssertSearchIndicesEqual(expectedBool, actualBool);
            }
        }

        [Fact]
        public void GivenExtensionFunctionAndSelectExpressions_WhenRootLacksTrailingChild_ThenJsonElementExtractStillIndexes()
        {
            var extObsParam = CreateSearchParam("ext-obs", SearchParamType.String, "Observation.extension('http://example.org/ext').value");
            var extResParam = CreateSearchParam("ext-res", SearchParamType.String, "Resource.extension('http://example.org/ext').value");
            var extDomParam = CreateSearchParam("ext-dom", SearchParamType.String, "DomainResource.extension('http://example.org/ext').value");
            var extBareParam = CreateSearchParam("ext-bare", SearchParamType.String, "extension('http://example.org/ext').value");
            var extNestedParam = CreateSearchParam("ext-nested", SearchParamType.String, "Observation.extension('http://example.org/outer').extension('http://example.org/inner').value");
            var selectParam = CreateSearchParam("select-comp", SearchParamType.String, "Observation.select(component).value.ofType(string)");
            var resolveParam = CreateSearchParam("resolve-subj", SearchParamType.String, "Observation.subject.resolve().name.family");

            // Observation intentionally has NO root value[x] or name property so the old root-key gate would have dropped all 7 parameters.
            const string obsJson = """
                {
                  "resourceType": "Observation",
                  "id": "obs-ext-select",
                  "status": "final",
                  "code": { "coding": [{ "system": "http://loinc.org", "code": "1234-5" }] },
                  "contained": [
                    { "resourceType": "Patient", "id": "p1", "name": [{ "family": "ResolvedSmith" }] }
                  ],
                  "subject": { "reference": "#p1" },
                  "extension": [
                    { "url": "http://example.org/ext", "valueString": "hello-ext" },
                    {
                      "url": "http://example.org/outer",
                      "extension": [
                        { "url": "http://example.org/inner", "valueString": "hello-nested" }
                      ]
                    }
                  ],
                  "component": [
                    {
                      "code": { "text": "c1" },
                      "valueString": "hello-component"
                    }
                  ]
                }
                """;

            SearchParameterInfo[] allParams = { extObsParam, extResParam, extDomParam, extBareParam, extNestedParam, selectParam, resolveParam };
            IgnixaElementSearchIndexer indexer = CreateIndexer(allParams);

            IReadOnlyCollection<SearchIndexEntry> expected = indexer.Extract(ParseElement(obsJson));
            using JsonDocument doc = JsonDocument.Parse(obsJson);
            IReadOnlyCollection<SearchIndexEntry> actual = indexer.Extract(doc.RootElement, "Observation");

            Assert.Equal(7, actual.Count);
            AssertSearchIndicesEqual(expected, actual);
        }

        [Fact]
        public void GivenVersionSpecificModelInfoProvider_WhenCheckingIsKnownResource_ThenMatchesExpectedSemantics()
        {
            var provider = new VersionSpecificModelInfoProvider();

            Assert.True(provider.IsKnownResource("Patient"));
            Assert.True(provider.IsKnownResource("patient"));
            Assert.True(provider.IsKnownResource("PATIENT"));
            Assert.True(provider.IsKnownResource("Resource"));
            Assert.True(provider.IsKnownResource("DomainResource"));
            Assert.False(provider.IsKnownResource("NotAResource"));
            Assert.False(provider.IsKnownResource(string.Empty));
            Assert.Throws<ArgumentNullException>(() => provider.IsKnownResource(null));

            Assert.True(provider.IsKnownResource("Patient", ignoreCase: false));
            Assert.False(provider.IsKnownResource("patient", ignoreCase: false));
        }

        [Fact]
        public void GivenMultiBranchCompositeWithDuplicateAndDistinctComponents_WhenExtract_ThenMatchesUnionSemantics()
        {
            var codeParam = CreateSearchParam("code", SearchParamType.Token, "Observation.code");
            var valQtyParam = CreateSearchParam("value-quantity", SearchParamType.Quantity, "Observation.value.as(Quantity)");
            var comboParam = new SearchParameterInfo(
                "combo-code-value-quantity",
                "combo-code-value-quantity",
                SearchParamType.Composite,
                new Uri("http://example.org/SearchParameter/combo-code-value-quantity"),
                expression: "Observation | Observation.component",
                components: new[]
                {
                    new SearchParameterComponentInfo(codeParam.Url, "code") { ResolvedSearchParameter = codeParam },
                    new SearchParameterComponentInfo(valQtyParam.Url, "value.as(Quantity)") { ResolvedSearchParameter = valQtyParam },
                });
            var componentOnlyParam = new SearchParameterInfo(
                "component-code-value-quantity",
                "component-code-value-quantity",
                SearchParamType.Composite,
                new Uri("http://example.org/SearchParameter/component-code-value-quantity"),
                expression: "Observation.component",
                components: new[]
                {
                    new SearchParameterComponentInfo(codeParam.Url, "code") { ResolvedSearchParameter = codeParam },
                    new SearchParameterComponentInfo(valQtyParam.Url, "value.as(Quantity)") { ResolvedSearchParameter = valQtyParam },
                });

            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { comboParam, componentOnlyParam });

            // Structurally identical components collapse under union '|' (combo=1) while single-branch preserves both (component=2).
            const string duplicateComponentsJson = """
                {
                  "resourceType": "Observation",
                  "id": "obs-dup-comp",
                  "status": "final",
                  "code": { "coding": [{ "system": "http://loinc.org", "code": "root" }] },
                  "component": [
                    {
                      "code": { "coding": [{ "system": "http://loinc.org", "code": "c1" }] },
                      "valueQuantity": { "value": 10, "unit": "mg" }
                    },
                    {
                      "code": { "coding": [{ "system": "http://loinc.org", "code": "c1" }] },
                      "valueQuantity": { "value": 10, "unit": "mg" }
                    }
                  ]
                }
                """;

            // Distinct ids make the two component nodes structurally unequal under FHIRPath '|', so both survive (combo=2, component=2).
            const string distinctIdComponentsJson = """
                {
                  "resourceType": "Observation",
                  "id": "obs-id-comp",
                  "status": "final",
                  "code": { "coding": [{ "system": "http://loinc.org", "code": "root" }] },
                  "component": [
                    {
                      "id": "cmp-1",
                      "code": { "coding": [{ "system": "http://loinc.org", "code": "c1" }] },
                      "valueQuantity": { "value": 10, "unit": "mg" }
                    },
                    {
                      "id": "cmp-2",
                      "code": { "coding": [{ "system": "http://loinc.org", "code": "c1" }] },
                      "valueQuantity": { "value": 10, "unit": "mg" }
                    }
                  ]
                }
                """;

            (string Json, int ExpectedComboCount, int ExpectedComponentCount)[] cases =
            {
                (duplicateComponentsJson, 1, 2),
                (distinctIdComponentsJson, 2, 2),
            };

            foreach ((string json, int expectedComboCount, int expectedComponentCount) in cases)
            {
                IReadOnlyCollection<SearchIndexEntry> fromElement = indexer.Extract(ParseElement(json));
                using JsonDocument doc = JsonDocument.Parse(json);
                IReadOnlyCollection<SearchIndexEntry> fromJson = indexer.Extract(doc.RootElement, "Observation");

                AssertSearchIndicesEqual(fromElement, fromJson);
                Assert.Equal(expectedComboCount, fromJson.Count(e => e.SearchParameter.Code == "combo-code-value-quantity"));
                Assert.Equal(expectedComponentCount, fromJson.Count(e => e.SearchParameter.Code == "component-code-value-quantity"));
            }
        }

        [Fact]
        public void GivenUnionBranchStartingWithDollarThis_WhenExtract_ThenBranchIsNotPruned()
        {
            var sp = CreateSearchParam("this-family", SearchParamType.String, "Observation.code | $this.name.family");
            IgnixaElementSearchIndexer indexer = CreateIndexer(new[] { sp });

            const string json = """{"resourceType":"Patient","id":"p-this","name":[{"family":"Curie"}]}""";

            IReadOnlyCollection<SearchIndexEntry> fromElement = indexer.Extract(ParseElement(json));
            using JsonDocument doc = JsonDocument.Parse(json);
            IReadOnlyCollection<SearchIndexEntry> fromJson = indexer.Extract(doc.RootElement, "Patient");

            AssertSearchIndicesEqual(fromElement, fromJson);
            Assert.Equal("Curie", Assert.IsType<StringSearchValue>(Assert.Single(fromJson).Value).String);
        }

        [Fact]
        public void GivenSchemaConcreteResourceCheck_WhenCheckingConcreteAndAbstractTypes_ThenExcludesAbstractAndDatatypes()
        {
            Assert.True(_schemaContext.IsSchemaConcreteResourceType("Patient"));
            Assert.True(_schemaContext.IsSchemaConcreteResourceType("Observation"));
            Assert.False(_schemaContext.IsSchemaConcreteResourceType("Resource"));
            Assert.False(_schemaContext.IsSchemaConcreteResourceType("DomainResource"));
            Assert.False(_schemaContext.IsSchemaConcreteResourceType("CodeableConcept"));
            Assert.False(_schemaContext.IsSchemaConcreteResourceType(string.Empty));
            Assert.False(_schemaContext.IsSchemaConcreteResourceType(null));
#if R5
            Assert.True(_schemaContext.IsSchemaConcreteResourceType("Citation"));

            IgnixaElementSearchIndexer indexer = CreateIndexer(Array.Empty<SearchParameterInfo>());
            var surviving = indexer.GetSurvivingBranches(
                "Patient",
                "Citation.title | Patient.name.family",
                out bool failed);
            Assert.False(failed);
            Assert.Single(surviving);
#endif
        }

        [Fact]
        public void GivenDuplicateSearchParametersAndManyEmittingParameters_WhenExtract_ThenDeduplicatesAndMergesOverlongIds()
        {
            string prefix64 = new string('z', 64);
            string id70 = prefix64 + "123456";
            string id80 = prefix64 + "1234567890123456";

            // 1. Two distinct SearchParameterInfo instances sharing identical (Url, Code) must trigger cross-parameter dedup fallback
            // and merge OverlongResourceIdLength (80 > 70).
            var sharedUrl = new Uri("http://example.org/SearchParameter/dup-ref");
            var spA = new SearchParameterInfo("dup-ref", "dup-ref", SearchParamType.Reference, sharedUrl, expression: "Observation.subject");
            var spB = new SearchParameterInfo("dup-ref", "dup-ref", SearchParamType.Reference, sharedUrl, expression: "Observation.performer");

            IgnixaElementSearchIndexer dupParamIndexer = CreateIndexer(new[] { spA, spB });
            string obsJson = $$"""
                {
                  "resourceType": "Observation",
                  "id": "obs-dup-sp",
                  "status": "final",
                  "code": { "coding": [{ "code": "1" }] },
                  "subject": { "reference": "Patient/{{id70}}" },
                  "performer": [
                    { "reference": "Patient/{{id80}}" },
                    { "reference": "Patient/{{id70}}" },
                    { "reference": "Patient/{{prefix64}}99" }
                  ]
                }
                """;

            IReadOnlyCollection<SearchIndexEntry> dupEntries = dupParamIndexer.Extract(ParseElement(obsJson));
            ReferenceSearchValue merged = Assert.IsType<ReferenceSearchValue>(Assert.Single(dupEntries).Value);
            Assert.Equal(prefix64, merged.ResourceId);
            Assert.Equal(80, merged.OverlongResourceIdLength);

            // 2. More than 64 emitting search parameters exercises the stackalloc overflow fallback path cleanly.
            var manyParams = Enumerable.Range(0, 70)
                .Select(i => CreateSearchParam($"p-{i}", SearchParamType.String, "Patient.name.family"))
                .ToArray();
            IgnixaElementSearchIndexer manyIndexer = CreateIndexer(manyParams);
            const string patJson = """{"resourceType":"Patient","id":"p-many","name":[{"family":"Dup"},{"family":"Dup"}]}""";

            IReadOnlyCollection<SearchIndexEntry> manyEntries = manyIndexer.Extract(ParseElement(patJson));
            Assert.Equal(70, manyEntries.Count);
        }

        private static void AssertSearchIndicesEqual(
            IReadOnlyCollection<SearchIndexEntry> expected,
            IReadOnlyCollection<SearchIndexEntry> actual)
        {
            string[] expectedFormatted = expected.Select(e => $"{e.SearchParameter.Code}={e.Value}").OrderBy(s => s, StringComparer.Ordinal).ToArray();
            string[] actualFormatted = actual.Select(e => $"{e.SearchParameter.Code}={e.Value}").OrderBy(s => s, StringComparer.Ordinal).ToArray();
            Assert.Equal(expectedFormatted, actualFormatted);
        }

        private IElement ParseElement(string json)
        {
            return JsonSourceNodeFactory.Parse<ResourceJsonNode>(json).ToElement(_schemaContext.Schema);
        }

        private IgnixaElementSearchIndexer CreateIndexer(
            IReadOnlyCollection<SearchParameterInfo> parameters,
            IgnixaElementToSearchValueConverterManager converterManager = null,
            IgnixaLightweightReferenceResolver referenceResolver = null,
            ILogger<IgnixaElementSearchIndexer> logger = null)
        {
            var defManager = Substitute.For<ISupportedSearchParameterDefinitionManager>();
            defManager.GetSearchParameters(Arg.Any<string>()).Returns(parameters);

            return new IgnixaElementSearchIndexer(
                defManager,
                converterManager ?? _converterManager,
                referenceResolver ?? _referenceResolver,
                _schemaContext,
                logger ?? Substitute.For<ILogger<IgnixaElementSearchIndexer>>());
        }

        private static SearchParameterInfo CreateSearchParam(string code, SearchParamType type, string expression)
        {
            return new SearchParameterInfo(
                code,
                code,
                type,
                new Uri($"http://example.org/SearchParameter/{code}"),
                expression: expression);
        }

        private sealed class RecordingLogger<T> : ILogger<T>
        {
            public int WarningCount { get; private set; }

            public IDisposable BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    WarningCount++;
                }
            }
        }
    }
}
