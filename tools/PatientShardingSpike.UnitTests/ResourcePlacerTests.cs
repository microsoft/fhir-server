// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Text.Json;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.UnitTests
{
    public class ResourcePlacerTests
    {
        private readonly ResourcePlacer _placer = new();

        [Fact]
        public void GivenAPatientWithLinks_WhenPlaced_ThenItIsKeyedByItsOwnIdAndEveryLinkTargetIsAPointerCandidate()
        {
            ResourcePlacement p = Place("""
                {"resourceType":"Patient","id":"a","link":[{"other":{"reference":"Patient/b"},"type":"seealso"},{"other":{"reference":"Patient/a"},"type":"seealso"},
                {"other":{"reference":"https://other.example.org/fhir/Patient/c"},"type":"seealso"},{"other":{"reference":"RelatedPerson/r"},"type":"seealso"}]}
                """);

            Assert.Equal(PlacementReason.Patient, p.Reason);
            Assert.Equal(PlacementHash.BucketForPatient("a"), p.HomeBucket);
            Assert.Equal("a", p.PrimaryPatientId);
            Assert.False(p.NeedsLocator);
            Assert.Equal(["b", "c"], p.PointerPatientIds());
        }

        [Theory]
        [InlineData("Patient/p1", "Local")]
        [InlineData("http://localhost/fhir/Patient/p1", "ServerBaseUrl")]
        [InlineData("http://localhost/fhir/Patient/p1/_history/2", "ServerBaseUrl")]
        [InlineData("https://other.example.org/fhir/Patient/p1", "External")]
        [InlineData("#p1", "Contained")]
        [InlineData("Patient?identifier=x|1", "Conditional")]
        [InlineData("urn:uuid:9d1c4a52-2f39-4b8e-a1f0-5d3a8e3c7b11", "Urn")]
        [InlineData("Practitioner/p1", "None")]
        public void GivenAReference_WhenClassified_ThenItsKindIsRecognized(string reference, string expectedKind)
        {
            PatientReferenceKind expected = Enum.Parse<PatientReferenceKind>(expectedKind);
            PatientReferenceKind kind = new ResourcePlacer(serverBaseUrl: "http://localhost/fhir").Classify(reference, out string id);

            Assert.Equal(expected, kind);
            if (expected is PatientReferenceKind.Local or PatientReferenceKind.ServerBaseUrl or PatientReferenceKind.External)
            {
                Assert.Equal("p1", id);
            }
        }

        [Fact]
        public void GivenAReferenceUnderTheServerBaseUrl_WhenPlaced_ThenItIsTreatedAsLocal()
        {
            ResourcePlacement p = new ResourcePlacer(serverBaseUrl: "http://localhost/fhir/").Place(Parse("""{"resourceType":"Observation","id":"o","subject":{"reference":"http://localhost/fhir/Patient/p1"}}"""));

            Assert.Equal(PlacementReason.PrimaryPatient, p.Reason);
            Assert.Equal("p1", p.PrimaryPatientId);
            Assert.Empty(p.ExternalPatientIds);
        }

        [Fact]
        public void GivenExternalPatientReferences_WhenPlaced_ThenTheyGetPointerCandidatesWithoutChangingPlacement()
        {
            ResourcePlacement p = Place("""
                {"resourceType":"Observation","id":"o","subject":{"reference":"https://other.example.org/Patient/p9"},
                 "performer":[{"reference":"https://other.example.org/Patient/p1"},{"reference":"Patient/p2"},{"reference":"Patient/p3"}]}
                """);

            Assert.Equal(PlacementReason.PrimaryPatient, p.Reason);
            Assert.Equal("p2", p.PrimaryPatientId);
            Assert.Equal(["p9", "p1"], p.ExternalPatientIds);
            Assert.True(p.Unresolved.HasFlag(UnresolvedPatientReferences.External));
            Assert.Equal(["p3", "p9", "p1"], p.PointerPatientIds());
        }

        [Fact]
        public void GivenOnlyAnExternalPatientReference_WhenPlaced_ThenTheResourceIsHashedAndStillGetsAPointerCandidate()
        {
            ResourcePlacement p = Place("""{"resourceType":"Observation","id":"o","subject":{"reference":"https://other.example.org/Patient/p1"}}""");

            Assert.Equal(PlacementReason.Hashed, p.Reason);
            Assert.Equal(["p1"], p.PointerPatientIds());
        }

        [Fact]
        public void GivenSubjectAfterPerformer_WhenPlaced_ThenSubjectIsThePrimaryPatient()
        {
            ResourcePlacement p = Place("""{"resourceType":"Observation","id":"o","performer":[{"reference":"Patient/p2"}],"subject":{"reference":"Patient/p1"}}""");

            Assert.Equal(PlacementReason.PrimaryPatient, p.Reason);
            Assert.Equal("p1", p.PrimaryPatientId);
            Assert.Equal(PlacementHash.BucketForPatient("p1"), p.HomeBucket);
            Assert.Equal(["p1", "p2"], p.CompartmentPatientIds);
            Assert.True(p.NeedsLocator);
        }

        [Fact]
        public void GivenACoverage_WhenPlaced_ThenBeneficiaryWinsOverSubscriberAndPolicyHolder()
        {
            ResourcePlacement p = Place("""{"resourceType":"Coverage","id":"c","policyHolder":{"reference":"Patient/h"},"subscriber":{"reference":"Patient/s"},"beneficiary":{"reference":"Patient/b"}}""");

            Assert.Equal("b", p.PrimaryPatientId);
            Assert.Equal(["b", "h", "s"], p.CompartmentPatientIds);
        }

        [Fact]
        public void GivenSeveralReferencesInOneParam_WhenPlaced_ThenTheFirstInDocumentOrderWins()
        {
            ResourcePlacement p = Place("""{"resourceType":"Group","id":"g","member":[{"entity":{"reference":"Patient/x"}},{"entity":{"reference":"Patient/y"}}]}""");

            Assert.Equal("x", p.PrimaryPatientId);
        }

        [Theory]
        [InlineData("https://example.org/fhir/Patient/p1")]
        [InlineData("#p1")]
        [InlineData("patient/p1")]
        [InlineData("Patient?identifier=x|1")]
        [InlineData("Group/p1")]
        public void GivenNoLocalPatientReference_WhenPlaced_ThenTheResourceIsHashedButStillNeedsALocator(string reference)
        {
            ResourcePlacement p = Place($$$"""{"resourceType":"Observation","id":"o","subject":{"reference":"{{{reference}}}"}}""");

            Assert.Equal(PlacementReason.Hashed, p.Reason);
            Assert.Equal(PlacementHash.BucketForResource("Observation", "o"), p.HomeBucket);
            Assert.Empty(p.CompartmentPatientIds);
            Assert.True(p.NeedsLocator);
        }

        [Fact]
        public void GivenAVersionedPatientReference_WhenPlaced_ThenTheHistorySuffixIsIgnored()
        {
            ResourcePlacement p = Place("""{"resourceType":"Observation","id":"o","subject":{"reference":"Patient/p1/_history/3"}}""");

            Assert.Equal("p1", p.PrimaryPatientId);
        }

        [Fact]
        public void GivenALinkage_WhenPlaced_ThenTheFirstLocalPatientInAnyItemPlacesItAndTheOthersGetPointers()
        {
            // R4 Linkage-source is Linkage.item.resource, so item type does not matter; external ids also get pointers.
            ResourcePlacement p = Place("""
                {"resourceType":"Linkage","id":"l","item":[
                  {"type":"source","resource":{"reference":"Practitioner/x"}},
                  {"type":"alternate","resource":{"reference":"https://other.example.org/fhir/Patient/e"}},
                  {"type":"alternate","resource":{"reference":"Patient/z"}},
                  {"type":"source","resource":{"reference":"Patient/a"}},
                  {"type":"historical","resource":{"reference":"Patient/z"}}]}
                """);

            Assert.Equal(PlacementReason.Rule, p.Reason);
            Assert.Equal("z", p.PrimaryPatientId);
            Assert.Equal(PlacementHash.BucketForPatient("z"), p.HomeBucket);
            Assert.True(p.NeedsLocator);
            Assert.Equal(["a", "e"], p.PointerPatientIds());
        }

        [Fact]
        public void GivenALinkageWithASingleLocalPatient_WhenPlaced_ThenItHasNoPointers()
        {
            ResourcePlacement p = Place("""{"resourceType":"Linkage","id":"l","item":[{"type":"source","resource":{"reference":"Patient/a"}},{"type":"alternate","resource":{"reference":"Practitioner/b"}}]}""");

            Assert.Equal(PlacementHash.BucketForPatient("a"), p.HomeBucket);
            Assert.Empty(p.PointerPatientIds());
        }

        [Fact]
        public void GivenALinkageWithNoLocalPatient_WhenPlaced_ThenItIsHashedWithALocator()
        {
            ResourcePlacement p = Place("""{"resourceType":"Linkage","id":"l","item":[{"type":"source","resource":{"reference":"Practitioner/a"}}]}""");

            Assert.Equal(PlacementReason.Hashed, p.Reason);
            Assert.Equal(PlacementHash.BucketForResource("Linkage", "l"), p.HomeBucket);
            Assert.True(p.NeedsLocator);
        }

        [Theory]
        [InlineData("Practitioner")]
        [InlineData("Organization")]
        [InlineData("HealthcareService")]
        [InlineData("ValueSet")]
        public void GivenAReplicatedType_WhenPlaced_ThenItIsReplicatedWithAHashedHome(string type)
        {
            ResourcePlacement replicated = Place($$$"""{"resourceType":"{{{type}}}","id":"r","patient":{"reference":"Patient/p1"}}""");
            ResourcePlacement single = new ResourcePlacer(replicateReferenceTypes: false).Place(Parse($$"""{"resourceType":"{{type}}","id":"r"}"""));

            Assert.True(replicated.IsReplicated);
            Assert.Equal(PlacementHash.BucketForResource(type, "r"), replicated.HomeBucket);
            Assert.False(replicated.NeedsLocator);
            Assert.Equal(PlacementReason.Hashed, single.Reason);
            Assert.Equal(replicated.HomeBucket, single.HomeBucket);
        }

        [Fact]
        public void GivenADeviceWithAPatient_WhenPlaced_ThenItIsRulePlacedWithALocatorAndNoPointers()
        {
            ResourcePlacement p = Place("""{"resourceType":"Device","id":"d-1","patient":{"reference":"Patient/p-1"}}""");

            Assert.Equal(PlacementReason.Rule, p.Reason);
            Assert.Equal("p-1", p.PrimaryPatientId);
            Assert.Equal((short)3794, p.HomeBucket);
            Assert.True(p.NeedsLocator);
            Assert.Empty(p.PointerPatientIds());
        }

        [Fact]
        public void GivenADeviceWithOnlyAnExternalPatient_WhenPlaced_ThenItIsHashedWithALocatorAndAPointer()
        {
            ResourcePlacement p = Place("""{"resourceType":"Device","id":"d-1","patient":{"reference":"https://other.example.org/fhir/Patient/p-ext"}}""");

            Assert.Equal(PlacementReason.Hashed, p.Reason);
            Assert.Equal((short)9634, p.HomeBucket);
            Assert.True(p.NeedsLocator);
            Assert.Equal(["p-ext"], p.PointerPatientIds());
        }

        [Fact]
        public void GivenANonCompartmentType_WhenPlaced_ThenItIsHashedWithoutALocator()
        {
            ResourcePlacement p = Place("""{"resourceType":"Task","id":"t","for":{"reference":"Patient/p1"}}""");

            Assert.Equal(PlacementReason.Hashed, p.Reason);
            Assert.False(p.NeedsLocator);
        }

        private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

        private ResourcePlacement Place(string json) => _placer.Place(Parse(json));
    }
}
