// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hl7.Fhir.Introspection;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Hl7.Fhir.Utility;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Ignixa;
using Microsoft.Health.Fhir.Ignixa.Features.Persistence;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Shared.Core.UnitTests.Features.Persistence
{
    /// <summary>
    /// Differential parity tests comparing zero-Firely <see cref="IgnixaResourceJsonWriter"/> against
    /// Firely <see cref="RawResourceFactory"/> across all embedded HL7 sample resources and edge cases.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Import)]
    public class IgnixaResourceJsonWriterTests
    {
        private readonly ITestOutputHelper _output;
        private readonly IgnixaSchemaContext _schemaContext;
        private readonly FhirJsonParser _firelyParser;
        private readonly RawResourceFactory _firelyRawFactory;

        public IgnixaResourceJsonWriterTests(ITestOutputHelper output)
        {
            _output = output;
            var modelInfoProvider = new VersionSpecificModelInfoProvider();
            ModelInfoProvider.SetProvider(modelInfoProvider);
            _schemaContext = new IgnixaSchemaContext(modelInfoProvider);
#pragma warning disable CS0618 // Match FhirModule's parser settings
            _firelyParser = new FhirJsonParser(new ParserSettings { PermissiveParsing = true, TruncateDateTimeToDate = true });
#pragma warning restore CS0618
            _firelyRawFactory = new RawResourceFactory(new FhirJsonSerializer());
        }

        [Fact]
        public void GivenAllEmbeddedVersionSamples_WhenWrittenByIgnixaResourceJsonWriter_ThenMatchesFirelyRawResourceFactory()
        {
            List<(string Name, string Json)> samples = LoadEmbeddedSamples();
            Assert.NotEmpty(samples);

            var failures = new List<string>();
            foreach ((string name, string rawJson) in samples)
            {
                Exception ex = Record.Exception(() =>
                {
                    Resource firelyPoco = _firelyParser.Parse<Resource>(rawJson);
                    RawResource firelyRaw = _firelyRawFactory.Create(firelyPoco.ToResourceElement(), keepMeta: true, keepVersion: true);

                    using JsonDocument doc = JsonDocument.Parse(rawJson);
                    string ignixaJson = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema);

                    JsonNode fNode = JsonNode.Parse(firelyRaw.Data);
                    JsonNode iNode = JsonNode.Parse(ignixaJson);
                    string diff = FindFirstJsonDiff("$", fNode, iNode);
                    Assert.True(
                        diff is null,
                        $"[{name}] JSON mismatch at {diff}");

                    // Confirm Firely can read back every written resource cleanly.
                    Resource roundTrip = _firelyParser.Parse<Resource>(ignixaJson);
                    Assert.Equal(firelyPoco.TypeName, roundTrip.TypeName);
                });

                if (ex is not null)
                {
                    string firstLine = ex.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? ex.GetType().Name;
                    failures.Add($"{name}: {ex.GetType().Name}: {firstLine}");
                }
            }

            _output.WriteLine($"IgnixaResourceJsonWriter ({ModelInfoProvider.Instance.Version}): {samples.Count - failures.Count}/{samples.Count} embedded samples matched with 0 diffs.");
            string message = $"[{ModelInfoProvider.Instance.Version}] {failures.Count}/{samples.Count} failed:\n" + string.Join("\n", failures.Take(25));
            Assert.True(failures.Count == 0, message);
        }

        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, false)]
        public void GivenMetaVersionOptions_WhenWritten_ThenMatchesFirelyRawResourceFactory(bool keepMeta, bool keepVersion)
        {
            const string json = """
                {
                  "resourceType": "Patient",
                  "id": "pat-meta-1",
                  "meta": {
                    "versionId": "7",
                    "lastUpdated": "2024-06-15T10:30:00.123000+02:00",
                    "tag": [{"system": "http://example.org", "code": "t1"}]
                  },
                  "active": true
                }
                """;

            Resource poco = _firelyParser.Parse<Resource>(json);
            RawResource firelyRaw = _firelyRawFactory.Create(poco.ToResourceElement(), keepMeta, keepVersion);

            using JsonDocument doc = JsonDocument.Parse(json);
            string versionOverride = keepMeta && !keepVersion ? "1" : null;
            string ignixaJson = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema, versionIdOverride: versionOverride, omitVersionId: !keepMeta);

            Assert.True(
                JsonNode.DeepEquals(JsonNode.Parse(firelyRaw.Data), JsonNode.Parse(ignixaJson)),
                $"keepMeta={keepMeta}, keepVersion={keepVersion}\nFirely: {firelyRaw.Data}\nIgnixa: {ignixaJson}");
        }

        [Fact]
        public void GivenPrimitiveExtensionsEmptyObjectsAndDecimalPrecision_WhenWritten_ThenMatchesFirely()
        {
            const string json = """
                {
                  "resourceType": "Patient",
                  "id": "pat-prim-1",
                  "meta": {"versionId": "1", "lastUpdated": "2024-05-01T12:00:00Z"},
                  "active": true,
                  "_active": {"id": "a1", "extension": [{"url": "http://example.org/ext", "valueString": "v"}]},
                  "name": [
                    {"given": ["Alice", null, "Cara"], "_given": [null, {"extension": [{"url": "http://example.org/da", "valueCode": "unknown"}]}, null]},
                    {}
                  ],
                  "birthDate": "1990-02-28"
                }
                """;

            Resource poco = _firelyParser.Parse<Resource>(json);
            RawResource firelyRaw = _firelyRawFactory.Create(poco.ToResourceElement(), keepMeta: true, keepVersion: true);

            using JsonDocument doc = JsonDocument.Parse(json);
            string ignixaJson = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema);

            Assert.True(
                JsonNode.DeepEquals(JsonNode.Parse(firelyRaw.Data), JsonNode.Parse(ignixaJson)),
                $"Firely: {firelyRaw.Data}\nIgnixa: {ignixaJson}");
        }

        [Fact]
        public void GivenWhitespaceBase64DecimalAndTruncatedDate_WhenWritten_ThenMatchesFirely()
        {
            const string patientJson = """
                {
                  "resourceType": "Patient",
                  "id": "pat-edge-1",
                  "name": [{"family": "  Smith  ", "given": ["Alice", "", "  Bob  "]}],
                  "birthDate": "1990-01-15T10:30:00Z",
                  "photo": [{"contentType": "text/plain", "data": "SGVs\nbG8g V29ybGQ="}]
                }
                """;

            const string obsJson = """
                {
                  "resourceType": "Observation",
                  "id": "obs-dec-1",
                  "status": "final",
                  "code": {"coding": [{"system": "http://loinc.org", "code": "29463-7"}]},
                  "valueQuantity": {"value": 72.50, "unit": "kg"}
                }
                """;

            foreach (string json in new[] { patientJson, obsJson })
            {
                Resource poco = _firelyParser.Parse<Resource>(json);
                RawResource firelyRaw = _firelyRawFactory.Create(poco.ToResourceElement(), keepMeta: true, keepVersion: true);

                using JsonDocument doc = JsonDocument.Parse(json);
                string ignixaJson = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema);

                string diff = FindFirstJsonDiff("$", JsonNode.Parse(firelyRaw.Data), JsonNode.Parse(ignixaJson));
                Assert.True(diff is null, $"Edge case mismatch at {diff}\nFirely: {firelyRaw.Data}\nIgnixa: {ignixaJson}");
            }
        }

        [Theory]
        [InlineData("""{"resourceType":"Patient","id":"p1","birthDate":"2023-02-29"}""")] // non-leap year Feb 29
        [InlineData("""{"resourceType":"Patient","id":"p1","active":"not-a-bool"}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","multipleBirthInteger":"abc"}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","unknownNonEmptyField":"bad"}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","unknownNullArray":[null]}""")]
        [InlineData("""{"resourceType":"NoSuchResource","id":"p1"}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","deceasedBoolean":true,"deceasedDateTime":"2024-01-01"}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","photo":[{"data":"SGVsbG9="}]}""")] // invalid base64 padding bits
        [InlineData("""{"resourceType":"Patient","id":"p1","_active":true}""")] // malformed scalar companion
        [InlineData("""{"resourceType":"Patient","id":"p1","birthDate":"1990-01-01","_birthDate":"bad"}""")] // malformed scalar companion alongside value
        [InlineData("""{"resourceType":"Patient","id":"p1","birthDate":{"id":"1"},"_birthDate":{"id":"2"}}""")] // conflicting metadata
        [InlineData("""{"resourceType":"Observation","id":"o1","status":"final","code":{"text":"x"},"valueQuantity":{"value":"+1e2"}}""")] // leading plus / exponent rejected
        public void GivenInvalidPrimitivesOrStructure_WhenWritten_ThenThrowsFormatException(string json)
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            Assert.Throws<FormatException>(() => IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema));
        }

        [Fact]
        public void GivenNestedInvalidElement_WhenWritten_ThenFormatExceptionIncludesElementPath()
        {
            const string json = """
                {
                  "resourceType": "Patient",
                  "id": "p1",
                  "name": [
                    { "family": "Ok", "given": ["A"] },
                    { "family": "Ok2", "given": ["B", "C", ["nested"]] }
                  ]
                }
                """;

            using JsonDocument doc = JsonDocument.Parse(json);
            FormatException ex = Assert.Throws<FormatException>(() => IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema));

            Assert.Contains("Patient.name[1].given[2]", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenDateTimeInDateField_WhenTruncateDateTimeToDateToggled_ThenMatchesFirelyAndSetsDivergedFlag()
        {
            const string json = """{"resourceType":"Patient","id":"p1","birthDate":"1990-01-15T10:30:00Z"}""";

            using JsonDocument doc = JsonDocument.Parse(json);

            // When truncation is disabled, both Firely and Ignixa reject a dateTime literal in a date field.
            var nonTruncatingFirely = new FhirJsonParser(new ParserSettings { PermissiveParsing = true });
            Assert.NotNull(Record.Exception(() => nonTruncatingFirely.Parse<Resource>(json)));
            Assert.Throws<FormatException>(() => IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema, truncateDateTimeToDate: false));

            // When truncation is enabled, dateTime is truncated to date and diverged is set.
            string truncated = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema, out bool diverged, truncateDateTimeToDate: true);
            Assert.True(diverged);
            Assert.Contains("\"birthDate\":\"1990-01-15\"", truncated, StringComparison.Ordinal);

            using JsonDocument cleanDoc = JsonDocument.Parse("""{"resourceType":"Patient","id":"p1","active":true,"birthDate":"1990-01-15"}""");
            _ = IgnixaResourceJsonWriter.Write(cleanDoc.RootElement, _schemaContext.Schema, out bool cleanDiverged);
            Assert.False(cleanDiverged);
        }

        [Fact]
        public void GivenMissingMetaWithOverrides_WhenWritten_ThenSynthesizesMetaWithoutSettingDiverged()
        {
            using JsonDocument doc = JsonDocument.Parse("""{"resourceType":"Patient","id":"p1"}""");

            string versionOnly = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema, versionIdOverride: "5");
            JsonObject parsed = JsonNode.Parse(versionOnly).AsObject();
            Assert.Equal("5", parsed["meta"]?["versionId"]?.GetValue<string>());

            string synthesized = IgnixaResourceJsonWriter.Write(
                doc.RootElement,
                _schemaContext.Schema,
                out bool metaDiverged,
                versionIdOverride: "9",
                lastUpdatedOverride: "2024-06-01T12:00:00.000+00:00");
            Assert.False(metaDiverged);
            JsonObject metaParsed = JsonNode.Parse(synthesized).AsObject();
            Assert.Equal("9", metaParsed["meta"]?["versionId"]?.GetValue<string>());
            Assert.Equal("2024-06-01T12:00:00.000+00:00", metaParsed["meta"]?["lastUpdated"]?.GetValue<string>());
        }

        [Theory]
        [InlineData("""{"resourceType":"Patient","id":"dup-1","gender":"male","gender":"female"}""")]
        [InlineData("""{"resourceType":"Patient","id":"dup-2","deceasedBoolean":true,"deceasedBoolean":false}""")]
        [InlineData("""{"resourceType":"Patient","id":"dup-3","_active":{"id":"a1"},"active":true,"active":false}""")]
        [InlineData("""{"resourceType":"Patient","id":"dup-4","name":[{"family":"First","family":"Last"}]}""")]
        [InlineData("""{"resourceType":"Patient","id":"dup-5","id":"dup-5-final","active":true}""")]
        [InlineData("""{"resourceType":"Patient","id":"dup-6","birthDate":"not-a-date","birthDate":"2020-01-01"}""")]
        [InlineData("""{"resourceType":"Patient","id":"dup-7","unknownField":"bad","unknownField":null}""")]
        [InlineData("""{"resourceType":"Patient","id":"dup-8","deceasedBoolean":true,"deceasedDateTime":"2020-01-01","deceasedBoolean":null}""")]
        [InlineData("""{"resourceType":"Patient","id":"dup-9","name":[{"family":123}],"name":[{"family":"Smith"}]}""")]
        public void GivenDuplicateJsonKeys_WhenWritten_ThenEmitsSingleLastWinsKeySetsDivergedAndMatchesFirely(string json)
        {
            Resource firelyPoco = _firelyParser.Parse<Resource>(json);
            RawResource firelyRaw = _firelyRawFactory.Create(firelyPoco.ToResourceElement(), keepMeta: true, keepVersion: true);

            using JsonDocument doc = JsonDocument.Parse(json);
            string ignixaJson = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema, out bool diverged);

            Assert.True(diverged);

            // Verify no duplicate property names remain in serialized output.
            AssertNoDuplicateJsonKeys(ignixaJson);

            string diff = FindFirstJsonDiff("$", JsonNode.Parse(firelyRaw.Data), JsonNode.Parse(ignixaJson));
            Assert.True(diff is null, $"Duplicate-key mismatch at {diff}\nFirely: {firelyRaw.Data}\nIgnixa: {ignixaJson}");
        }

        [Theory]
        [InlineData("""{"resourceType":"Observation","id":"num-1","status":"final","code":{"text":"x"},"valueQuantity":{"value":1e3,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-2","status":"final","code":{"text":"x"},"valueQuantity":{"value":1.5E-2,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-3","status":"final","code":{"text":"x"},"valueQuantity":{"value":-0.0,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-4","status":"final","code":{"text":"x"},"valueQuantity":{"value":72.50,"unit":"kg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-5","status":"final","code":{"text":"x"},"valueQuantity":{"value":1e-30,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-6","status":"final","code":{"text":"x"},"valueQuantity":{"value":1e-29,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-7","status":"final","code":{"text":"x"},"valueQuantity":{"value":-1e-29,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-8","status":"final","code":{"text":"x"},"valueQuantity":{"value":1e-28,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-9","status":"final","code":{"text":"x"},"valueQuantity":{"value":0e-5,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-10","status":"final","code":{"text":"x"},"valueQuantity":{"value":0.0e-5,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-11","status":"final","code":{"text":"x"},"valueQuantity":{"value":-0e-3,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-12","status":"final","code":{"text":"x"},"valueQuantity":{"value":1.00e-2,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-13","status":"final","code":{"text":"x"},"valueQuantity":{"value":1.500e+2,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"num-14","status":"final","code":{"text":"x"},"valueQuantity":{"value":0.000,"unit":"mg"}}""")]
        [InlineData("""{"resourceType":"Observation","id":"inst-1","status":"final","code":{"text":"x"},"issued":"2024-06-15T10:30:00Z"}""")]
        [InlineData("""{"resourceType":"Observation","id":"inst-2","status":"final","code":{"text":"x"},"issued":"2024-06-15T10:30:00.123000+02:00"}""")]
        [InlineData("""{"resourceType":"Observation","id":"inst-3","status":"final","code":{"text":"x"},"issued":"2024-06-15T10:30:00.123456+02:00"}""")]
        [InlineData("""{"resourceType":"Observation","id":"inst-4","status":"final","code":{"text":"x"},"issued":"2024-06-15T10:30:00.1234567+02:00"}""")]
        public void GivenScientificDecimalsNegativeZeroAndInstants_WhenWritten_ThenMatchesFirely(string json)
        {
            Resource firelyPoco = _firelyParser.Parse<Resource>(json);
            RawResource firelyRaw = _firelyRawFactory.Create(firelyPoco.ToResourceElement(), keepMeta: true, keepVersion: true);

            using JsonDocument doc = JsonDocument.Parse(json);
            string ignixaJson = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema, out _);

            string diff = FindFirstJsonDiff("$", JsonNode.Parse(firelyRaw.Data), JsonNode.Parse(ignixaJson));
            Assert.True(diff is null, $"Numeric/instant mismatch at {diff}\nFirely: {firelyRaw.Data}\nIgnixa: {ignixaJson}");

            // Also verify raw JSON token formatting (not just numeric equality in JsonNode.DeepEquals).
            using JsonDocument firelyDoc = JsonDocument.Parse(firelyRaw.Data);
            using JsonDocument ignixaDoc = JsonDocument.Parse(ignixaJson);
            if (firelyDoc.RootElement.TryGetProperty("valueQuantity", out JsonElement fv)
                && fv.TryGetProperty("value", out JsonElement fVal))
            {
                string iRaw = ignixaDoc.RootElement.GetProperty("valueQuantity").GetProperty("value").GetRawText();
                Assert.Equal(fVal.GetRawText(), iRaw);
            }

            if (firelyDoc.RootElement.TryGetProperty("issued", out JsonElement fIssued))
            {
                string iIssued = ignixaDoc.RootElement.GetProperty("issued").GetRawText();
                Assert.Equal(fIssued.GetRawText(), iIssued);
            }
        }

        [Theory]
        [InlineData("""{"resourceType":"Patient","id":"p1","gender":"foo"}""")] // invalid required-binding code
        [InlineData("""{"resourceType":"Observation","id":"o1","status":"Final","code":{"text":"x"}}""")] // wrong-case required-binding code
        [InlineData("""{"resourceType":"Patient","id":"p1","name":[{"use":"bogus","family":"Smith"}]}""")] // invalid required-binding code on complex type
        [InlineData("""{"resourceType":"Observation","id":"o1","status":"final","code":{"text":"x"},"valueQuantity":{"value":1,"comparator":"=="}}""")] // invalid Quantity.comparator
        [InlineData("""{"resourceType":"Bundle","id":"b1","type":"not-a-bundle-type"}""")] // invalid Bundle.type
        [InlineData("""{"resourceType":"SearchParameter","id":"sp1","url":"http://example.org/sp","name":"sp","status":"active","code":"x","base":["Patient","NotAResource"],"type":"string"}""")] // invalid code inside array
        [InlineData("""{"resourceType":"Patient","id":"p1","deceasedDateTime":"2020-01-01T12:00:60Z"}""")] // leap second rejected
        [InlineData("""{"resourceType":"Patient","id":"p1","birthDate":"2020-01-01T12:00:60Z"}""")] // leap second in date rejected even with truncation
        [InlineData("""{"resourceType":"Observation","id":"o1","status":"final","code":{"text":"x"},"issued":"2020-01-01T12:00:60Z"}""")] // leap second in instant rejected
        [InlineData("""{"resourceType":"Observation","id":"o1","status":"final","code":{"text":"x"},"valueTime":"12:00:60"}""")] // leap second in time rejected
        [InlineData("""{"resourceType":"Patient","id":"p1","deceasedDateTime":"0001-01-01T00:00:00+14:00"}""")] // DateTimeOffset UTC underflow
        [InlineData("""{"resourceType":"Patient","id":"p1","deceasedDateTime":"9999-12-31T23:59:59-14:00"}""")] // DateTimeOffset UTC overflow
        [InlineData("""{"resourceType":"Patient","id":"p1","deceasedDateTime":"9999-12-31T23:59:59.99999995Z"}""")] // fractional-second rounding past DateTimeOffset.MaxValue
        [InlineData("""{"resourceType":"Patient","id":"p1","birthDate":"9999-12-31T23:59:59.99999999Z"}""")] // fractional-second rounding overflow on truncated date
        public void GivenInvalidRequiredCodesLeapSecondsOrOutOfRangeTemporals_WhenWritten_ThenBothFirelyAndIgnixaReject(string json)
        {
            Assert.NotNull(Record.Exception(() => _firelyParser.Parse<Resource>(json)));

            using JsonDocument doc = JsonDocument.Parse(json);
            Assert.Throws<FormatException>(() => IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema));
        }

        [Fact]
        public void GivenAllRequiredBoundCodeElements_WhenComparedAgainstFirelyModel_ThenAllowedCodesMatchFirelyExactly()
        {
            IFhirSchemaProvider schema = _schemaContext.Schema;
            ModelInspector inspector = ModelInspector.ForAssembly(typeof(Patient).Assembly);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var mismatches = new List<string>();
            int checkedCount = 0;

            void Walk(IType type, ClassMapping mapping, string path)
            {
                if (type is null || mapping is null || !visited.Add($"{type.Info.Name}|{mapping.NativeType.FullName}"))
                {
                    return;
                }

                foreach (IType child in type.Children)
                {
                    if (child is not ITypeExtended meta || child.Info.IsChoiceElement)
                    {
                        continue;
                    }

                    string childName = child.Info.Name;
                    PropertyMapping prop = mapping.FindMappedElementByName(childName);
                    if (prop is null)
                    {
                        continue;
                    }

                    string childPath = $"{path}.{childName}";
                    IType target = meta.ContentReference is { Length: > 0 } contentRef
                        ? schema.GetTypeDefinition(contentRef.TrimStart('#'))
                        : meta.DefaultTypeName is "BackboneElement" or "BackboneType" or "Element"
                            && schema.GetTypeDefinition($"{type.Info.Name}.{childName}") is IType backbone
                            ? backbone
                            : meta.DefaultTypeName is null ? null : schema.GetTypeDefinition(meta.DefaultTypeName);

                    if (target is null)
                    {
                        continue;
                    }

                    if (string.Equals(target.Info.Name, "code", StringComparison.Ordinal))
                    {
                        FrozenSet<string> ignixaAllowed = IgnixaResourceJsonWriter.GetAllowedCodes(schema, type, childName);
                        Type implType = prop.ImplementingType;
                        Type enumType = implType is not null && implType.IsGenericType && implType.GetGenericTypeDefinition() == typeof(Code<>)
                            ? implType.GetGenericArguments()[0]
                            : null;

                        if (enumType is null)
                        {
                            if (ignixaAllowed is not null)
                            {
                                mismatches.Add($"{childPath}: Firely has no enum ({implType?.Name}) but Ignixa restricts to {ignixaAllowed.Count} codes");
                            }
                        }
                        else
                        {
                            checkedCount++;
                            HashSet<string> firelyCodes = Enum.GetValues(enumType)
                                .Cast<Enum>()
                                .Select(e => e.GetLiteral())
                                .Where(l => !string.IsNullOrEmpty(l))
                                .ToHashSet(StringComparer.Ordinal);

                            if (ignixaAllowed is null)
                            {
                                mismatches.Add($"{childPath}: Firely enforces Code<{enumType.Name}> ({firelyCodes.Count} codes) but Ignixa has no allowed set");
                            }
                            else
                            {
                                string[] missing = firelyCodes.Except(ignixaAllowed, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                                string[] extra = ignixaAllowed.Except(firelyCodes, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                                if (missing.Length > 0 || extra.Length > 0)
                                {
                                    mismatches.Add($"{childPath}: missing=[{string.Join(",", missing)}] extra=[{string.Join(",", extra)}]");
                                }
                            }
                        }
                    }
                    else if (prop.ImplementingType is not null)
                    {
                        ClassMapping childMapping = inspector.FindOrImportClassMapping(prop.ImplementingType);
                        if (childMapping is not null)
                        {
                            Walk(target, childMapping, childPath);
                        }
                    }
                }
            }

            foreach (string resourceName in schema.ResourceTypeNames)
            {
                IType resourceType = schema.GetTypeDefinition(resourceName);
                ClassMapping classMapping = inspector.FindClassMapping(resourceName);
                if (resourceType is not null && classMapping is not null)
                {
                    Walk(resourceType, classMapping, resourceName);
                }
            }

            Assert.True(checkedCount > 250, $"Expected to verify >250 Firely Code<T> elements, verified {checkedCount}");
            Assert.True(mismatches.Count == 0, $"Required-code parity mismatches ({mismatches.Count}):\n" + string.Join("\n", mismatches));
        }

        [Theory]
        [InlineData("""{"resourceType":"Patient","id":"p1","gender":""}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","gender":"   "}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","gender":" male "}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","telecom":[{"rank":0}]}""")]
        [InlineData("""{"resourceType":"Bundle","id":"b1","type":"collection","total":-1}""")]
        [InlineData("""{"resourceType":"Bundle","id":"b1","type":"subscription-notification"}""")]
        [InlineData("""{"resourceType":"OperationOutcome","id":"oo1","issue":[{"severity":"success","code":"success"}]}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","deceasedDateTime":"9999-12-31T23:59:59.99999994Z"}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","managingOrganization":[]}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","managingOrganization":[null]}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","managingOrganization":[[]]}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","managingOrganization":[null,{"reference":"Organization/1"}]}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","meta":[]}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","meta":[null]}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","meta":[[]]}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","meta":[null,{"profile":["http://example.org/p"]}]}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","meta":{"lastUpdated":null}}""")]
        public void GivenPermissiveEdgeCases_WhenWritten_ThenMatchesFirely(string json)
        {
            Resource firelyPoco = _firelyParser.Parse<Resource>(json);
            RawResource firelyRaw = _firelyRawFactory.Create(firelyPoco.ToResourceElement(), keepMeta: true, keepVersion: true);

            using JsonDocument doc = JsonDocument.Parse(json);
            string ignixaJson = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema);

            string diff = FindFirstJsonDiff("$", JsonNode.Parse(firelyRaw.Data), JsonNode.Parse(ignixaJson));
            Assert.True(diff is null, $"Permissive edge-case mismatch at {diff}\nFirely: {firelyRaw.Data}\nIgnixa: {ignixaJson}");
        }

        [Fact]
        public void GivenDeeplyNestedDuplicateKeys_WhenWritten_ThenCompletesInLinearTimeAndMatchesFirely()
        {
            // A duplicate key appearing AFTER a nested child at every level caused O(2^depth) rewinds
            // (2^29 = 536M visits on a ~3 KB payload) when duplicate detection happened mid-emission.
            const int depth = 29;
            string current = """{"url":"http://example.org/leaf","valueString":"ok"}""";
            for (int i = 0; i < depth; i++)
            {
                current = $$"""{"url":"http://example.org/lvl-{{i}}-old","extension":[{{current}}],"url":"http://example.org/lvl-{{i}}-new"}""";
            }

            string json = $$"""{"resourceType":"Patient","id":"dup-deep","extension":[{{current}}],"id":"dup-deep-final"}""";

            using JsonDocument doc = JsonDocument.Parse(json);
            Stopwatch sw = Stopwatch.StartNew();
            string ignixaJson = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema, out bool diverged);
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected linear-time duplicate resolution, took {sw.Elapsed}");
            Assert.True(diverged);
            AssertNoDuplicateJsonKeys(ignixaJson);

            Resource firelyPoco = _firelyParser.Parse<Resource>(json);
            RawResource firelyRaw = _firelyRawFactory.Create(firelyPoco.ToResourceElement(), keepMeta: true, keepVersion: true);
            string diff = FindFirstJsonDiff("$", JsonNode.Parse(firelyRaw.Data), JsonNode.Parse(ignixaJson));
            Assert.True(diff is null, $"Deep duplicate-key mismatch at {diff}");
        }

        [Fact]
        public void GivenLargePrimitiveExtensionArray_WhenWritten_ThenCompletesInLinearTime()
        {
            // Indexed JsonElement[i] lookup on arrays of objects is O(i), making large _given arrays O(N^2).
            const int count = 20_000;
            var sb = new StringBuilder((count * 12) + 64);
            sb.Append("""{"resourceType":"Patient","id":"p1","name":[{"_given":[""");
            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append("""{"id":"a"}""");
            }

            sb.Append("]}]}");

            using JsonDocument doc = JsonDocument.Parse(sb.ToString());
            Stopwatch sw = Stopwatch.StartNew();
            string ignixaJson = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema);
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected linear-time primitive extension array emission, took {sw.Elapsed}");
            Assert.StartsWith("""{"resourceType":"Patient","id":"p1","name":[{"_given":[{"id":"a"}""", ignixaJson, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("2024-06-15T10:30:00Z", false)]
        [InlineData("2024-06-15T10:30:00+02:00", false)]
        [InlineData("2024-06-15T10:30:00-05:00", false)]
        [InlineData("2024-06-15T10:30:00.123Z", false)]
        [InlineData("2024-06-15T10:30:00.123+00:00", false)]
        [InlineData("2024-06-15T10:30:00.123000+02:00", false)]
        [InlineData("2024-06-15T10:30:00.1234567+02:00", false)]
        [InlineData(" 2024-06-15T10:30:00Z ", true)]
        public void GivenInstantLiterals_WhenWritten_ThenDivergedFlagAndOutputMatchFirely(string instant, bool expectedDiverged)
        {
            string json = $$"""{"resourceType":"Observation","id":"obs-inst","status":"final","code":{"text":"x"},"issued":"{{instant}}"}""";

            Resource firelyPoco = _firelyParser.Parse<Resource>(json);
            RawResource firelyRaw = _firelyRawFactory.Create(firelyPoco.ToResourceElement(), keepMeta: true, keepVersion: true);

            using JsonDocument doc = JsonDocument.Parse(json);
            string ignixaJson = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema, out bool diverged);

            Assert.Equal(expectedDiverged, diverged);
            string diff = FindFirstJsonDiff("$", JsonNode.Parse(firelyRaw.Data), JsonNode.Parse(ignixaJson));
            Assert.True(diff is null, $"Instant mismatch at {diff}\nFirely: {firelyRaw.Data}\nIgnixa: {ignixaJson}");
        }

        [Theory]
        [InlineData("LoneHigh", """{"resourceType":"Patient","id":"p-sur-1","name":[{"family":"bad\uD83Dchar"}]}""")]
        [InlineData("LoneLow", """{"resourceType":"Patient","id":"p-sur-2","name":[{"family":"bad\uDE00char"}]}""")]
        [InlineData("SwappedPair", """{"resourceType":"Patient","id":"p-sur-3","name":[{"family":"\uDE00\uD83D"}]}""")]
        [InlineData("TrailingHigh", """{"resourceType":"Patient","id":"p-sur-4","name":[{"family":"abc\uD800"}]}""")]
        [InlineData("HighHighLow", """{"resourceType":"Patient","id":"p-sur-5","name":[{"family":"\uD83D\uD83D\uDE00"}]}""")]
        [InlineData("ValidPair", """{"resourceType":"Patient","id":"p-sur-6","name":[{"family":"ok\uD83D\uDE00end"}]}""")]
        public void GivenSurrogateEscapesInStrings_WhenWritten_ThenReplacesLoneSurrogatesLikeFirely(string caseName, string json)
        {
            Resource firelyPoco = _firelyParser.Parse<Resource>(json);
            RawResource firelyRaw = _firelyRawFactory.Create(firelyPoco.ToResourceElement(), keepMeta: true, keepVersion: true);

            using JsonDocument doc = JsonDocument.Parse(json);
            string ignixaJson = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema);

            string diff = FindFirstJsonDiff("$", JsonNode.Parse(firelyRaw.Data), JsonNode.Parse(ignixaJson));
            Assert.True(diff is null, $"[{caseName}] Surrogate mismatch at {diff}\nFirely: {firelyRaw.Data}\nIgnixa: {ignixaJson}");
        }

        [Fact]
        public void GivenNonAsciiStringsWithSpecialCharsAtVectorBoundaries_WhenWritten_ThenMatchesFirely()
        {
            string[] scripts =
            {
                "患者の経過記録：血圧および心拍数は安定しています。",
                "سجل متابعة المريض ضغط الدم ومعدل النبض مستقر",
                "Evolución clínica del paciente con señal estable",
                "Emoji \U0001F600 mixed with ASCII and 日本語",
            };

            string[] specials = { "\"", "\\", "\n", "\t", "\u001f", "\u0085", "\u2028", "\u2029", "<script>&" };
            int[] offsets = { 0, 1, 7, 8, 15, 16, 31, 32, 63, 64 };

            foreach (string script in scripts)
            {
                var sb = new StringBuilder(256);
                while (sb.Length < 128)
                {
                    sb.Append(script);
                }

                string baseText = sb.ToString();
                for (int i = 0; i < offsets.Length; i++)
                {
                    int pos = offsets[i];
                    if (pos < baseText.Length && char.IsLowSurrogate(baseText[pos]))
                    {
                        pos++;
                    }

                    string special = specials[i % specials.Length];
                    string text = baseText.Insert(pos, special);
                    string encoded = JsonEncodedText.Encode(text).ToString();

                    string cleanJson = $$"""{"resourceType":"Patient","id":"p-uni-{{i}}","name":[{"family":"{{encoded}}"}]}""";
                    string divergedJson = $$"""{"resourceType":"Patient","id":"p-uni-d-{{i}}","name":[{"family":"{{encoded}}","given":[" padded "]}]}""";

                    foreach (string json in new[] { cleanJson, divergedJson })
                    {
                        Resource firelyPoco = _firelyParser.Parse<Resource>(json);
                        RawResource firelyRaw = _firelyRawFactory.Create(firelyPoco.ToResourceElement(), keepMeta: true, keepVersion: true);

                        using JsonDocument doc = JsonDocument.Parse(json);
                        string ignixaJson = IgnixaResourceJsonWriter.Write(doc.RootElement, _schemaContext.Schema);

                        string diff = FindFirstJsonDiff("$", JsonNode.Parse(firelyRaw.Data), JsonNode.Parse(ignixaJson));
                        Assert.True(diff is null, $"Vector-boundary mismatch at offset {pos} ({diff})");
                    }
                }
            }
        }

        private static void AssertNoDuplicateJsonKeys(string json)
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            CheckElement(doc.RootElement, "$");

            static void CheckElement(JsonElement element, string path)
            {
                if (element.ValueKind == JsonValueKind.Object)
                {
                    var keys = new HashSet<string>(StringComparer.Ordinal);
                    foreach (JsonProperty prop in element.EnumerateObject())
                    {
                        Assert.True(keys.Add(prop.Name), $"Duplicate JSON key '{prop.Name}' emitted at {path}.");
                        CheckElement(prop.Value, $"{path}.{prop.Name}");
                    }
                }
                else if (element.ValueKind == JsonValueKind.Array)
                {
                    int i = 0;
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        CheckElement(item, $"{path}[{i++}]");
                    }
                }
            }
        }

        private static string FindFirstJsonDiff(string path, JsonNode expected, JsonNode actual)
        {
            if (expected is null && actual is null)
            {
                return null;
            }

            if (expected is null || actual is null)
            {
                return $"{path}: expected={expected?.ToJsonString() ?? "null"}, actual={actual?.ToJsonString() ?? "null"}";
            }

            if (expected is JsonObject eo && actual is JsonObject ao)
            {
                foreach ((string key, JsonNode ev) in eo)
                {
                    if (!ao.TryGetPropertyValue(key, out JsonNode av))
                    {
                        return $"{path}.{key}: missing in Ignixa (Firely={ev?.ToJsonString()})";
                    }

                    string child = FindFirstJsonDiff($"{path}.{key}", ev, av);
                    if (child is not null)
                    {
                        return child;
                    }
                }

                foreach ((string key, JsonNode av) in ao)
                {
                    if (!eo.ContainsKey(key))
                    {
                        return $"{path}.{key}: extra in Ignixa (Ignixa={av?.ToJsonString()})";
                    }
                }

                return null;
            }

            if (expected is JsonArray ea && actual is JsonArray aa)
            {
                if (ea.Count != aa.Count)
                {
                    return $"{path}: array length Firely={ea.Count} vs Ignixa={aa.Count}";
                }

                for (int i = 0; i < ea.Count; i++)
                {
                    string child = FindFirstJsonDiff($"{path}[{i}]", ea[i], aa[i]);
                    if (child is not null)
                    {
                        return child;
                    }
                }

                return null;
            }

            if (!JsonNode.DeepEquals(expected, actual))
            {
                return $"{path}: Firely={expected.ToJsonString()} vs Ignixa={actual.ToJsonString()}";
            }

            return null;
        }

        private List<(string Name, string Json)> LoadEmbeddedSamples()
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
                .OrderByDescending(n => n.Contains(versionFolder, StringComparison.Ordinal))
                .ThenBy(n => n, StringComparer.Ordinal)
                .ToArray();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var samples = new List<(string Name, string Json)>();

            foreach (string manifestName in names)
            {
                if (manifestName.Contains(".indexes.json", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Invalid", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Missing", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("Wrong", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("BadSyntax", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("LegacyRawReindexJobRecord", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("ResourceWrapperNoVersion", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("UnknownElements", StringComparison.OrdinalIgnoreCase) ||
                    manifestName.Contains("SearchDataBatch", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string shortName = manifestName[(manifestName.LastIndexOf('.', manifestName.Length - 6) + 1)..];
                if (!seen.Add(shortName))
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

                string rt = obj?["resourceType"]?.GetValue<string>();
                if (string.IsNullOrEmpty(rt) || !ModelInfoProvider.Instance.IsKnownResource(rt))
                {
                    continue;
                }

                if (Record.Exception(() =>
                {
                    Resource p = _firelyParser.Parse<Resource>(raw);
                    _ = _firelyRawFactory.Create(p.ToResourceElement(), keepMeta: true, keepVersion: true);
                }) != null)
                {
                    continue;
                }

                samples.Add((shortName, raw));
            }

            return samples;
        }
    }
}
