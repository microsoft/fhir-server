// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.UnitTests
{
    public class ResourcePlacerTests
    {
        private readonly ResourcePlacer _placer = new();

        [Fact]
        public void GivenAPatient_WhenPlaced_ThenItIsKeyedByItsOwnIdAndLinkedPatientsAreInItsCompartment()
        {
            ResourcePlacement p = Place("""{"resourceType":"Patient","id":"a","link":[{"other":{"reference":"Patient/b"},"type":"seealso"}]}""");

            Assert.Equal(PlacementReason.Patient, p.Reason);
            Assert.Equal(PlacementHash.BucketForPatient("a"), p.HomeBucket);
            Assert.Equal(["a", "b"], p.CompartmentPatientIds);
            Assert.False(p.NeedsLocator);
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
        public void GivenALinkageWithAPatientSource_WhenPlaced_ThenItGoesToTheSourcePatient()
        {
            ResourcePlacement p = Place("""{"resourceType":"Linkage","id":"l","item":[{"type":"alternate","resource":{"reference":"Patient/z"}},{"type":"source","resource":{"reference":"Patient/a"}}]}""");

            Assert.Equal(PlacementReason.Linkage, p.Reason);
            Assert.Equal(PlacementHash.BucketForPatient("a"), p.HomeBucket);
            Assert.True(p.NeedsLocator);
        }

        [Fact]
        public void GivenALinkageWithANonPatientSource_WhenPlaced_ThenItIsHashed()
        {
            ResourcePlacement p = Place("""{"resourceType":"Linkage","id":"l","item":[{"type":"source","resource":{"reference":"Practitioner/a"}},{"type":"alternate","resource":{"reference":"Patient/z"}}]}""");

            Assert.Equal(PlacementReason.Hashed, p.Reason);
            Assert.Equal(PlacementHash.BucketForResource("Linkage", "l"), p.HomeBucket);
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
        public void GivenADeviceWithAPatient_WhenPlaced_ThenItIsPatientPlaced()
        {
            ResourcePlacement p = Place("""{"resourceType":"Device","id":"d","patient":{"reference":"Patient/p1"}}""");

            Assert.Equal(PlacementReason.PrimaryPatient, p.Reason);
            Assert.Equal("p1", p.PrimaryPatientId);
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
