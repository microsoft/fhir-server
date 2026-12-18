// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Text.Json.Nodes;
using Hl7.Fhir.Serialization;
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
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.FirelySdk.Features.Operations.Import;
using Microsoft.Health.Fhir.Ignixa;
using Microsoft.Health.Fhir.Ignixa.Features.Operations.Import;
using Microsoft.Health.Fhir.Ignixa.Features.Search;
using Microsoft.Health.Fhir.Tests.Common;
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
            _ignixaSearchIndexer
                .Extract(
                    Arg.Any<System.Text.Json.JsonElement>(),
                    Arg.Any<string>(),
                    Arg.Any<DateTimeOffset?>(),
                    Arg.Any<string>())
                .Returns(Array.Empty<SearchIndexEntry>());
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
            Assert.True(
                JsonNode.DeepEquals(
                    JsonNode.Parse(firely.ResourceWrapper.RawResource.Data),
                    JsonNode.Parse(ignixa.ResourceWrapper.RawResource.Data)));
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

        // Firely's parser (PermissiveParsing) tolerates a lone object where a 0..* reference field
        // (Patient.generalPractitioner) expects an array, treating it as a single-element collection. Ignixa
        // must match that leniency rather than rejecting it, and must still detect a conditional reference
        // inside that lone object.
        [Theory]
        [InlineData(ImportMode.InitialLoad)]
        [InlineData(ImportMode.IncrementalLoad)]
        public void GivenCollectionReferenceFieldAsLoneObject_WhenParsed_ThenBothProvidersAllow(ImportMode importMode)
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-1",
                  "generalPractitioner":{"reference":"Practitioner/1"}
                }
                """;

            Assert.Null(Record.Exception(() => _firelyParser.Parse(0, 0, json.Length, json, importMode)));
            Assert.Null(Record.Exception(() => _ignixaParser.Parse(0, 0, json.Length, json, importMode)));
        }

        [Fact]
        public void GivenCollectionReferenceFieldAsLoneObjectWithConditionalReference_WhenParsedOnInitialLoad_ThenBothProvidersReject()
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
            Assert.Throws<NotSupportedException>(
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

        // Ignixa's conditional-reference check is intentionally scoped to the resource's own direct,
        // schema-declared reference fields (via IReferenceMetadataProvider) - it does not recurse into
        // `contained` resources or Bundle entries. This matches TypedElementSearchIndexer, which likewise
        // never indexes into `contained`, and reflects that $import NDJSON carries individual resources
        // rather than transactional Bundles. Firely's parser still walks the whole object graph
        // (GetAllChildren<ResourceReference>), so these two scenarios are expected to diverge rather than
        // agree - unlike every other case in this suite.
        [Fact]
        public void GivenContainedConditionalReferenceDuringInitialLoad_WhenParsed_ThenFirelyRejectsButIgnixaAllows()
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
            Assert.Null(Record.Exception(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad)));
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
        public void GivenBundleEntryConditionalReferenceDuringInitialLoad_WhenParsed_ThenFirelyRejectsButIgnixaAllows()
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
            Assert.Null(Record.Exception(
                () => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad)));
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

        [Fact]
        public void GivenNumericMetaVersionId_WhenParsedOnIncrementalLoad_ThenBothProvidersCoerceToString()
        {
            const string json = """{"resourceType":"Patient","id":"x","meta":{"versionId":123,"lastUpdated":"2024-06-01T12:00:00Z"}}""";

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.Equal(firely.KeepVersion, ignixa.KeepVersion);
            Assert.Equal("123", firely.ResourceWrapper.Version);
            Assert.Equal("123", ignixa.ResourceWrapper.Version);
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

        [Fact]
        public void GivenWhitespacePaddedSoftDeleteUrlWithSiblingExtension_WhenParsed_ThenBothProvidersStripSoftDeleteAndKeepSibling()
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
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.True(firely.IsDeleted);
            Assert.True(ignixa.IsDeleted);
            Assert.DoesNotContain(KnownFhirPaths.AzureSoftDeletedExtensionUrl, ignixa.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.Contains("http://example.org/other-ext", firely.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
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

        [Fact]
        public void GivenBlankPrimitiveField_WhenParsed_ThenStoredJsonAndSearchIndicesMatchFirely()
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
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.DoesNotContain("deceasedDateTime", firely.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.DoesNotContain("deceasedDateTime", ignixa.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.DoesNotContain(firely.ResourceWrapper.SearchIndices, e => e.SearchParameter.Code == "death-date" || e.SearchParameter.Code == "deceased");
            Assert.DoesNotContain(ignixa.ResourceWrapper.SearchIndices, e => e.SearchParameter.Code == "death-date" || e.SearchParameter.Code == "deceased");
            Assert.Equal(firely.ResourceWrapper.SearchIndices.Count, ignixa.ResourceWrapper.SearchIndices.Count);
        }

        [Fact]
        public void GivenDateOnlyMetaLastUpdated_WhenParsedOnIncrementalLoad_ThenProvidersAgree()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-date-lu",
                  "meta":{"versionId":"2","lastUpdated":"2020-01-01"}
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.True(firely.KeepLastUpdated);
            Assert.True(ignixa.KeepLastUpdated);
            Assert.Equal(firely.ResourceWrapper.LastModified, ignixa.ResourceWrapper.LastModified);
            Assert.Equal(firely.ResourceWrapper.Version, ignixa.ResourceWrapper.Version);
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

        [Fact]
        public void GivenNonUtcMetaLastUpdated_WhenParsedOnIncrementalLoad_ThenBothProvidersPreserveOffsetInRawJson()
        {
            const string json = """
                {
                  "resourceType":"Patient",
                  "id":"patient-tz",
                  "meta":{"versionId":"2","lastUpdated":"2024-06-01T12:34:56.789123+02:00"}
                }
                """;

            ImportResource firely = _firelyParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);

            Assert.Equal(firely.ResourceWrapper.LastModified, ignixa.ResourceWrapper.LastModified);
            Assert.Equal(TimeSpan.FromHours(2), ignixa.ResourceWrapper.LastModified.Offset);
            Assert.Contains("+02:00", ignixa.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.Equal(firely.ResourceWrapper.RawResource.Data, ignixa.ResourceWrapper.RawResource.Data);
        }

        [Theory]
        [InlineData(ImportMode.InitialLoad)]
        [InlineData(ImportMode.IncrementalLoad)]
        public void GivenIdCompanion_WhenImported_ThenRootMetaPrecedesTheCompanion(ImportMode mode)
        {
            const string json = """
                {"resourceType":"Patient","id":"patient","_id":{"extension":[{"url":"http://example.org/id","valueString":"retained"}]}}
                """;
            string raw = _ignixaParser.Parse(0, 0, json.Length, json, mode).ResourceWrapper.RawResource.Data;
            JsonNode patient = JsonNode.Parse(raw);
            Assert.NotNull(patient["meta"]);
            Assert.Equal("retained", patient["_id"]["extension"][0]["valueString"].GetValue<string>());
            Assert.True(raw.IndexOf("\"meta\":", StringComparison.Ordinal) < raw.IndexOf("\"_id\":", StringComparison.Ordinal));
        }

#if !R4B // Ignixa's R4B Extension.value[x] does not include Meta.
        [Fact]
        public void GivenNestedMetaInPrimitiveExtensions_WhenImported_ThenRootMetadataIsFirstInStoredJson()
        {
            const string json = """
                {
                  "resourceType":"Patient","id":"patient",
                  "_id":{"extension":[{"url":"http://example.org/id","valueMeta":{"versionId":"7","lastUpdated":"2020-01-01T00:00:00Z"}}]},
                  "meta":{
                    "extension":[{"url":"http://example.org/meta","valueMeta":{"versionId":"8","lastUpdated":"2021-01-01T00:00:00Z"}}],
                    "_versionId":{"extension":[{"url":"http://example.org/version","valueMeta":{"versionId":"9","lastUpdated":"2022-01-01T00:00:00Z"}}]},
                    "versionId":"10","lastUpdated":"2023-01-01T00:00:00Z"
                  }
                }
                """;

            string raw = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad).ResourceWrapper.RawResource.Data;
            JsonNode patient = JsonNode.Parse(raw);
            JsonNode meta = patient["meta"];
            Assert.True(raw.IndexOf("\"meta\":", StringComparison.Ordinal) < raw.IndexOf("\"_id\":", StringComparison.Ordinal));
            Assert.StartsWith("\"versionId\":\"10\"", raw[raw.IndexOf("\"versionId\":\"", StringComparison.Ordinal)..], StringComparison.Ordinal);
            Assert.StartsWith("\"lastUpdated\":\"2023-01-01T00:00:00+00:00\"", raw[raw.IndexOf("\"lastUpdated\":\"", StringComparison.Ordinal)..], StringComparison.Ordinal);
            AssertNestedMeta(patient["_id"], "7", "2020-01-01T00:00:00+00:00");
            AssertNestedMeta(meta, "8", "2021-01-01T00:00:00+00:00");
            AssertNestedMeta(meta["_versionId"], "9", "2022-01-01T00:00:00+00:00");

            static void AssertNestedMeta(JsonNode parent, string version, string lastUpdated)
            {
                JsonNode nested = parent["extension"][0]["valueMeta"];
                Assert.Equal(version, nested["versionId"].GetValue<string>());
                Assert.Equal(lastUpdated, nested["lastUpdated"].GetValue<string>());
            }
        }

#endif

        [Theory]
        [InlineData("fi-FI", "7", true)]
        [InlineData("th-TH", "invalid", false)]
        public void GivenRootPrimitiveMetadata_WhenImported_ThenOnlyKeptVersionRetainsMetadata(string culture, string version, bool keepVersion)
        {
            string json = $$"""
                {
                  "resourceType":"Patient","id":"patient",
                  "meta":{
                    "versionId":"{{version}}","_versionId":{"id":"v"},
                    "lastUpdated":"2024-06-01T12:34:56.120999+05:30","_lastUpdated":{"id":"t"}
                  }
                }
                """;
            CultureInfo original = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                foreach (IImportResourceParser parser in new[] { _firelyParser, _ignixaParser })
                {
                    ImportResource imported = parser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
                    DateTimeOffset modified = imported.ResourceWrapper.LastModified;
                    JsonNode meta = JsonNode.Parse(imported.ResourceWrapper.RawResource.Data)["meta"];
                    Assert.Equal(TimeSpan.FromMinutes(330), modified.Offset);
                    Assert.Equal("2024-06-01T12:34:56.12+05:30", modified.ToInstantString());
                    Assert.Equal("2024-06-01T12:34:56.12+05:30", meta["lastUpdated"].GetValue<string>());
                    Assert.False(meta.AsObject().ContainsKey("_lastUpdated"));
                    Assert.Equal(keepVersion, imported.KeepVersion);
                    Assert.Equal(keepVersion ? version : "1", meta["versionId"].GetValue<string>());
                    Assert.Equal(keepVersion, meta.AsObject().ContainsKey("_versionId"));
                    if (keepVersion)
                    {
                        Assert.Equal("v", meta["_versionId"]["id"].GetValue<string>());
                    }
                }
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        [Theory]
        [InlineData("2024-01-01T23:59:59.12345665Z", "2024-01-01T23:59:59.1234566+00:00")]
        [InlineData("2024-01-01T23:59:59.99999999Z", "2024-01-02T00:00:00+00:00")]
        [InlineData("2024-01-01T23:59:59.000-00:00", "2024-01-01T23:59:59+00:00")]
        [InlineData("2024-01-01T23:59:59.1234500-05:00", "2024-01-01T23:59:59.12345-05:00")]
        [InlineData("2024-01-01T23:59:59.1234567+05:30", "2024-01-01T23:59:59.1234567+05:30")]
        public void GivenObservation_WhenImported_ThenOnlyInstantsAreCanonicalized(string instant, string expected)
        {
            string json = $$"""
                {
                  "resourceType":"Observation","id":"obs",
                  "contained":[{"resourceType":"Patient","id":"p","meta":{
                    "lastUpdated":"{{instant}}","_lastUpdated":{"id":"nested"}
                  },"birthDate":"2001-02"}],
                  "extension":[{"url":"http://example.org/instant","valueInstant":"{{instant}}"}],
                  "effectiveDateTime":"2024-01-01T23:59:59.1200Z",
                  "issued":"{{instant}}","valueTime":"12:34:56.1200"
                }
                """;
            foreach (IImportResourceParser parser in new[] { _firelyParser, _ignixaParser })
            {
                ImportResource imported = parser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
                JsonNode resource = JsonNode.Parse(imported.ResourceWrapper.RawResource.Data);
                Assert.Equal(expected, resource["issued"].GetValue<string>());
                Assert.Equal(expected, resource["extension"][0]["valueInstant"].GetValue<string>());
                Assert.Equal(expected, resource["contained"][0]["meta"]["lastUpdated"].GetValue<string>());
                Assert.Equal("nested", resource["contained"][0]["meta"]["_lastUpdated"]["id"].GetValue<string>());
                Assert.Equal("2001-02", resource["contained"][0]["birthDate"].GetValue<string>());
                Assert.Equal("2024-01-01T23:59:59.1200Z", resource["effectiveDateTime"].GetValue<string>());
                Assert.Equal("12:34:56.1200", resource["valueTime"].GetValue<string>());
            }
        }

        [Theory]
        [InlineData(ImportMode.InitialLoad)]
        [InlineData(ImportMode.IncrementalLoad)]
        public void GivenBundle_WhenImported_ThenResponseAndSignatureInstantsAreCanonicalized(ImportMode mode)
        {
            const string json = """
                {
                  "resourceType":"Bundle","id":"bundle","type":"transaction-response",
                  "entry":[{"response":{"status":"200","lastModified":"2024-01-01T00:00:00.1200Z"}}],
                  "signature":{"when":"2024-01-02T00:00:00.3400Z"}
                }
                """;
            foreach (IImportResourceParser parser in new[] { _firelyParser, _ignixaParser })
            {
                JsonNode bundle = JsonNode.Parse(parser.Parse(0, 0, json.Length, json, mode).ResourceWrapper.RawResource.Data);
                Assert.Equal("2024-01-01T00:00:00.12+00:00", bundle["entry"][0]["response"]["lastModified"].GetValue<string>());
                Assert.Equal("2024-01-02T00:00:00.34+00:00", bundle["signature"]["when"].GetValue<string>());
            }
        }

        [Theory]
        [InlineData(ImportMode.InitialLoad)]
        [InlineData(ImportMode.IncrementalLoad)]
        public void GivenRecursiveParameterParts_WhenImported_ThenInstantRetainsItsCompanion(ImportMode mode)
        {
            const string json = """
                {
                  "resourceType":"Parameters","id":"params",
                  "parameter":[{"name":"outer","part":[{"name":"inner","part":[{
                    "name":"time","valueInstant":"2024-01-01T00:00:00.1200Z","_valueInstant":{"id":"stamp"}
                  }]}]}]
                }
                """;
            foreach (IImportResourceParser parser in new[] { _firelyParser, _ignixaParser })
            {
                JsonNode resource = JsonNode.Parse(parser.Parse(0, 0, json.Length, json, mode).ResourceWrapper.RawResource.Data);
                JsonNode part = resource["parameter"][0]["part"][0]["part"][0];
                Assert.Equal("2024-01-01T00:00:00.12+00:00", part["valueInstant"].GetValue<string>());
                Assert.Equal("stamp", part["_valueInstant"]["id"].GetValue<string>());
            }
        }

#if !Stu3
        [Fact]
        public void GivenDocumentReference_WhenImported_ThenDateIsAnInstant()
        {
            const string json = """{"resourceType":"DocumentReference","id":"doc","date":"2024-01-01T00:00:00.12345665Z"}""";
            foreach (IImportResourceParser parser in new[] { _firelyParser, _ignixaParser })
            {
                ImportResource imported = parser.Parse(0, 0, json.Length, json, ImportMode.IncrementalLoad);
                Assert.Contains("\"date\":\"2024-01-01T00:00:00.1234566+00:00\"", imported.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            }
        }
#endif

        [Fact]
        public void GivenDateOnlyObservationIssued_WhenParsed_ThenBothProvidersNormalizeAndIndexUtcInstant()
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
            ImportResource ignixa = _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad);

            Assert.Contains("2024-01-15T00:00:00", ignixa.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.Contains("+00:00", ignixa.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.Equal(
                firely.ResourceWrapper.RawResource.Data.Replace(firely.ResourceWrapper.LastModified.ToInstantString(), "<TS>", StringComparison.Ordinal),
                ignixa.ResourceWrapper.RawResource.Data.Replace(ignixa.ResourceWrapper.LastModified.ToInstantString(), "<TS>", StringComparison.Ordinal));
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

        [Theory]
        [InlineData("_lastUpdated")]
        [InlineData("_versionId")]
        public void GivenConditionalReferenceInReplacedMetaCompanion_WhenParsedOnInitialLoad_ThenBothProvidersReject(string companion)
        {
            string json = $$"""
                {
                  "resourceType":"Patient","id":"patient",
                  "meta":{
                    "versionId":"7","lastUpdated":"2020-01-01T00:00:00Z",
                    "{{companion}}":{"extension":[{
                      "url":"http://example.org/ref","valueReference":{"reference":"Organization?name=Acme"}
                    }]}
                  }
                }
                """;
            foreach (IImportResourceParser parser in new[] { _firelyParser, _ignixaParser })
            {
                Assert.Throws<NotSupportedException>(() => parser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
            }
        }

        [Theory]
        [InlineData("_lastUpdated")]
        [InlineData("_versionId")]
        public void GivenMalformedExtensionInReplacedMetaCompanion_WhenParsedOnInitialLoad_ThenIgnixaRejects(string companion)
        {
            string json = $$"""
                {
                  "resourceType":"Patient","id":"patient",
                  "meta":{
                    "{{companion}}":{"extension":[{"url":"http://example.org/ref","valueUnknown":"invalid"}]}
                  }
                }
                """;
            Assert.Throws<FormatException>(() => _ignixaParser.Parse(0, 0, json.Length, json, ImportMode.InitialLoad));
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

        [Fact]
        public void GivenBase64BinaryWithWhitespaceAndPadding_WhenParsed_ThenBothProvidersAgree()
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

            Assert.Contains($"\"{dataField}\":\"SGVsbG8=\"", ignixa.ResourceWrapper.RawResource.Data, StringComparison.Ordinal);
            Assert.Equal(
                firely.ResourceWrapper.RawResource.Data.Replace(firely.ResourceWrapper.LastModified.ToInstantString(), "<TS>", StringComparison.Ordinal),
                ignixa.ResourceWrapper.RawResource.Data.Replace(ignixa.ResourceWrapper.LastModified.ToInstantString(), "<TS>", StringComparison.Ordinal));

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
