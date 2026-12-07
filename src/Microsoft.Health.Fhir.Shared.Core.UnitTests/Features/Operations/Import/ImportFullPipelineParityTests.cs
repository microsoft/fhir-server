// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Ignixa.Abstractions;
using Ignixa.FhirPath.Evaluation;
using Ignixa.Serialization;
using Ignixa.Serialization.Models;
using Ignixa.Serialization.SourceNodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Core.Features.Security;
using Microsoft.Health.Fhir.Core;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Compartment;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.FhirPath;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Features.Search;
using Microsoft.Health.Fhir.FirelySdk.Features.Operations.Import;
using Microsoft.Health.Fhir.Ignixa;
using Microsoft.Health.Fhir.Ignixa.Features.Operations.Import;
using Microsoft.Health.Fhir.Ignixa.Features.Search;
using Microsoft.Health.Fhir.Ignixa.Features.Search.Converters;
using Microsoft.Health.Fhir.Shared.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Shared.Core.UnitTests.Features.Operations.Import
{
    /// <summary>
    /// Full-pipeline differential parity tests comparing <see cref="FirelyImportResourceParser"/>
    /// against <see cref="IgnixaImportResourceParser"/> with real search parameter definitions,
    /// real search indexing, real compartment indexing, and real resource serialization across
    /// STU3, R4, R4B, and R5.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Import)]
    public sealed class ImportFullPipelineParityTests : IAsyncLifetime
    {
        private readonly ITestOutputHelper _output;

        private SearchParameterDefinitionManager _searchParameterDefinitionManager;
        private CompartmentIndexer _compartmentIndexer;
        private ReferenceSearchValueParser _referenceSearchValueParser;
        private CodeSystemResolver _codeSystemResolver;
        private ResourceWrapperFactory _firelyWrapperFactory;
        private IImportResourceParser _firelyParser;
        private IImportResourceParser _firelyWithIgnixaFhirPathParser;
        private IImportResourceParser _ignixaParser;
        private IgnixaSchemaContext _schemaContext;
        private FhirJsonParser _firelyJsonParser;
        private IModelInfoProvider _modelInfoProvider;

        public ImportFullPipelineParityTests(ITestOutputHelper output)
        {
            _output = output;
        }

        public async ValueTask InitializeAsync()
        {
            _modelInfoProvider = new VersionSpecificModelInfoProvider();
            var modelInfoProvider = _modelInfoProvider;
            _schemaContext = new IgnixaSchemaContext(modelInfoProvider);
            _firelyJsonParser = new FhirJsonParser(new ParserSettings { PermissiveParsing = true });

            var fixture = new SearchParameterFixtureData();
            _searchParameterDefinitionManager = await fixture.GetSearchDefinitionManagerAsync();

            var converterManager = await SearchParameterFixtureData.GetFhirTypedElementToSearchValueConverterManagerAsync();

            var requestContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            requestContextAccessor.RequestContext.Method.Returns("PUT");
            requestContextAccessor.RequestContext.Uri.Returns(new Uri("https://unittest/"));

            var instanceConfig = Substitute.For<IFhirServerInstanceConfiguration>();
            instanceConfig.BaseUri.Returns(new Uri("https://unittest/"));
            _referenceSearchValueParser = new ReferenceSearchValueParser(requestContextAccessor, instanceConfig, ResourceIdPolicy.Standard);

            _codeSystemResolver = new CodeSystemResolver(modelInfoProvider);
            await _codeSystemResolver.StartAsync(CancellationToken.None);

            var compartmentDefManager = new CompartmentDefinitionManager(modelInfoProvider);
            await compartmentDefManager.StartAsync(CancellationToken.None);
            _compartmentIndexer = new CompartmentIndexer(compartmentDefManager);

            var supportedSearchParameterDefinitionManager = new SupportedSearchParameterDefinitionManager(_searchParameterDefinitionManager);
            var refResolver = new LightweightReferenceToElementResolver(_referenceSearchValueParser, modelInfoProvider);
            var firelyIndexer = new TypedElementSearchIndexer(
                supportedSearchParameterDefinitionManager,
                converterManager,
                refResolver,
                modelInfoProvider,
                new FirelyFhirPathProvider(),
                NullLogger<TypedElementSearchIndexer>.Instance);

            var claimsExtractor = Substitute.For<IClaimsExtractor>();
            claimsExtractor.Extract().Returns(Array.Empty<KeyValuePair<string, string>>());

            _firelyWrapperFactory = new ResourceWrapperFactory(
                new RawResourceFactory(new FhirJsonSerializer()),
                requestContextAccessor,
                firelyIndexer,
                claimsExtractor,
                _compartmentIndexer,
                _searchParameterDefinitionManager,
                Deserializers.ResourceDeserializer);

            _firelyParser = new FirelyImportResourceParser(
                new FhirJsonParser(new ParserSettings { PermissiveParsing = true }),
                _firelyWrapperFactory,
                ResourceIdPolicy.Standard);

            var firelyWithIgnixaFhirPathIndexer = new TypedElementSearchIndexer(
                supportedSearchParameterDefinitionManager,
                converterManager,
                refResolver,
                modelInfoProvider,
                new IgnixaFhirPathProvider(_schemaContext),
                NullLogger<TypedElementSearchIndexer>.Instance);

            var firelyWithIgnixaFhirPathWrapperFactory = new ResourceWrapperFactory(
                new RawResourceFactory(new FhirJsonSerializer()),
                requestContextAccessor,
                firelyWithIgnixaFhirPathIndexer,
                claimsExtractor,
                _compartmentIndexer,
                _searchParameterDefinitionManager,
                Deserializers.ResourceDeserializer);

            _firelyWithIgnixaFhirPathParser = new FirelyImportResourceParser(
                new FhirJsonParser(new ParserSettings { PermissiveParsing = true }),
                firelyWithIgnixaFhirPathWrapperFactory,
                ResourceIdPolicy.Standard);

            var ignixaConverterManager = new IgnixaElementToSearchValueConverterManager(
                _codeSystemResolver,
                _referenceSearchValueParser,
                modelInfoProvider);
            var ignixaRefResolver = new IgnixaLightweightReferenceResolver(_referenceSearchValueParser, modelInfoProvider, _schemaContext);
            var ignixaIndexer = new IgnixaElementSearchIndexer(
                supportedSearchParameterDefinitionManager,
                ignixaConverterManager,
                ignixaRefResolver,
                _schemaContext,
                NullLogger<IgnixaElementSearchIndexer>.Instance);

            _ignixaParser = new IgnixaImportResourceParser(
                _schemaContext,
                ignixaIndexer,
                _compartmentIndexer,
                _searchParameterDefinitionManager,
                requestContextAccessor,
                claimsExtractor,
                ResourceIdPolicy.Standard);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        [Fact]
        public void GivenAllEmbeddedVersionSamples_WhenParsedForImport_ThenFirelyAndIgnixaMatchExactly()
        {
            List<(string Name, string Json)> corpus = LoadEmbeddedValidImportCorpus();
            Assert.NotEmpty(corpus);

            int totalIndicesCompared = 0;
            int totalCompartmentsCompared = 0;
            var failures = new List<string>();

            foreach ((string name, string json) in corpus)
            {
                Exception ex = Record.Exception(() =>
                {
                    ImportResource firely = _firelyParser.Parse(1, 0, json.Length, json, ImportMode.IncrementalLoad);
                    ImportResource ignixa = _ignixaParser.Parse(1, 0, json.Length, json, ImportMode.IncrementalLoad);

                    AssertImportResourceParity(name, firely, ignixa, allowKnownStu3CapitalizedAsFix: true);

                    if (_modelInfoProvider.Version == FhirSpecification.Stu3)
                    {
                        ImportResource firelyIgnixaFp = _firelyWithIgnixaFhirPathParser.Parse(1, 0, json.Length, json, ImportMode.IncrementalLoad);
                        AssertImportResourceParity(name + "[vs-L1-IgnixaFhirPath]", firelyIgnixaFp, ignixa, allowKnownStu3CapitalizedAsFix: false);
                    }

                    totalIndicesCompared += firely.ResourceWrapper.SearchIndices.Count;
                    totalCompartmentsCompared += CountCompartmentIds(firely.ResourceWrapper.CompartmentIndices);
                });

                if (ex is not null)
                {
                    string firstLine = ex.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? ex.GetType().Name;
                    failures.Add($"{name}: {ex.GetType().Name}: {firstLine}");
                }
            }

            _output.WriteLine(
                $"Embedded HL7 corpus ({ModelInfoProvider.Instance.Version}): " +
                $"{corpus.Count - failures.Count}/{corpus.Count} matched ({totalIndicesCompared} search indices, {totalCompartmentsCompared} compartment refs, {failures.Count} diffs).");
            string failureSummary = $"[{ModelInfoProvider.Instance.Version}] {failures.Count}/{corpus.Count} embedded resources failed parity:\n" +
                string.Join("\n", failures.Take(30));
            Assert.True(failures.Count == 0, failureSummary);
            Assert.True(totalIndicesCompared > 50, $"Expected >50 search indices across embedded corpus, got {totalIndicesCompared}.");
        }

        [Fact]
        public void GivenEdgeCaseResourceCorpus_WhenParsedForImport_ThenFirelyAndIgnixaMatchExactly()
        {
            List<(string Name, string Json, ImportMode Mode)> cases = BuildEdgeCaseCorpus();
            Assert.NotEmpty(cases);

            int totalIndicesCompared = 0;
            foreach ((string name, string json, ImportMode mode) in cases)
            {
                ImportResource firely = _firelyParser.Parse(7, 128, json.Length, json, mode);
                ImportResource ignixa = _ignixaParser.Parse(7, 128, json.Length, json, mode);

                AssertImportResourceParity(name, firely, ignixa, allowKnownStu3CapitalizedAsFix: true);

                if (_modelInfoProvider.Version == FhirSpecification.Stu3)
                {
                    ImportResource firelyIgnixaFp = _firelyWithIgnixaFhirPathParser.Parse(7, 128, json.Length, json, mode);
                    AssertImportResourceParity(name + "[vs-L1-IgnixaFhirPath]", firelyIgnixaFp, ignixa, allowKnownStu3CapitalizedAsFix: false);
                }

                totalIndicesCompared += firely.ResourceWrapper.SearchIndices.Count;
            }

            _output.WriteLine(
                $"Verified {cases.Count} edge-case resources ({ModelInfoProvider.Instance.Version}): " +
                $"{totalIndicesCompared} search indices, 0 diffs.");
        }

        [Fact]
        public void GivenIgnixa0682ElementProbe_WhenInspectingNativeElement_ThenReportExactSemantics()
        {
            const string obsJson = """
                {
                  "resourceType": "Observation",
                  "id": "probe-1",
                  "status": "final",
                  "code": {
                    "coding": [{ "system": "http://loinc.org", "code": "29463-7", "display": "Body Weight" }],
                    "text": "Weight"
                  },
                  "effectiveDateTime": "2024-06-15T10:30:00Z",
                  "valueQuantity": {
                    "value": 72.5,
                    "unit": "kg",
                    "system": "http://unitsofmeasure.org",
                    "code": "kg"
                  },
                  "extension": [{
                    "url": "http://example.org/ext",
                    "valueCode": "abc"
                  }]
                }
                """;

            ResourceJsonNode node = JsonSourceNodeFactory.Parse<ResourceJsonNode>(obsJson);
            IElement root = node.ToElement(_schemaContext.Schema);

            IElement status = root.Children("status").Single();
            IElement eff = root.Children("effective").FirstOrDefault();
            IElement effDt = root.Children("effectiveDateTime").FirstOrDefault();
            IElement valQ = root.Children("value").FirstOrDefault();
            IElement valQTyped = root.Children("valueQuantity").FirstOrDefault();
            IElement ext = root.Children("extension").Single();
            IElement extVal = ext.Children("value").FirstOrDefault();
            IElement extValCode = ext.Children("valueCode").FirstOrDefault();

            var evalCtx = new global::Ignixa.FhirPath.Evaluation.FhirEvaluationContext
            {
                Schema = _schemaContext.Schema,
                Resource = root,
                RootResource = root,
            };
            var evaluator = new FhirPathEvaluator();
            var parser = new global::Ignixa.FhirPath.Parser.FhirPathParser(preserveTrivia: false);
            List<IElement> fpValQty = evaluator.Evaluate(root, parser.Parse("Observation.value.ofType(Quantity)"), evalCtx).ToList();
            List<IElement> fpValAsQty = evaluator.Evaluate(root, parser.Parse("(Observation.value as Quantity)"), evalCtx).ToList();
            List<IElement> fpEffDt = evaluator.Evaluate(root, parser.Parse("Observation.effective"), evalCtx).ToList();

            _output.WriteLine($"root: Name={root.Name}, InstanceType={root.InstanceType}, Location={root.Location}");
            _output.WriteLine($"status: Name={status.Name}, InstanceType={status.InstanceType}, Location={status.Location}, Value={status.Value} ({status.Value?.GetType().Name})");
            _output.WriteLine($"Children('effective')={eff?.Name}/{eff?.InstanceType}/{eff?.Location}/{eff?.Value?.GetType().Name} | Children('effectiveDateTime')={effDt?.Name}/{effDt?.InstanceType}");
            _output.WriteLine($"Children('value')={valQ?.Name}/{valQ?.InstanceType}/{valQ?.Location} | Children('valueQuantity')={valQTyped?.Name}/{valQTyped?.InstanceType}");
            if (valQ is not null)
            {
                IElement qVal = valQ.Children("value").SingleOrDefault();
                _output.WriteLine($"  valueQuantity.value: Name={qVal?.Name}, InstanceType={qVal?.InstanceType}, Value={qVal?.Value} ({qVal?.Value?.GetType().Name})");
            }

            _output.WriteLine($"ext.Children('value')={extVal?.Name}/{extVal?.InstanceType}/{extVal?.Value} | ext.Children('valueCode')={extValCode?.Name}/{extValCode?.InstanceType}");
            _output.WriteLine($"FP ofType(Quantity) count={fpValQty.Count} ({fpValQty.FirstOrDefault()?.InstanceType}); (value as Quantity) count={fpValAsQty.Count}; effective count={fpEffDt.Count}");

            const string patJson = """
                {
                  "resourceType": "Patient",
                  "id": "pat-probe",
                  "meta": { "lastUpdated": "2024-06-15T10:30:00.123+02:00" },
                  "active": true,
                  "multipleBirthInteger": 2,
                  "birthDate": "1985-07"
                }
                """;
            IElement pat = JsonSourceNodeFactory.Parse<ResourceJsonNode>(patJson).ToElement(_schemaContext.Schema);
            IElement active = pat.Children("active").Single();
            IElement mbInt = pat.Children("multipleBirth").Single();
            IElement bDate = pat.Children("birthDate").Single();
            IElement lastUpd = pat.Children("meta").Single().Children("lastUpdated").Single();
            _output.WriteLine($"active={active.Value} ({active.Value?.GetType().Name}) type={active.InstanceType}");
            _output.WriteLine($"multipleBirth={mbInt.Value} ({mbInt.Value?.GetType().Name}) type={mbInt.InstanceType}");
            _output.WriteLine($"birthDate={bDate.Value} ({bDate.Value?.GetType().Name}) type={bDate.InstanceType}");
            _output.WriteLine($"lastUpdated={lastUpd.Value} ({lastUpd.Value?.GetType().Name}) type={lastUpd.InstanceType}");
            _output.WriteLine($"effectiveDateTime={eff?.Value} ({eff?.Value?.GetType().Name}) type={eff?.InstanceType}");

            Assert.Equal("Observation", root.InstanceType);
            Assert.Equal("final", status.Value);
        }

        private void AssertImportResourceParity(string caseName, ImportResource firely, ImportResource ignixa, bool allowKnownStu3CapitalizedAsFix = false)
        {
            Assert.Equal(firely.Index, ignixa.Index);
            Assert.Equal(firely.Offset, ignixa.Offset);
            Assert.Equal(firely.Length, ignixa.Length);
            Assert.Equal(firely.KeepLastUpdated, ignixa.KeepLastUpdated);
            Assert.Equal(firely.KeepVersion, ignixa.KeepVersion);
            Assert.Equal(firely.IsDeleted, ignixa.IsDeleted);

            ResourceWrapper fw = firely.ResourceWrapper;
            ResourceWrapper iw = ignixa.ResourceWrapper;

            Assert.Equal(fw.ResourceId, iw.ResourceId);
            Assert.Equal(fw.Version, iw.Version);
            Assert.Equal(fw.ResourceTypeName, iw.ResourceTypeName);
            Assert.Equal(fw.IsDeleted, iw.IsDeleted);
            Assert.Equal(fw.SearchParameterHash, iw.SearchParameterHash);
            Assert.Equal(fw.RawResource.Format, iw.RawResource.Format);
            Assert.Equal(fw.RawResource.IsMetaSet, iw.RawResource.IsMetaSet);

            // Timestamps can differ only when InitialLoad/missing lastUpdated stamps Clock.UtcNow between the two calls.
            if (firely.KeepLastUpdated)
            {
                Assert.Equal(fw.LastModified, iw.LastModified);
            }

            // Raw JSON parity (masking lastUpdated only when freshly stamped by Clock.UtcNow)
            JsonNode fJson = JsonNode.Parse(fw.RawResource.Data);
            JsonNode iJson = JsonNode.Parse(iw.RawResource.Data);
            if (!firely.KeepLastUpdated)
            {
                MaskLastUpdated(fJson);
                MaskLastUpdated(iJson);
            }

            Assert.True(
                JsonNode.DeepEquals(fJson, iJson),
                $"[{caseName}] RawResource.Data JSON mismatch.\nFirely: {fw.RawResource.Data}\nIgnixa: {iw.RawResource.Data}");

            // Prove Ignixa's persisted JSON is readable back by Firely FhirJsonParser without error.
            Resource roundTrip = _firelyJsonParser.Parse<Resource>(iw.RawResource.Data);
            Assert.Equal(fw.ResourceTypeName, roundTrip.TypeName);
            Assert.Equal(fw.ResourceId, roundTrip.Id);

            // Search indices deep parity (including IsMin, IsMax, OverlongResourceIdLength, MaxResourceIdLength).
            List<string> firelyKeys = FormatSearchIndices(fw.SearchIndices, !firely.KeepLastUpdated);
            List<string> ignixaKeys = FormatSearchIndices(iw.SearchIndices, !ignixa.KeepLastUpdated);

            if (!firelyKeys.SequenceEqual(ignixaKeys))
            {
                List<string> onlyFirely = SubtractMultiset(firelyKeys, ignixaKeys);
                List<string> onlyIgnixa = SubtractMultiset(ignixaKeys, firelyKeys);

                // In STU3, HL7's search-parameters.json contains capitalized primitive casts such as
                // Patient.deceased.as(DateTime) and Observation.value.as(String) (fixed to lowercase in R4+).
                // Firely 5.x Hl7.FhirPath evaluates those case-sensitively and returns empty, whereas
                // Ignixa.FhirPath (both L1 FhirSdkProvider:FhirPath=Ignixa and our native indexer) matches
                // the FHIR primitive type as intended. Verify: (1) zero missing Firely entries, (2) every
                // extra Ignixa entry belongs to such an STU3 capitalized .as(...) SearchParameter, and
                // (3) exact 0-diff parity against FirelyImportResourceParser + L1 IgnixaFhirPathProvider.
                bool allowedStu3FhirPathFix =
                    allowKnownStu3CapitalizedAsFix &&
                    _modelInfoProvider.Version == FhirSpecification.Stu3 &&
                    onlyFirely.Count == 0 &&
                    onlyIgnixa.Count > 0 &&
                    onlyIgnixa.All(IsKnownStu3CapitalizedAsExpressionEntry);

                if (!allowedStu3FhirPathFix)
                {
                    Assert.Fail(
                        $"[{caseName}] SearchIndices mismatch (Firely={firelyKeys.Count}, Ignixa={ignixaKeys.Count}).\n" +
                        $"Only in Firely ({onlyFirely.Count}):\n  {string.Join("\n  ", onlyFirely.Take(20))}\n" +
                        $"Only in Ignixa ({onlyIgnixa.Count}):\n  {string.Join("\n  ", onlyIgnixa.Take(20))}");
                }
            }

            // Compartment indices parity.
            AssertCompartmentParity(caseName, fw.CompartmentIndices, iw.CompartmentIndices);
        }

        private bool IsKnownStu3CapitalizedAsExpressionEntry(string formattedKey)
        {
            int pipeIndex = formattedKey.IndexOf('|', StringComparison.Ordinal);
            if (pipeIndex <= 0)
            {
                return false;
            }

            string url = formattedKey[..pipeIndex];
            if (!_searchParameterDefinitionManager.TryGetSearchParameter(url, out SearchParameterInfo sp) ||
                string.IsNullOrEmpty(sp.Expression))
            {
                return false;
            }

            return sp.Expression.Contains(".as(String)", StringComparison.Ordinal) ||
                sp.Expression.Contains(".as(DateTime)", StringComparison.Ordinal) ||
                sp.Expression.Contains(".as(Date)", StringComparison.Ordinal) ||
                sp.Expression.Contains(".as(Uri)", StringComparison.Ordinal);
        }

        private static void AssertCompartmentParity(string caseName, CompartmentIndices firely, CompartmentIndices ignixa)
        {
            AssertSetEqual(caseName, "Device", firely?.DeviceCompartmentEntry, ignixa?.DeviceCompartmentEntry);
            AssertSetEqual(caseName, "Encounter", firely?.EncounterCompartmentEntry, ignixa?.EncounterCompartmentEntry);
            AssertSetEqual(caseName, "Patient", firely?.PatientCompartmentEntry, ignixa?.PatientCompartmentEntry);
            AssertSetEqual(caseName, "Practitioner", firely?.PractitionerCompartmentEntry, ignixa?.PractitionerCompartmentEntry);
            AssertSetEqual(caseName, "RelatedPerson", firely?.RelatedPersonCompartmentEntry, ignixa?.RelatedPersonCompartmentEntry);
        }

        private static void AssertSetEqual(
            string caseName,
            string compartmentName,
            IReadOnlyCollection<string> firely,
            IReadOnlyCollection<string> ignixa)
        {
            string[] f = (firely ?? Array.Empty<string>()).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            string[] i = (ignixa ?? Array.Empty<string>()).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            Assert.True(
                f.SequenceEqual(i, StringComparer.OrdinalIgnoreCase),
                $"[{caseName}] Compartment '{compartmentName}' mismatch. Firely=[{string.Join(",", f)}], Ignixa=[{string.Join(",", i)}]");
        }

        private static List<string> FormatSearchIndices(IReadOnlyCollection<SearchIndexEntry> entries, bool maskLastUpdated)
        {
            var result = new List<string>(entries.Count);
            foreach (SearchIndexEntry entry in entries)
            {
                string valStr = maskLastUpdated && entry.SearchParameter.Code == KnownQueryParameterNames.LastUpdated
                    ? "<lastUpdated>"
                    : FormatSearchValue(entry.Value);

                string sortFlags = entry.Value is ISupportSortSearchValue sortable
                    ? $"[min={sortable.IsMin},max={sortable.IsMax}]"
                    : string.Empty;

                result.Add($"{entry.SearchParameter.Url}|{entry.SearchParameter.Code}|{valStr}{sortFlags}");
            }

            result.Sort(StringComparer.Ordinal);
            return result;
        }

        private static string FormatSearchValue(ISearchValue value)
        {
            return value switch
            {
                CompositeSearchValue c => $"Composite({string.Join(" $ ", c.Components.Select(comp => "[" + string.Join(",", comp.Select(FormatSearchValue).OrderBy(s => s, StringComparer.Ordinal)) + "]"))})",
                ReferenceSearchValue r => $"Ref({r.Kind}|{r.BaseUri}|{r.ResourceType}|{r.ResourceId}|overlong={r.OverlongResourceIdLength}|max={r.MaxResourceIdLength})",
                TokenSearchValue t => $"Token({t.System}|{t.Code}|{t.Text})",
                QuantitySearchValue q => string.Create(CultureInfo.InvariantCulture, $"Qty({q.System}|{q.Code}|{q.Low}|{q.High})"),
                NumberSearchValue n => string.Create(CultureInfo.InvariantCulture, $"Num({n.Low}|{n.High})"),
                DateTimeSearchValue d => $"Date({d.Start:O}..{d.End:O})",
                StringSearchValue s => $"Str({s.String})",
                UriSearchValue u => $"Uri({u.Uri}|canonical={u.IsCanonical})",
                _ => $"{value.GetType().Name}({value})",
            };
        }

        private static List<string> SubtractMultiset(List<string> source, List<string> subtract)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string s in subtract)
            {
                counts[s] = counts.TryGetValue(s, out int c) ? c + 1 : 1;
            }

            var diff = new List<string>();
            foreach (string s in source)
            {
                if (counts.TryGetValue(s, out int c) && c > 0)
                {
                    counts[s] = c - 1;
                }
                else
                {
                    diff.Add(s);
                }
            }

            return diff;
        }

        private static void MaskLastUpdated(JsonNode node)
        {
            if (node is JsonObject obj && obj["meta"] is JsonObject meta && meta.ContainsKey("lastUpdated"))
            {
                meta["lastUpdated"] = "<masked>";
            }
        }

        private static int CountCompartmentIds(CompartmentIndices c)
        {
            if (c == null)
            {
                return 0;
            }

            return (c.DeviceCompartmentEntry?.Count ?? 0)
                + (c.EncounterCompartmentEntry?.Count ?? 0)
                + (c.PatientCompartmentEntry?.Count ?? 0)
                + (c.PractitionerCompartmentEntry?.Count ?? 0)
                + (c.RelatedPersonCompartmentEntry?.Count ?? 0);
        }

        private List<(string Name, string Json)> LoadEmbeddedValidImportCorpus()
        {
            Assembly testCommonAssembly = typeof(EmbeddedResourceManager).Assembly;
            string versionFolder = ModelInfoProvider.Instance.Version switch
            {
                FhirSpecification.Stu3 => ".TestFiles.Stu3.",
                FhirSpecification.R4 => ".TestFiles.R4.",
                FhirSpecification.R4B => ".TestFiles.R4B.",
                FhirSpecification.R5 => ".TestFiles.R5.",
                _ => ".TestFiles.Normative.",
            };

            string[] names = testCommonAssembly.GetManifestResourceNames()
                .Where(n => n.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                            (n.Contains(versionFolder, StringComparison.Ordinal) ||
                             (ModelInfoProvider.Instance.Version != FhirSpecification.Stu3 && n.Contains(".TestFiles.Normative.", StringComparison.Ordinal))))
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();

            var seenShortNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var corpus = new List<(string Name, string Json)>();

            // Version-specific files take precedence over Normative files with the same file name.
            IEnumerable<string> ordered = names
                .OrderByDescending(n => n.Contains(versionFolder, StringComparison.Ordinal))
                .ThenBy(n => n, StringComparer.Ordinal);

            foreach (string manifestName in ordered)
            {
                if (manifestName.Contains(".indexes.json", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Bundle-", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Invalid", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Missing", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Wrong", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("BadSyntax", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("LegacyRawReindexJobRecord", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("ResourceWrapperNoVersion", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("UnknownElements", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Expand-ValueSets", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Includes-TestResources", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("SearchDataBatch", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Smart", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string shortName = manifestName[(manifestName.LastIndexOf('.', manifestName.Length - 6) + 1)..];
                if (!seenShortNames.Add(shortName))
                {
                    continue;
                }

                using Stream stream = testCommonAssembly.GetManifestResourceStream(manifestName);
                using var reader = new StreamReader(stream);
                string raw = reader.ReadToEnd();

                JsonObject obj;
                try
                {
                    obj = JsonNode.Parse(raw) as JsonObject;
                }
                catch (System.Text.Json.JsonException)
                {
                    continue;
                }

                if (obj is null)
                {
                    continue;
                }

                string rt = obj["resourceType"]?.GetValue<string>();
                if (string.IsNullOrEmpty(rt) || rt == "Bundle" || rt == "Parameters" || !ModelInfoProvider.Instance.IsKnownResource(rt))
                {
                    continue;
                }

                // Ensure valid id and deterministic past lastUpdated so $import accepts the resource.
                if (string.IsNullOrWhiteSpace(obj["id"]?.GetValue<string>()))
                {
                    obj["id"] = $"sample-{corpus.Count + 1}";
                }

                if (obj["meta"] is JsonObject meta && meta["lastUpdated"] is not null)
                {
                    // Avoid future timestamps in static examples.
                    meta["lastUpdated"] = "2024-01-15T12:00:00.000Z";
                }

                string normalized = obj.ToJsonString();

                // Skip any example that Firely itself cannot import for this FHIR version.
                if (Record.Exception(() => _firelyParser.Parse(1, 0, normalized.Length, normalized, ImportMode.IncrementalLoad)) != null)
                {
                    continue;
                }

                corpus.Add((shortName, normalized));
            }

            return corpus;
        }

        private List<(string Name, string Json, ImportMode Mode)> BuildEdgeCaseCorpus()
        {
            var cases = new List<(string Name, string Json, ImportMode Mode)>
            {
                (
                    "Patient-FullConverters-Incremental",
                    """
                    {
                      "resourceType": "Patient",
                      "id": "pat-edge-1",
                      "meta": {
                        "versionId": "3",
                        "lastUpdated": "2024-05-01T10:20:30.456Z",
                        "profile": ["http://hl7.org/fhir/us/core/StructureDefinition/us-core-patient|6.1.0"],
                        "security": [{"system": "http://terminology.hl7.org/CodeSystem/v3-Confidentiality", "code": "R", "display": "restricted"}],
                        "tag": [{"system": "http://example.org/tag", "code": "vip", "display": "VIP"}]
                      },
                      "identifier": [
                        {"system": "http://hospital.example.org/mrn", "value": "MRN-12345", "type": {"text": "Medical Record Number"}},
                        {"value": "NO-SYS-99"}
                      ],
                      "active": true,
                      "name": [
                        {"use": "official", "text": "Dr. Jane M. Doe Jr.", "family": "Doe", "given": ["Jane", "Marie"], "prefix": ["Dr."], "suffix": ["Jr."]}
                      ],
                      "telecom": [
                        {"system": "phone", "value": "555-0100", "use": "home"},
                        {"system": "email", "value": "jane.doe@example.org", "use": "work"}
                      ],
                      "gender": "female",
                      "birthDate": "1985-07",
                      "deceasedDateTime": "2024-04-01T08:15:00+02:00",
                      "address": [
                        {"line": ["123 Main St", "Apt 4B"], "city": "Seattle", "district": "King", "state": "WA", "postalCode": "98101", "country": "USA", "text": "123 Main St Seattle WA"}
                      ],
                      "communication": [
                        {"language": {"coding": [{"system": "urn:ietf:bcp:47", "code": "en-US", "display": "English"}], "text": "English"}},
                        {"language": {"coding": [{"system": "urn:ietf:bcp:47", "code": "es", "display": "Spanish"}], "text": "Espanol"}}
                      ],
                      "generalPractitioner": [
                        {"reference": "Practitioner/prac-1"},
                        {"reference": "Organization/org-1"}
                      ],
                      "managingOrganization": {"reference": "Organization/org-main"}
                    }
                    """,
                    ImportMode.IncrementalLoad),
                (
                    "Observation-Composites-Quantity-Period-Range-Contained",
                    """
                    {
                      "resourceType": "Observation",
                      "id": "obs-edge-1",
                      "meta": {"versionId": "2", "lastUpdated": "2024-05-02T11:00:00Z"},
                      "contained": [
                        {"resourceType": "Patient", "id": "p-contained", "active": true}
                      ],
                      "status": "final",
                      "category": [{"coding": [{"system": "http://terminology.hl7.org/CodeSystem/observation-category", "code": "vital-signs"}]}],
                      "code": {"coding": [{"system": "http://loinc.org", "code": "85354-9", "display": "Blood pressure panel"}], "text": "BP"},
                      "subject": {"reference": "Patient/pat-edge-1"},
                      "effectivePeriod": {"start": "2024-05-01T09:00:00Z", "end": "2024-05-01T10:00:00Z"},
                      "issued": "2024-05-01T10:05:00.123Z",
                      "performer": [{"reference": "#p-contained"}, {"reference": "urn:uuid:11111111-1111-1111-1111-111111111111"}, {"reference": "Practitioner/prac-1"}],
                      "component": [
                        {
                          "code": {"coding": [{"system": "http://loinc.org", "code": "8480-6"}]},
                          "valueQuantity": {"value": 120.5, "unit": "mmHg", "system": "http://unitsofmeasure.org", "code": "mm[Hg]"}
                        },
                        {
                          "code": {"coding": [{"system": "http://loinc.org", "code": "8462-4"}]},
                          "valueRange": {
                            "low": {"value": 70, "system": "http://unitsofmeasure.org", "code": "mm[Hg]"},
                            "high": {"value": 85, "system": "http://unitsofmeasure.org", "code": "mm[Hg]"}
                          }
                        },
                        {
                          "code": {"coding": [{"system": "http://loinc.org", "code": "8462-4-str"}]},
                          "valueString": "normal"
                        }
                      ]
                    }
                    """,
                    ImportMode.IncrementalLoad),
                (
                    "Observation-InitialLoad-NoMeta",
                    """
                    {
                      "resourceType": "Observation",
                      "id": "obs-init-1",
                      "status": "preliminary",
                      "code": {"coding": [{"system": "http://loinc.org", "code": "29463-7"}]},
                      "subject": {"reference": "Patient/pat-edge-1"},
                      "effectiveDateTime": "2024-05-02",
                      "valueQuantity": {"value": 68.4, "unit": "kg", "system": "http://unitsofmeasure.org", "code": "kg"}
                    }
                    """,
                    ImportMode.InitialLoad),
                (
                    "Patient-SoftDeleted",
                    $$"""
                    {
                      "resourceType": "Patient",
                      "id": "pat-soft-del-1",
                      "meta": {
                        "versionId": "5",
                        "lastUpdated": "2024-05-03T12:00:00Z",
                        "extension": [{
                          "url": "{{KnownFhirPaths.AzureSoftDeletedExtensionUrl}}",
                          "valueCode": "soft-deleted"
                        }]
                      },
                      "name": [{"family": "DeletedFamily"}],
                      "generalPractitioner": [{"reference": "Practitioner/prac-99"}]
                    }
                    """,
                    ImportMode.IncrementalLoad),
                (
                    "Observation-OverlongReferenceId",
                    """
                    {
                      "resourceType": "Observation",
                      "id": "obs-overlong-1",
                      "meta": {"versionId": "1", "lastUpdated": "2024-05-04T12:00:00Z"},
                      "status": "final",
                      "code": {"coding": [{"system": "http://loinc.org", "code": "29463-7"}]},
                      "subject": {"reference": "Patient/abcdefghijklmnopqrstuvwxyz0123456789abcdefghijklmnopqrstuvwxyz0123456789EXTRA"}
                    }
                    """,
                    ImportMode.IncrementalLoad),
                (
                    "Condition-OnsetAge-ClinicalStatus",
                    """
                    {
                      "resourceType": "Condition",
                      "id": "cond-edge-1",
                      "meta": {"versionId": "1", "lastUpdated": "2024-05-06T12:00:00Z"},
                      "code": {"coding": [{"system": "http://snomed.info/sct", "code": "38341003", "display": "Hypertension"}]},
                      "subject": {"reference": "Patient/pat-edge-1"},
                      "onsetAge": {"value": 42, "unit": "yr", "system": "http://unitsofmeasure.org", "code": "a"}
                    }
                    """,
                    ImportMode.IncrementalLoad),
            };

            bool isR5 = ModelInfoProvider.Instance.Version == FhirSpecification.R5;
            string encounterJson = isR5
                ? """
                    {
                      "resourceType": "Encounter",
                      "id": "enc-edge-1",
                      "meta": {"versionId": "1", "lastUpdated": "2024-05-05T12:00:00Z"},
                      "status": "completed",
                      "subject": {"reference": "Patient/pat-edge-1"},
                      "participant": [{"actor": {"reference": "Practitioner/prac-1"}}],
                      "actualPeriod": {"start": "2024-05-05T08:00:00Z"}
                    }
                    """
                : """
                    {
                      "resourceType": "Encounter",
                      "id": "enc-edge-1",
                      "meta": {"versionId": "1", "lastUpdated": "2024-05-05T12:00:00Z"},
                      "status": "finished",
                      "subject": {"reference": "Patient/pat-edge-1"},
                      "participant": [{"individual": {"reference": "Practitioner/prac-1"}}],
                      "period": {"start": "2024-05-05T08:00:00Z"}
                    }
                    """;

            cases.Add(("Encounter-ResolvePractitioner-PeriodOpenEnd", encounterJson, ImportMode.IncrementalLoad));

            if (isR5)
            {
                cases.Add((
                    "R5-MedicationRequest-CodeableReference",
                    """
                    {
                      "resourceType": "MedicationRequest",
                      "id": "medreq-r5-1",
                      "meta": {"versionId": "1", "lastUpdated": "2024-05-07T12:00:00Z"},
                      "status": "active",
                      "intent": "order",
                      "medication": {
                        "concept": {"coding": [{"system": "http://www.nlm.nih.gov/research/umls/rxnorm", "code": "1049502"}], "text": "Oxycodone"},
                        "reference": {"reference": "Medication/med-1"}
                      },
                      "subject": {"reference": "Patient/pat-edge-1"}
                    }
                    """,
                    ImportMode.IncrementalLoad));
            }

            return cases;
        }
    }
}
