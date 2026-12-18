// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Text.Json.Nodes;
using Hl7.Fhir.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Core.Features.Security;
using Microsoft.Health.Fhir.Core;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Compartment;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.FirelySdk.Features.Operations.Import;
using Microsoft.Health.Fhir.Ignixa;
using Microsoft.Health.Fhir.Ignixa.Features.Operations.Import;
using Microsoft.Health.Fhir.Ignixa.Features.Search;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Shared.Core.UnitTests.Features.Operations.Import
{
    /// <summary>
    /// Parity tests that assert the Firely and Ignixa <see cref="IImportResourceParser"/> implementations
    /// behave equivalently for the $import operation across all supported FHIR versions.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Import)]
    public class ImportResourceParserParityTests
    {
        private readonly IImportResourceParser _firelyParser;
        private readonly IImportResourceParser _ignixaParser;
        private readonly ResourceWrapperFactory _wrapperFactory;
        private readonly RequestContextAccessor<IFhirRequestContext> _requestContextAccessor;
        private readonly IIgnixaElementSearchIndexer _ignixaSearchIndexer;
        private readonly ICompartmentIndexer _compartmentIndexer;
        private readonly ISearchParameterDefinitionManager _searchParameterDefinitionManager;
        private readonly IClaimsExtractor _claimsExtractor;

        public ImportResourceParserParityTests()
        {
            _requestContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            _requestContextAccessor.RequestContext.Method.Returns("PUT");
            _requestContextAccessor.RequestContext.Uri.Returns(new Uri("https://unittest/Patient/123"));

            _ignixaSearchIndexer = Substitute.For<IIgnixaElementSearchIndexer>();
            _ignixaSearchIndexer.Extract(Arg.Any<global::Ignixa.Abstractions.IElement>()).Returns(Array.Empty<SearchIndexEntry>());
            _compartmentIndexer = Substitute.For<ICompartmentIndexer>();
            _searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
            _claimsExtractor = Substitute.For<IClaimsExtractor>();

            _wrapperFactory = new ResourceWrapperFactory(
                new RawResourceFactory(new FhirJsonSerializer()),
                _requestContextAccessor,
                Substitute.For<ISearchIndexer>(),
                _claimsExtractor,
                _compartmentIndexer,
                _searchParameterDefinitionManager,
                Deserializers.ResourceDeserializer);

            _firelyParser = new FirelyImportResourceParser(new FhirJsonParser(), _wrapperFactory, ResourceIdPolicy.Standard);
            _ignixaParser = new IgnixaImportResourceParser(
                new IgnixaSchemaContext(new VersionSpecificModelInfoProvider()),
                _ignixaSearchIndexer,
                _compartmentIndexer,
                _searchParameterDefinitionManager,
                _requestContextAccessor,
                _claimsExtractor,
                ResourceIdPolicy.Standard);
        }

        [Fact]
        public void GivenValidResource_WhenParsed_ThenProvidersProduceEquivalentImportMetadata()
        {
            const string json = """
                {
                  "resourceType": "Patient",
                  "id": "patient-1",
                  "meta": {
                    "versionId": "7",
                    "lastUpdated": "2026-01-02T03:04:05.123Z"
                  },
                  "active": true
                }
                """;

            ImportResource firely = _firelyParser.Parse(4, 10, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(4, 10, json.Length, json, ImportMode.IncrementalLoad);

            Assert.Equal(firely.Index, ignixa.Index);
            Assert.Equal(firely.Offset, ignixa.Offset);
            Assert.Equal(firely.Length, ignixa.Length);
            Assert.Equal(firely.KeepLastUpdated, ignixa.KeepLastUpdated);
            Assert.Equal(firely.KeepVersion, ignixa.KeepVersion);
            Assert.Equal(firely.IsDeleted, ignixa.IsDeleted);
            Assert.Equal(firely.ResourceWrapper.ResourceId, ignixa.ResourceWrapper.ResourceId);
            Assert.Equal(firely.ResourceWrapper.Version, ignixa.ResourceWrapper.Version);
            Assert.Equal(firely.ResourceWrapper.ResourceTypeName, ignixa.ResourceWrapper.ResourceTypeName);
            Assert.Equal(firely.ResourceWrapper.LastModified, ignixa.ResourceWrapper.LastModified);

            JsonNode firelyJson = JsonNode.Parse(firely.ResourceWrapper.RawResource.Data);
            JsonNode ignixaJson = JsonNode.Parse(ignixa.ResourceWrapper.RawResource.Data);

            string firelyLastUpdated = firelyJson["meta"]["lastUpdated"].GetValue<string>();
            string ignixaLastUpdated = ignixaJson["meta"]["lastUpdated"].GetValue<string>();
            Assert.Equal("2026-01-02T03:04:05.123+00:00", firelyLastUpdated);
            Assert.Equal(firelyLastUpdated, ignixaLastUpdated);
            Assert.True(JsonNode.DeepEquals(firelyJson, ignixaJson));
        }

        [Theory]
        [InlineData("valid-id", false)]
        [InlineData("a1B2c.3d4E5f-", false)]
        [InlineData("0123456789012345678901234567890123456789012345678901234567890123", false)] // 64 chars, valid
        [InlineData(null, true)]
        [InlineData("", true)]
        [InlineData("contains/slash", true)]
        [InlineData("01234567890123456789012345678901234567890123456789012345678901234", true)]
        public void GivenResourceIdCorpus_WhenParsed_ThenProvidersAgreeOnSuccessOrBadRequestException(string id, bool shouldThrow)
        {
            string json = id is null
                ? """{"resourceType":"Patient"}"""
                : $$"""{"resourceType":"Patient","id":"{{id}}"}""";

            Exception firely = Record.Exception(() => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));
            Exception ignixa = Record.Exception(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));

            Assert.Equal(shouldThrow, firely != null);
            Assert.Equal(shouldThrow, ignixa != null);

            if (shouldThrow)
            {
                Assert.IsType<BadRequestException>(firely);
                Assert.IsType<BadRequestException>(ignixa);
            }
        }

        [Theory]
        [InlineData(false, 64, true)]
        [InlineData(false, 65, false)]
        [InlineData(false, 128, false)]
        [InlineData(true, 64, true)]
        [InlineData(true, 65, true)]
        [InlineData(true, 128, true)]
        [InlineData(true, 129, false)]
        public void GivenTheLongResourceIdsFlag_WhenParsed_ThenBothProvidersApplyTheSelectedLimit(bool useLongResourceIds, int length, bool valid)
        {
            // Arrange
            var policy = ResourceIdPolicy.From(useLongResourceIds);
            var firelyParser = new FirelyImportResourceParser(new FhirJsonParser(), _wrapperFactory, policy);
            var ignixaParser = new IgnixaImportResourceParser(
                new IgnixaSchemaContext(new VersionSpecificModelInfoProvider()),
                _ignixaSearchIndexer,
                _compartmentIndexer,
                _searchParameterDefinitionManager,
                _requestContextAccessor,
                _claimsExtractor,
                policy);
            string id = new string('a', length);
            string json = $$"""{"resourceType":"Patient","id":"{{id}}"}""";

            // Act
            if (valid)
            {
                ImportResource firely = firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
                ImportResource ignixa = ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

                // Assert
                Assert.Equal(id, firely.ResourceWrapper.ResourceId);
                Assert.Equal(id, ignixa.ResourceWrapper.ResourceId);
            }
            else
            {
                // Assert
                Assert.Throws<BadRequestException>(() => firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));
                Assert.Throws<BadRequestException>(() => ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));
            }
        }

        [Fact]
        public void GivenInitialLoad_WhenParsed_ThenProvidersResetVersionAndLastUpdated()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "meta":{"versionId":"9","lastUpdated":"2020-01-01T00:00:00Z"}
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad);

            Assert.False(firely.KeepVersion);
            Assert.False(ignixa.KeepVersion);
            Assert.Equal("1", firely.ResourceWrapper.Version);
            Assert.Equal("1", ignixa.ResourceWrapper.Version);
            Assert.NotEqual(default, firely.ResourceWrapper.LastModified);
            Assert.NotEqual(default, ignixa.ResourceWrapper.LastModified);

            // Both providers truncate lastUpdated to millisecond precision; sub-millisecond ticks must be zero.
            Assert.Equal(0, firely.ResourceWrapper.LastModified.Ticks % TimeSpan.TicksPerMillisecond);
            Assert.Equal(0, ignixa.ResourceWrapper.LastModified.Ticks % TimeSpan.TicksPerMillisecond);
        }

        [Fact]
        public void GivenMissingMetaAndInvalidVersion_WhenParsedOnIncrementalLoad_ThenBothProvidersResetVersion()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-1"
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.False(firely.KeepVersion);
            Assert.False(ignixa.KeepVersion);
            Assert.False(firely.KeepLastUpdated);
            Assert.False(ignixa.KeepLastUpdated);
            Assert.Equal("1", firely.ResourceWrapper.Version);
            Assert.Equal("1", ignixa.ResourceWrapper.Version);
        }

        [Fact]
        public void GivenNonNumericVersionId_WhenParsedOnIncrementalLoad_ThenBothProvidersResetVersion()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "meta":{"versionId":"not-a-number","lastUpdated":"2020-01-01T00:00:00Z"}
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.False(firely.KeepVersion);
            Assert.False(ignixa.KeepVersion);
            Assert.Equal("1", firely.ResourceWrapper.Version);
            Assert.Equal("1", ignixa.ResourceWrapper.Version);
            Assert.Equal(firely.KeepLastUpdated, ignixa.KeepLastUpdated);
            Assert.Equal(firely.IsDeleted, ignixa.IsDeleted);
        }

        [Fact]
        public void GivenFutureLastUpdated_WhenParsed_ThenBothProvidersReject()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "meta":{"lastUpdated":"2999-01-01T00:00:00Z"}
                }
                """;

            Assert.Throws<NotSupportedException>(
                () => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));
            Assert.Throws<NotSupportedException>(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));
        }

        [Theory]
        [InlineData(ImportMode.InitialLoad, true)]
        [InlineData(ImportMode.IncrementalLoad, false)]
        public void GivenTopLevelConditionalReference_WhenParsed_ThenProvidersAgree(
            ImportMode importMode,
            bool shouldThrow)
        {
            const string json = """
                {
                  "resourceType":"Observation",
                  "id":"obs-1",
                  "subject":{"reference":"Patient?identifier=system|value"},
                  "status":"final",
                  "code":{"text":"test"}
                }
                """;

            Exception firely = Record.Exception(() => _firelyParser.Parse(0, 0, json.Length, json, importMode));
            Exception ignixa = Record.Exception(() => _ignixaParser.Parse(0, 0, json.Length, json, importMode));

            Assert.Equal(shouldThrow, firely != null);
            Assert.Equal(shouldThrow, ignixa != null);

            if (shouldThrow)
            {
                Assert.IsType<NotSupportedException>(firely);
                Assert.IsType<NotSupportedException>(ignixa);
            }
        }

        // Identifier-only and display-only references are valid FHIR (no "reference" string member at all).
        // Regression coverage for a real NullReferenceException: reading the reference field through
        // ReferenceJsonNode.Reference returns null (not empty string) when "reference" is absent, so the
        // conditional-reference check must treat null the same as "no conditional reference" rather than
        // dereferencing it directly.
        [Theory]
        [InlineData(ImportMode.InitialLoad)]
        [InlineData(ImportMode.IncrementalLoad)]
        public void GivenIdentifierOnlyReference_WhenParsed_ThenBothProvidersAllow(ImportMode importMode)
        {
            const string json = """
                {
                  "resourceType":"Observation",
                  "id":"obs-1",
                  "subject":{"identifier":{"system":"http://example.org","value":"123"}},
                  "status":"final",
                  "code":{"text":"test"}
                }
                """;

            Assert.Null(Record.Exception(() => _firelyParser.Parse(0, 0, json.Length, json, importMode)));
            Assert.Null(Record.Exception(() => _ignixaParser.Parse(0, 0, json.Length, json, importMode)));
        }

        [Theory]
        [InlineData(ImportMode.InitialLoad)]
        [InlineData(ImportMode.IncrementalLoad)]
        public void GivenDisplayOnlyReference_WhenParsed_ThenBothProvidersAllow(ImportMode importMode)
        {
            const string json = """
                {
                  "resourceType":"Observation",
                  "id":"obs-1",
                  "subject":{"display":"Some Patient"},
                  "status":"final",
                  "code":{"text":"test"}
                }
                """;

            Assert.Null(Record.Exception(() => _firelyParser.Parse(0, 0, json.Length, json, importMode)));
            Assert.Null(Record.Exception(() => _ignixaParser.Parse(0, 0, json.Length, json, importMode)));
        }

        // Regression coverage: a reference field present but not a JSON object at all (schema-invalid) must
        // not be silently skipped. Both providers must reject it even though the exact exception type differs.
        [Fact]
        public void GivenReferenceFieldIsNotAnObject_WhenParsedOnInitialLoad_ThenBothProvidersReject()
        {
            const string json = """
                {
                  "resourceType":"Observation",
                  "id":"obs-1",
                  "subject":"Patient/123",
                  "status":"final",
                  "code":{"text":"test"}
                }
                """;

            Assert.NotNull(Record.Exception(() => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad)));
            Assert.NotNull(Record.Exception(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad)));
        }

        // Documented validation difference: Firely (PermissiveParsing) tolerates a lone object where a
        // 0..* collection field (Patient.generalPractitioner) expects an array. Ignixa.Validation enforces
        // the FHIR JSON structure-array rule and rejects the lone object with FormatException.
        [Theory]
        [InlineData(ImportMode.InitialLoad)]
        [InlineData(ImportMode.IncrementalLoad)]
        public void GivenCollectionReferenceFieldAsLoneObject_WhenParsed_ThenFirelyAllowsAndIgnixaRejects(ImportMode importMode)
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "generalPractitioner":{"reference":"Practitioner/1"}
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, importMode);
            Assert.Equal("patient-1", firely.ResourceWrapper.ResourceId);

            Assert.Throws<FormatException>(() => _ignixaParser.Parse(0, 0, json.Length, json, importMode));
        }

        // Documented validation difference: Firely accepts the lone object permissively and then rejects
        // the conditional reference on InitialLoad with NotSupportedException; Ignixa rejects earlier
        // during FHIR structure-array validation with FormatException.
        [Fact]
        public void GivenCollectionReferenceFieldAsLoneObjectWithConditionalReference_WhenParsedOnInitialLoad_ThenBothProvidersRejectWithDistinctExceptions()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "generalPractitioner":{"reference":"Practitioner?identifier=system|value"}
                }
                """;

            Assert.Throws<NotSupportedException>(
                () => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
            Assert.Throws<FormatException>(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
        }

        [Fact]
        public void GivenCollectionReferenceArrayWithConditionalReference_WhenParsedOnInitialLoad_ThenBothProvidersReject()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "generalPractitioner":[
                    {"reference":"Practitioner/1"},
                    {"reference":"Practitioner?identifier=system|value"}
                  ]
                }
                """;

            Assert.Throws<NotSupportedException>(
                () => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
            Assert.Throws<NotSupportedException>(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
        }

        // Choice-type fields that the schema types as Reference ("medication[x]", R5 "Observation.value[x]")
        // serialize with the concrete type suffix (medicationReference / valueReference), so the conditional
        // reference check must map the "[x]" schema path to that JSON property name.
        [Fact]
        public void GivenChoiceTypeReferenceWithConditionalReference_WhenParsedOnInitialLoad_ThenBothProvidersReject()
        {
            string json = ModelInfoProvider.Version == FhirSpecification.R5
                ? """
                  {
                    "resourceType":"Observation",
                    "id":"obs-1",
                    "status":"final",
                    "code":{"text":"test"},
                    "valueReference":{"reference":"MolecularDefinition?identifier=system|value"}
                  }
                  """
                : """
                  {
                    "resourceType":"MedicationRequest",
                    "id":"mr-1",
                    "status":"active",
                    "intent":"order",
                    "subject":{"reference":"Patient/1"},
                    "medicationReference":{"reference":"Medication?code=system|value"}
                  }
                  """;

            Assert.Throws<NotSupportedException>(
                () => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
            Assert.Throws<NotSupportedException>(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
        }

        // Both providers recursively inspect contained resources and Bundle entries for conditional
        // references during InitialLoad and reject them with NotSupportedException.
        [Fact]
        public void GivenContainedConditionalReferenceDuringInitialLoad_WhenParsed_ThenBothProvidersReject()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "contained":[{
                    "resourceType":"Observation",
                    "id":"obs-1",
                    "subject":{"reference":"Patient?identifier=system|value"},
                    "status":"final",
                    "code":{"text":"test"}
                  }]
                }
                """;

            Assert.Throws<NotSupportedException>(
                () => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
            Assert.Throws<NotSupportedException>(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
        }

        [Fact]
        public void GivenContainedConditionalReferenceDuringIncrementalLoad_WhenParsed_ThenBothProvidersAllow()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "contained":[{
                    "resourceType":"Observation",
                    "id":"obs-1",
                    "subject":{"reference":"Patient?identifier=system|value"},
                    "status":"final",
                    "code":{"text":"test"}
                  }]
                }
                """;

            Assert.Null(Record.Exception(
                () => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad)));
            Assert.Null(Record.Exception(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad)));
        }

        [Fact]
        public void GivenBundleEntryConditionalReferenceDuringInitialLoad_WhenParsed_ThenBothProvidersReject()
        {
            const string json = """
                {
                  "resourceType":"Bundle",
                  "id":"bundle-1",
                  "type":"collection",
                  "entry":[{
                    "resource":{
                      "resourceType":"Observation",
                      "id":"obs-1",
                      "subject":{"reference":"Patient?identifier=system|value"},
                      "status":"final",
                      "code":{"text":"test"}
                    }
                  }]
                }
                """;

            Assert.Throws<NotSupportedException>(
                () => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
            Assert.Throws<NotSupportedException>(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
        }

        [Fact]
        public void GivenBundleEntryConditionalReferenceDuringIncrementalLoad_WhenParsed_ThenBothProvidersAllow()
        {
            const string json = """
                {
                  "resourceType":"Bundle",
                  "id":"bundle-1",
                  "type":"collection",
                  "entry":[{
                    "resource":{
                      "resourceType":"Observation",
                      "id":"obs-1",
                      "subject":{"reference":"Patient?identifier=system|value"},
                      "status":"final",
                      "code":{"text":"test"}
                    }
                  }]
                }
                """;

            Exception firely = Record.Exception(
                () => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));
            Exception ignixa = Record.Exception(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));

            Assert.Null(firely);
            Assert.Null(ignixa);
        }

        [Fact]
        public void GivenSoftDeletedResource_WhenParsed_ThenBothProvidersRemoveExtensionAndMarkDeleted()
        {
            string json = $$"""
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "meta":{
                    "extension":[{
                      "url":"{{KnownFhirPaths.AzureSoftDeletedExtensionUrl}}",
                      "valueString":"soft-deleted"
                    }]
                  }
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.True(firely.IsDeleted);
            Assert.True(ignixa.IsDeleted);
            Assert.DoesNotContain(
                KnownFhirPaths.AzureSoftDeletedExtensionUrl,
                firely.ResourceWrapper.RawResource.Data,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                KnownFhirPaths.AzureSoftDeletedExtensionUrl,
                ignixa.ResourceWrapper.RawResource.Data,
                StringComparison.Ordinal);
            Assert.DoesNotContain("soft-deleted", firely.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.DoesNotContain("soft-deleted", ignixa.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenSoftDeleteExtensionWithNonCanonicalValue_WhenParsed_ThenBothProvidersLeaveExtensionInPlace()
        {
            string json = $$"""
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "meta":{
                    "extension":[{
                      "url":"{{KnownFhirPaths.AzureSoftDeletedExtensionUrl}}",
                      "valueString":"other"
                    }]
                  }
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.False(firely.IsDeleted);
            Assert.False(ignixa.IsDeleted);
            Assert.Contains(
                KnownFhirPaths.AzureSoftDeletedExtensionUrl,
                firely.ResourceWrapper.RawResource.Data,
                StringComparison.Ordinal);
            Assert.Contains(
                KnownFhirPaths.AzureSoftDeletedExtensionUrl,
                ignixa.ResourceWrapper.RawResource.Data,
                StringComparison.Ordinal);
        }

        [Fact]
        public void GivenSoftDeleteExtensionWithMissingValue_WhenParsed_ThenBothProvidersLeaveExtensionInPlace()
        {
            string json = $$"""
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "meta":{
                    "extension":[{
                      "url":"{{KnownFhirPaths.AzureSoftDeletedExtensionUrl}}"
                    }]
                  }
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.False(firely.IsDeleted);
            Assert.False(ignixa.IsDeleted);
            Assert.Contains(
                KnownFhirPaths.AzureSoftDeletedExtensionUrl,
                firely.ResourceWrapper.RawResource.Data,
                StringComparison.Ordinal);
            Assert.Contains(
                KnownFhirPaths.AzureSoftDeletedExtensionUrl,
                ignixa.ResourceWrapper.RawResource.Data,
                StringComparison.Ordinal);
        }

        [Fact]
        public void GivenSoftDeleteExtensionUrlCasingDiffers_WhenParsed_ThenBothProvidersLeaveExtensionInPlace()
        {
            string differentCaseUrl = KnownFhirPaths.AzureSoftDeletedExtensionUrl.ToUpperInvariant();
            string json = $$"""
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "meta":{
                    "extension":[{
                      "url":"{{differentCaseUrl}}",
                      "valueString":"soft-deleted"
                    }]
                  }
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.False(firely.IsDeleted);
            Assert.False(ignixa.IsDeleted);
            Assert.Contains(differentCaseUrl, firely.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.Contains(differentCaseUrl, ignixa.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenMultipleSoftDeleteExtensionsWhereOneIsCanonical_WhenParsed_ThenBothProvidersRemoveAllMatchingUrlExtensions()
        {
            string json = $$"""
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "meta":{
                    "extension":[
                      {
                        "url":"{{KnownFhirPaths.AzureSoftDeletedExtensionUrl}}",
                        "valueString":"other"
                      },
                      {
                        "url":"{{KnownFhirPaths.AzureSoftDeletedExtensionUrl}}",
                        "valueString":"soft-deleted"
                      }
                    ]
                  }
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.True(firely.IsDeleted);
            Assert.True(ignixa.IsDeleted);
            Assert.DoesNotContain(
                KnownFhirPaths.AzureSoftDeletedExtensionUrl,
                firely.ResourceWrapper.RawResource.Data,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                KnownFhirPaths.AzureSoftDeletedExtensionUrl,
                ignixa.ResourceWrapper.RawResource.Data,
                StringComparison.Ordinal);
        }

        [Fact]
        public void GivenSoftDeleteExtensionUsesValueCode_WhenParsed_ThenBothProvidersRemoveExtensionAndMarkDeleted()
        {
            // The soft-deleted extension's value is polymorphic (value[x]). Firely's FHIRPath predicate compares
            // whichever value[x] element is present against the string literal "soft-deleted", and FHIRPath string
            // equality succeeds for any FHIR primitive that maps to the FHIRPath System.String type - which includes
            // "code", not just "string". valueCode is the shape reported by an actual soft-delete producer.
            string json = $$"""
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "meta":{
                    "extension":[{
                      "url":"{{KnownFhirPaths.AzureSoftDeletedExtensionUrl}}",
                      "valueCode":"soft-deleted"
                    }]
                  }
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.True(firely.IsDeleted);
            Assert.True(ignixa.IsDeleted);
            Assert.DoesNotContain(
                KnownFhirPaths.AzureSoftDeletedExtensionUrl,
                firely.ResourceWrapper.RawResource.Data,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                KnownFhirPaths.AzureSoftDeletedExtensionUrl,
                ignixa.ResourceWrapper.RawResource.Data,
                StringComparison.Ordinal);
        }

        [Fact]
        public void GivenMultipleSoftDeleteExtensionsWhereCanonicalUsesValueCode_WhenParsed_ThenBothProvidersRemoveAllMatchingUrlExtensions()
        {
            string json = $$"""
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "meta":{
                    "extension":[
                      {
                        "url":"{{KnownFhirPaths.AzureSoftDeletedExtensionUrl}}",
                        "valueString":"other"
                      },
                      {
                        "url":"{{KnownFhirPaths.AzureSoftDeletedExtensionUrl}}",
                        "valueCode":"soft-deleted"
                      }
                    ]
                  }
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.True(firely.IsDeleted);
            Assert.True(ignixa.IsDeleted);
            Assert.DoesNotContain(
                KnownFhirPaths.AzureSoftDeletedExtensionUrl,
                firely.ResourceWrapper.RawResource.Data,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                KnownFhirPaths.AzureSoftDeletedExtensionUrl,
                ignixa.ResourceWrapper.RawResource.Data,
                StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("{")]
        [InlineData("""{"resourceType":"NoSuchResource","id":"x"}""")]
        [InlineData("""{"resourceType":"DomainResource","id":"x"}""")]
        [InlineData("""{"resourceType":"Patient","id":"x","meta":42}""")]
        [InlineData("""{"resourceType":"Patient","id":"x","meta":{"lastUpdated":"not-a-timestamp"}}""")]
        [InlineData("""{"resourceType":"Patient","id":"x","meta":{"versionId":{"nested":1}}}""")]
        public void GivenInvalidResourceJson_WhenParsed_ThenNeitherProviderReturnsSuccess(string json)
        {
            Exception firely = Record.Exception(
                () => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));
            Exception ignixa = Record.Exception(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));

            Assert.NotNull(firely);
            Assert.NotNull(ignixa);
        }

        // Documented validation difference: Firely coerces numeric meta.versionId (123) to string "123";
        // Ignixa.Validation enforces the FHIR id primitive JSON string type and rejects with FormatException.
        [Fact]
        public void GivenNumericMetaVersionId_WhenParsedOnIncrementalLoad_ThenFirelyCoercesAndIgnixaRejects()
        {
            const string json = """{"resourceType":"Patient","id":"x","meta":{"versionId":123,"lastUpdated":"2024-06-01T12:00:00Z"}}""";

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            Assert.True(firely.KeepVersion);
            Assert.Equal("123", firely.ResourceWrapper.Version);

            Assert.Throws<FormatException>(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));
        }

        [Theory]
        [InlineData(ImportMode.InitialLoad, true)]
        [InlineData(ImportMode.IncrementalLoad, false)]
        public void GivenNestedBackboneConditionalReference_WhenParsed_ThenProvidersAgree(ImportMode importMode, bool shouldThrow)
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-link-1",
                  "link":[{
                    "other":{"reference":"Patient?identifier=http://example.org|123"},
                    "type":"seealso"
                  }]
                }
                """;

            Exception firely = Record.Exception(() => _firelyParser.Parse(0, 0, json.Length, json, importMode));
            Exception ignixa = Record.Exception(() => _ignixaParser.Parse(0, 0, json.Length, json, importMode));

            Assert.Equal(shouldThrow, firely != null);
            Assert.Equal(shouldThrow, ignixa != null);
            if (shouldThrow)
            {
                Assert.IsType<NotSupportedException>(firely);
                Assert.IsType<NotSupportedException>(ignixa);
            }
        }

        // Documented extension-removal difference: Firely trims whitespace around the extension URL when
        // both detecting and removing the soft-delete marker (IsDeleted=true, extension stripped, sibling kept).
        // Ignixa's FHIRPath IsSoftDeleted check detects it (IsDeleted=true), but
        // SourceNodeExtensions.RemoveExtension uses exact URL matching without trimming, so the
        // whitespace-padded soft-delete extension remains in Ignixa's serialized RawResource.Data.
        [Fact]
        public void GivenWhitespacePaddedSoftDeleteUrlWithSiblingExtension_WhenParsed_ThenFirelyStripsAndIgnixaKeepsUnstrippedExtension()
        {
            string json = $$"""
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "meta":{
                    "extension":[
                      {
                        "url":"  {{KnownFhirPaths.AzureSoftDeletedExtensionUrl}}  ",
                        "valueString":"soft-deleted"
                      },
                      {
                        "url":"http://example.org/other-ext",
                        "valueString":"keep-me"
                      }
                    ]
                  }
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            Assert.True(firely.IsDeleted);
            Assert.DoesNotContain(KnownFhirPaths.AzureSoftDeletedExtensionUrl, firely.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.Contains("http://example.org/other-ext", firely.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.Contains("keep-me", firely.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);

            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            Assert.True(ignixa.IsDeleted);
            Assert.Contains(KnownFhirPaths.AzureSoftDeletedExtensionUrl, ignixa.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.Contains("http://example.org/other-ext", ignixa.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.Contains("keep-me", ignixa.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("""{"url":"http://azurehealthcareapis.com/fhir/StructureDefinition/soft-deleted","valueString":"soft-deleted","valueTypo":"bad"}""")]
        [InlineData("""{"url":"http://azurehealthcareapis.com/fhir/StructureDefinition/soft-deleted","valueString":"soft-deleted","valueBoolean":true}""")]
        [InlineData("""{"url":"http://azurehealthcareapis.com/fhir/StructureDefinition/soft-deleted","valueBoolean":"not-a-bool"}""")]
        public void GivenInvalidSoftDeleteExtension_WhenParsed_ThenBothProvidersReject(string badExtensionJson)
        {
            string json = $$"""
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "meta":{
                    "extension":[
                      {{badExtensionJson}},
                      {
                        "url":"{{KnownFhirPaths.AzureSoftDeletedExtensionUrl}}",
                        "valueString":"soft-deleted"
                      }
                    ]
                  }
                }
                """;

            Assert.NotNull(Record.Exception(() => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad)));
            Assert.NotNull(Record.Exception(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad)));
        }

        // Documented validation difference: Firely permissively strips whitespace-only primitive values
        // ("deceasedDateTime": "   "); Ignixa.Validation enforces the FHIR spec rule forbidding
        // whitespace-only primitive values and rejects with FormatException.
        [Fact]
        public void GivenBlankPrimitiveField_WhenParsed_ThenFirelyStripsAndIgnixaRejects()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-blank-1",
                  "meta":{"versionId":"1","lastUpdated":"2024-06-01T12:00:00Z"},
                  "deceasedDateTime":"   ",
                  "name":[{"family":"  Smith  "}]
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            Assert.DoesNotContain("deceasedDateTime", firely.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.DoesNotContain(firely.ResourceWrapper.SearchIndices, e => e.SearchParameter.Code == "death-date" || e.SearchParameter.Code == "deceased");

            Assert.Throws<FormatException>(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));
        }

        // Documented validation difference: Firely coerces date-only meta.lastUpdated ("2020-01-01")
        // to an instant; Ignixa.Validation enforces the FHIR instant format (time + timezone required)
        // and rejects with FormatException.
        [Fact]
        public void GivenDateOnlyMetaLastUpdated_WhenParsedOnIncrementalLoad_ThenFirelyCoercesAndIgnixaRejects()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-date-lu",
                  "meta":{"versionId":"2","lastUpdated":"2020-01-01"}
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            Assert.True(firely.KeepLastUpdated);
            Assert.Equal("2", firely.ResourceWrapper.Version);
            Assert.Equal(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), firely.ResourceWrapper.LastModified);

            Assert.Throws<FormatException>(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));
        }

        [Theory]
        [InlineData("2024-06-30T23:59:60Z", typeof(FormatException))]
        [InlineData("0001-01-01T00:00:00+01:00", typeof(ArgumentOutOfRangeException))]
        public void GivenUnrepresentableLastUpdated_WhenParsedOnInitialLoad_ThenBothProvidersReject(string lastUpdated, Type ignixaException)
        {
            string json = $$"""
                {"resourceType":"Patient","id":"p","meta":{"lastUpdated":"{{lastUpdated}}"} }
                """;

            Assert.Throws<Hl7.Fhir.ElementModel.StructuralTypeException>(() => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
            Assert.Throws(ignixaException, () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
        }

        [Fact]
        public void GivenMalformedJson_WhenParsed_ThenIgnixaNormalizesToFormatExceptionWithInnerException()
        {
            const string json = "{ not valid json";

            Exception ignixa = Record.Exception(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad));

            var formatException = Assert.IsType<FormatException>(ignixa);
            Assert.NotNull(formatException.InnerException);
            Assert.IsAssignableFrom<System.Text.Json.JsonException>(formatException.InnerException);
        }

        [Theory]
        [InlineData("Z")]
        [InlineData("+00:00")]
        [InlineData("-00:00")]
        [InlineData(".000Z")]
        [InlineData(".120+05:30")]
        [InlineData(".789123+02:00")]
        [InlineData(".1234567-04:00")]
        [InlineData(".12345665Z")]
        [InlineData(".99999999Z")]
        public void GivenLastUpdated_WhenImported_ThenSerializationOffsetAndPointIndexMatchFirely(string suffix)
        {
            string json = $$"""
                {"resourceType":"Patient","id":"patient-tz","meta":{"versionId":"2","lastUpdated":"2024-06-01T12:34:56{{suffix}}"} }
                """;
            var definitions = Substitute.For<ISupportedSearchParameterDefinitionManager>();
            definitions.GetSearchParameters("Patient").Returns(new[]
            {
                new SearchParameterInfo("lastUpdated", SearchParameterNames.LastUpdated, SearchParamType.Date, SearchParameterNames.LastUpdatedUri, expression: "Resource.meta.lastUpdated"),
            });
            var schema = new IgnixaSchemaContext(new VersionSpecificModelInfoProvider());
            var indexer = new IgnixaElementSearchIndexer(definitions, schema, Substitute.For<ICodeSystemResolver>(), _requestContextAccessor, NullLoggerFactory.Instance);
            var parser = new IgnixaImportResourceParser(schema, indexer, _compartmentIndexer, _searchParameterDefinitionManager, _requestContextAccessor, _claimsExtractor, ResourceIdPolicy.Standard);
            using var clock = Mock.Property(() => ClockResolver.TimeProvider, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)));

            foreach (var mode in new[] { ImportMode.InitialLoad, ImportMode.IncrementalLoad })
            {
                ResourceWrapper expected = _firelyParser.Parse(0, 0, json.Length, json, mode).ResourceWrapper;
                ResourceWrapper actual = parser.Parse(0, 0, json.Length, json, mode).ResourceWrapper;

                Assert.Equal(expected.LastModified, actual.LastModified);
                Assert.Equal(expected.LastModified.Offset, actual.LastModified.Offset);
                Assert.Equal(
                    JsonNode.Parse(expected.RawResource.Data)["meta"]["lastUpdated"].GetValue<string>(),
                    JsonNode.Parse(actual.RawResource.Data)["meta"]["lastUpdated"].GetValue<string>());
                var entry = Assert.Single(actual.SearchIndices, e => e.SearchParameter.Code == SearchParameterNames.LastUpdated);
                var point = Assert.IsType<DateTimeSearchValue>(entry.Value);
                Assert.Equal(expected.LastModified, point.Start);
                Assert.Equal(point.Start, point.End);
            }
        }

        [Theory]
        [InlineData("2024-06-01T12:34:56.12345665Z")]
        [InlineData("2024-06-01T12:34:56.12345675-04:00")]
        [InlineData("2024-12-31T23:59:59.99999999Z")]
        [InlineData("2024-06-01T12:34:56.1200000+05:30")]
        [InlineData("2024-06-01T12:34:56-00:00")]
        [InlineData("2024-06-01")]
        public void GivenInstant_WhenNormalized_ThenMatchesFirelyAndIsIdempotent(string input)
        {
            var instant = PrimitiveTypeConverter.ConvertTo<DateTimeOffset>(input);
            string expected = PrimitiveTypeConverter.ConvertTo<string>(instant);

            string actual = ImportInstant.Normalize(input);

            Assert.Equal(expected, actual);
            Assert.Same(actual, ImportInstant.Normalize(actual));
        }

        [Theory]
        [InlineData("fi-FI")]
        [InlineData("th-TH")]
        public void GivenNonInvariantCulture_WhenFormattingInstant_ThenUsesGregorianIsoFormat(string culture)
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                var value = new DateTimeOffset(2024, 6, 1, 12, 34, 56, 120, TimeSpan.Zero);
                Assert.Equal("2024-06-01T12:34:56.12+00:00", value.ToInstantString());
                Assert.Equal(value.ToInstantString(), ImportInstant.Format(value));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [Theory]
        [InlineData(ImportMode.InitialLoad, false)]
        [InlineData(ImportMode.IncrementalLoad, true)]
        public void GivenContainedBeforeMeta_WhenImported_ThenOnlyRootMetadataIsReplaced(ImportMode mode, bool keepVersion)
        {
            const string json = """
                {"resourceType":"Patient","id":"p",
                 "contained":[{"resourceType":"Observation","id":"o","status":"final","code":{"text":"test"},
                   "meta":{"lastUpdated":"2020-01-02T03:04:05.1234567Z"},"issued":"2020-01-02T03:04:05.12345665Z"}],
                 "meta":{"versionId":"2","_versionId":{"id":"v"},"lastUpdated":"2020-01-02T03:04:05.120Z","_lastUpdated":{"id":"t"}}}
                """;
            JsonObject result = JsonNode.Parse(_ignixaParser.Parse(0, 0, json.Length, json, mode).ResourceWrapper.RawResource.Data).AsObject();

            Assert.True(result.IndexOf("meta") < result.IndexOf("contained"));
            Assert.False(result["meta"].AsObject().ContainsKey("_lastUpdated"));
            Assert.Equal(keepVersion, result["meta"].AsObject().ContainsKey("_versionId"));
            Assert.Equal("2020-01-02T03:04:05.1234567+00:00", result["contained"][0]["meta"]["lastUpdated"].GetValue<string>());
            Assert.Equal("2020-01-02T03:04:05.1234566+00:00", result["contained"][0]["issued"].GetValue<string>());
        }

        [Theory]
        [InlineData("meta", false)]
        [InlineData("meta", true)]
        [InlineData("_id", false)]
        [InlineData("_id", true)]
        [InlineData("_versionId", true)]
        public void GivenExtensionBeforeMetadata_WhenImported_ThenFirstSerializedMetadataValuesBelongToRoot(string location, bool supplied)
        {
#if R4B
            // R4B excludes Meta from Extension.value[x].
            var extension = JsonNode.Parse("""[{"url":"http://example.org/meta","valueString":"retained"}]""");
#else
            var extension = JsonNode.Parse("""
                [{"url":"http://example.org/meta","valueMeta":{"versionId":"7","lastUpdated":"2020-01-01T00:00:00Z"}}]
                """);
#endif
            var root = new JsonObject { ["resourceType"] = "Patient", ["id"] = "p" };
            var meta = new JsonObject();
            if (location == "_id")
            {
                root["_id"] = new JsonObject { ["extension"] = extension };
            }
            else if (location == "_versionId")
            {
                meta["_versionId"] = new JsonObject { ["extension"] = extension };
            }
            else
            {
                meta["extension"] = extension;
            }

            if (supplied)
            {
                meta["versionId"] = "2";
                meta["lastUpdated"] = "2024-01-01T00:00:00Z";
            }

            if (meta.Count > 0)
            {
                root["meta"] = meta;
            }

            string json = root.ToJsonString();
            string raw = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad).ResourceWrapper.RawResource.Data;
            var result = JsonNode.Parse(raw);
            var retained = location == "_versionId" ? result["meta"]["_versionId"] : result[location];
            Assert.Equal("http://example.org/meta", retained["extension"][0]["url"].GetValue<string>());
            int extensionIndex = raw.IndexOf("\"extension\":", StringComparison.Ordinal);
            foreach (string name in new[] { "versionId", "lastUpdated" })
            {
                string prefix = $"\"{name}\":\"";
                int first = raw.IndexOf(prefix, StringComparison.Ordinal);
                Assert.InRange(first, 0, extensionIndex - 1);
                Assert.StartsWith($"{prefix}{result["meta"][name]}\"", raw[first..], StringComparison.Ordinal);
            }
        }

        [Fact]
        public void GivenObservationWithExtensions_WhenImported_ThenOnlyInstantsAreNormalized()
        {
            const string json = """
                {"resourceType":"Observation","id":"o","status":"final","code":{"text":"test"},
                 "issued":"2020-01-02T03:04:05Z","effectiveDateTime":"2020-01-02T03:04:05Z",
                 "extension":[{"url":"http://example.org/a","valueInstant":"2020-01-02T03:04:05Z"},
                              {"url":"http://example.org/b","extension":[{"url":"child","valueInstant":"2020-01-02T03:04:05Z"}]}],
                 "_status":{"extension":[{"url":"http://example.org/c","valueInstant":"2020-01-02T03:04:05Z"}]}}
                """;
            var result = ParseWithBoth(json);
            const string expected = "2020-01-02T03:04:05+00:00";
            Assert.Equal(expected, result["issued"].GetValue<string>());
            Assert.Equal("2020-01-02T03:04:05Z", result["effectiveDateTime"].GetValue<string>());
            Assert.Equal(expected, result["extension"][0]["valueInstant"].GetValue<string>());
            Assert.Equal(expected, result["extension"][1]["extension"][0]["valueInstant"].GetValue<string>());
            Assert.Equal(expected, result["_status"]["extension"][0]["valueInstant"].GetValue<string>());
        }

#if !Stu3
        [Fact]
        public void GivenDocumentReference_WhenImported_ThenDateIsAnInstant()
        {
            const string json = """
                {"resourceType":"DocumentReference","id":"d","status":"current","date":"2020-01-02T03:04:05.120Z",
                 "content":[{"attachment":{"url":"https://example.org/doc"}}]}
                """;
            Assert.Equal("2020-01-02T03:04:05.12+00:00", ParseWithBoth(json)["date"].GetValue<string>());
        }
#endif

        [Fact]
        public void GivenBundle_WhenImported_ThenResponseAndResourceInstantsAreNormalized()
        {
            const string json = """
                {"resourceType":"Bundle","id":"b","type":"batch-response","entry":[{
                  "response":{"status":"200","lastModified":"2020-01-02T03:04:05Z"},
                  "resource":{"resourceType":"Observation","id":"o","status":"final","code":{"text":"test"},"issued":"2020-01-02T03:04:05Z"}}]}
                """;
            var entry = ParseWithBoth(json)["entry"][0];
            Assert.Equal("2020-01-02T03:04:05+00:00", entry["response"]["lastModified"].GetValue<string>());
            Assert.Equal("2020-01-02T03:04:05+00:00", entry["resource"]["issued"].GetValue<string>());
        }

        [Fact]
        public void GivenBundleSignature_WhenImported_ThenSignatureInstantIsNormalized()
        {
#if Stu3
            const string signer = "whoReference";
#else
            const string signer = "who";
#endif
            const string json = $$$"""
                {"resourceType":"Bundle","id":"b","type":"collection","signature":{
                  "type":[{"system":"urn:iso-astm:E1762-95:2013","code":"1.2.840.10065.1.12.1.1"}],
                  "{{{signer}}}":{"reference":"Practitioner/pr1"},
                  "when":"2020-01-02T03:04:05.120Z"}}
                """;
            Assert.Equal("2020-01-02T03:04:05.12+00:00", ParseWithBoth(json)["signature"]["when"].GetValue<string>());
        }

        [Fact]
        public void GivenRecursiveParameters_WhenImported_ThenNestedChoiceIsNormalized()
        {
            const string json = """
                {"resourceType":"Parameters","id":"params","parameter":[{"name":"outer","part":[{"name":"middle",
                  "part":[{"name":"inner","valueInstant":"2020-01-02T03:04:05Z"}]}]}]}
                """;
            var part = ParseWithBoth(json)["parameter"][0]["part"][0]["part"][0];
            Assert.Equal("2020-01-02T03:04:05+00:00", part["valueInstant"].GetValue<string>());
        }

        private JsonObject ParseWithBoth(string json)
        {
            JsonObject expected = JsonNode.Parse(_firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad).ResourceWrapper.RawResource.Data).AsObject();
            JsonObject actual = JsonNode.Parse(_ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad).ResourceWrapper.RawResource.Data).AsObject();
            expected.Remove("meta");
            actual.Remove("meta");
            Assert.True(JsonNode.DeepEquals(expected, actual), actual.ToJsonString());
            return actual;
        }

        // Documented validation difference: Firely coerces date-only Observation.issued ("2024-01-15")
        // to a UTC instant; Ignixa.Validation enforces the FHIR instant format (time + timezone required)
        // and rejects with FormatException.
        [Fact]
        public void GivenDateOnlyObservationIssued_WhenParsed_ThenFirelyCoercesAndIgnixaRejects()
        {
            const string json = """
                {
                  "resourceType":"Observation",
                  "id":"obs-issued-dateonly",
                  "status":"final",
                  "code":{"coding":[{"system":"http://loinc.org","code":"123"}]},
                  "issued":"2024-01-15"
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad);
            Assert.Contains("2024-01-15T00:00:00+00:00", firely.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);

            Assert.Throws<FormatException>(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
        }

        [Theory]
        [InlineData("""{"resourceType":123,"id":"p1"}""")]
        [InlineData("""{"resourceType":{},"id":"p1"}""")]
        [InlineData("""{"resourceType":"foo/Patient","id":"p1"}""")]
        public void GivenInvalidResourceTypeShape_WhenParsed_ThenIgnixaRejectsWithFormatException(string json)
        {
            Assert.Throws<FormatException>(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
        }

        [Fact]
        public void GivenConditionalReferenceInReferenceExtension_WhenParsed_ThenBothProvidersRejectOnlyInitialLoad()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "managingOrganization":{
                    "reference":"Organization/1",
                    "extension":[{
                      "url":"http://example.org/organization",
                      "valueReference":{"reference":"Organization?identifier=123"}
                    }]
                  }
                }
                """;

            Assert.Throws<NotSupportedException>(() => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
            Assert.Throws<NotSupportedException>(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));

            Assert.Equal("patient-1", _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad).ResourceWrapper.ResourceId);
            Assert.Equal("patient-1", _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad).ResourceWrapper.ResourceId);
        }

        [Fact]
        public void GivenExtensionAndNestedExtensionConditionalReference_WhenParsedOnInitialLoad_ThenBothProvidersReject()
        {
            const string directExtJson = """
                {
                  "resourceType":"Patient",
                  "id":"p-ext-cond",
                  "extension":[{
                    "url":"http://example.org/ext",
                    "valueReference":{"reference":"Organization?name=Acme"}
                  }]
                }
                """;

            const string nestedExtJson = """
                {
                  "resourceType":"Patient",
                  "id":"p-nested-ext-cond",
                  "extension":[{
                    "url":"http://example.org/outer",
                    "extension":[{
                      "url":"inner",
                      "valueReference":{"reference":"Practitioner?family=Smith"}
                    }]
                  }]
                }
                """;

            const string primitiveExtJson = """
                {
                  "resourceType":"Patient",
                  "id":"p-prim-ext-cond",
                  "_birthDate":{
                    "extension":[{
                      "url":"http://example.org/prim-ext",
                      "valueReference":{"reference":"Practitioner?family=Jones"}
                    }]
                  }
                }
                """;

            foreach (string json in new[] { directExtJson, nestedExtJson, primitiveExtJson })
            {
                Assert.Throws<NotSupportedException>(() => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
                Assert.Throws<NotSupportedException>(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));

                // Allowed in IncrementalLoad.
                Assert.Null(Record.Exception(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad)));
            }
        }

        [Fact]
        public void GivenComplexDatatypeConditionalReference_WhenParsedOnInitialLoad_ThenBothProvidersReject()
        {
#if R5
            const string json = """
                {
                  "resourceType":"MedicationRequest",
                  "id":"mr-codeable-ref",
                  "status":"active",
                  "intent":"order",
                  "subject":{"reference":"Patient/p1"},
                  "medication":{"reference":{"reference":"Medication?code=1234"}}
                }
                """;
#elif Stu3
            const string json = """
                {
                  "resourceType":"Provenance",
                  "id":"prov-sig-cond",
                  "target":[{"reference":"Patient/p1"}],
                  "recorded":"2020-01-01T00:00:00Z",
                  "agent":[{"whoReference":{"reference":"Practitioner/pr1"}}],
                  "signature":[{
                    "type":[{"system":"urn:iso-astm:E1762-95:2013","code":"1.2.840.10065.1.12.1.1"}],
                    "when":"2020-01-01T00:00:00Z",
                    "whoReference":{"reference":"Practitioner?family=Smith"}
                  }]
                }
                """;
#else
            const string json = """
                {
                  "resourceType":"Library",
                  "id":"lib-datareq-cond",
                  "status":"active",
                  "type":{"text":"logic-library"},
                  "dataRequirement":[{
                    "type":"Patient",
                    "subjectReference":{"reference":"Group?code=cohort"}
                  }]
                }
                """;
#endif

            Assert.Throws<NotSupportedException>(() => _firelyParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
            Assert.Throws<NotSupportedException>(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
            Assert.Null(Record.Exception(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad)));
        }

        // Documented serialization difference: Firely strips valid MIME whitespace from base64Binary
        // values ("SGVs\n bG8=\r\n" -> "SGVsbG8="), whereas Ignixa's ResourceJsonNode.SerializeToString()
        // preserves the original MIME whitespace while representing the exact same decoded bytes.
        // Both providers reject invalid non-zero trailing padding bits ("AB==").
        [Fact]
        public void GivenBase64BinaryWithWhitespaceAndPadding_WhenParsed_ThenFirelyStripsWhitespaceAndIgnixaPreservesIt()
        {
#if Stu3
            const string dataField = "content";
#else
            const string dataField = "data";
#endif
            string validWithWhitespace = $$"""
                {
                  "resourceType":"Binary",
                  "id":"bin-1",
                  "contentType":"application/octet-stream",
                  "{{dataField}}":"SGVs\n bG8=\r\n"
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, validWithWhitespace.Length, validWithWhitespace, ImportMode.InitialLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, validWithWhitespace.Length, validWithWhitespace, ImportMode.InitialLoad);

            JsonNode firelyJson = JsonNode.Parse(firely.ResourceWrapper.RawResource.Data);
            JsonNode ignixaJson = JsonNode.Parse(ignixa.ResourceWrapper.RawResource.Data);
            string firelyData = firelyJson[dataField].GetValue<string>();
            string ignixaData = ignixaJson[dataField].GetValue<string>();

            Assert.Equal("SGVsbG8=", firelyData);
            Assert.Equal("SGVs\n bG8=\r\n", ignixaData);
            Assert.Equal(Convert.FromBase64String(firelyData), Convert.FromBase64String(ignixaData));

            // Non-zero trailing padding bits ("AB==" has bottom 4 bits of 'B' set).
            string badPadding = $$"""
                {
                  "resourceType":"Binary",
                  "id":"bin-bad",
                  "contentType":"application/octet-stream",
                  "{{dataField}}":"AB=="
                }
                """;

            Assert.Throws<FormatException>(() => _ignixaParser.Parse(0, 0, badPadding.Length, badPadding, ImportMode.InitialLoad));
        }

#if R5
        [Fact]
        public void GivenUnsupportedR5CitationResource_WhenParsed_ThenIgnixaRejectsConsistentlyWithModelInfoProvider()
        {
            const string json = """{"resourceType":"Citation","id":"cit-1","status":"active"}""";

            Assert.Throws<FormatException>(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
        }
#endif
    }
}
