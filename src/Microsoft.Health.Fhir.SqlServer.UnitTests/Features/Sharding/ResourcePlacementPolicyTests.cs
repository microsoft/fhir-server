// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    [Collection(Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.ModelInfoProviderSerialCollection.Name)]
    public class ResourcePlacementPolicyTests
    {
        private readonly PrimaryPatientResolver _resolver;

        public ResourcePlacementPolicyTests()
        {
            ModelInfoProvider.SetProvider(MockModelInfoProviderBuilder.Create(FhirSpecification.R4).AddKnownTypes("Group").Build());

            var compartments = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                { "Observation", new[] { "performer", "subject" } },
                { "ExplanationOfBenefit", new[] { "provider", "beneficiary", "patient", "subject" } },
                { "Device", new[] { "patient" } },
                { "Patient", new[] { "link" } },

                // R4 lists Linkage in the Patient compartment without parameters.
                { "Linkage", Array.Empty<string>() },
            };

            ICompartmentDefinitionManager manager = Substitute.For<ICompartmentDefinitionManager>();
            manager
                .TryGetSearchParamsInDefinitionOrder(Arg.Any<string>(), CompartmentType.Patient, out Arg.Any<IReadOnlyList<string>>())
                .Returns(call =>
                {
                    bool found = compartments.TryGetValue(call.ArgAt<string>(0), out string[] parameters);
                    call[2] = found ? parameters : null;
                    return found;
                });

            _resolver = new PrimaryPatientResolver(manager);
        }

        [Fact]
        public void GivenACompartmentDefinition_WhenOrderingParameters_ThenPreferredParametersComeFirst()
        {
            Assert.Equal(new[] { "subject", "patient", "beneficiary", "provider" }, _resolver.GetOrderedParameters("ExplanationOfBenefit"));
            Assert.Equal(new[] { "subject", "performer" }, _resolver.GetOrderedParameters("Observation"));
            Assert.Empty(_resolver.GetOrderedParameters("Organization"));
        }

        [Fact]
        public void GivenReferencesInSeveralParameters_WhenResolving_ThenParameterOrderThenDocumentOrderWins()
        {
            SearchIndexEntry[] indices =
            {
                Reference("performer", "Patient", "p-perf"),
                Reference("subject", "Patient", "p-b"),
                Reference("subject", "Patient", "p-a"),
                Reference("performer", "Patient", "p-b"),
            };

            Assert.Equal("p-b", _resolver.ResolvePrimaryPatient("Observation", indices));
            Assert.Equal(new[] { "p-b", "p-a", "p-perf" }, _resolver.GetCompartmentPatients("Observation", indices));
        }

        [Fact]
        public void GivenNonPatientOrExternalReferences_WhenResolving_ThenTheyAreIgnored()
        {
            SearchIndexEntry[] indices =
            {
                Reference("subject", "Group", "g-1"),
                Reference("subject", "Patient", "p-ext", new Uri("https://other.example.org/fhir/")),
                Reference("performer", "Patient", "p-local"),
            };

            Assert.Equal(new[] { "p-local" }, _resolver.GetCompartmentPatients("Observation", indices));
        }

        [Fact]
        public void GivenAnExternalPatientReference_WhenGettingPointerPatients_ThenItGetsAPointerButDoesNotPlaceTheResource()
        {
            ResourcePlacementPolicy policy = CreatePolicy();
            SearchIndexEntry[] indices =
            {
                Reference("subject", "Patient", "p-ext", new Uri("https://other.example.org/fhir/")),
                Reference("performer", "Patient", "p-local"),
                Reference("performer", "Patient", "p-local", new Uri("https://other.example.org/fhir/")),
            };

            Assert.Equal(new[] { "p-local", "p-ext" }, policy.GetCompartmentPatients("Observation", indices));
            Assert.Equal("p-local", policy.Place("Observation", "obs-1", indices).PrimaryPatientId);
        }

        [Fact]
        public void GivenIdsDifferingOnlyInCase_WhenResolving_ThenBothAreKept()
        {
            SearchIndexEntry[] indices =
            {
                Reference("subject", "Patient", "PAT-1"),
                Reference("performer", "Patient", "pat-1"),
            };

            Assert.Equal(new[] { "PAT-1", "pat-1" }, _resolver.GetCompartmentPatients("Observation", indices));
        }

        [Fact]
        public void GivenAPatient_WhenPlacing_ThenItsIdIsHashed()
        {
            ResourcePlacement placement = CreatePolicy().Place(KnownResourceTypes.Patient, "123", Array.Empty<SearchIndexEntry>());

            Assert.Equal(PlacementKind.Patient, placement.Kind);
            Assert.Equal(ShardPlacementHash.GetPatientBucket("123"), placement.Bucket);
            Assert.Equal("123", placement.PrimaryPatientId);
        }

        [Fact]
        public void GivenACompartmentMember_WhenPlacing_ThenItFollowsThePrimaryPatient()
        {
            ResourcePlacementPolicy policy = CreatePolicy();
            SearchIndexEntry[] indices =
            {
                Reference("performer", "Patient", "p-2"),
                Reference("subject", "Patient", "p-1"),
            };

            ResourcePlacement placement = policy.Place("Observation", "obs-1", indices);

            Assert.Equal(PlacementKind.PatientCompartment, placement.Kind);
            Assert.Equal(ShardPlacementHash.GetPatientBucket("p-1"), placement.Bucket);
            Assert.Equal("p-1", placement.PrimaryPatientId);
            Assert.Equal(new[] { "p-2" }, placement.SecondaryPatientIds);
            Assert.True(policy.IsLocated("Observation"));
            Assert.True(policy.HasCompartmentPointers("Observation"));
            Assert.False(policy.TryGetComputedBucket("Observation", "obs-1", out _));
        }

        [Fact]
        public void GivenADevice_WhenPlacing_ThenItIsPatientPlacedNotReplicated()
        {
            ResourcePlacementPolicy policy = CreatePolicy();

            ResourcePlacement placement = policy.Place("Device", "d-1", new[] { Reference("patient", "Patient", "p-1") });

            Assert.False(policy.IsReplicated("Device"));
            Assert.Equal(PlacementKind.PatientCompartment, placement.Kind);
            Assert.Equal(ShardPlacementHash.GetPatientBucket("p-1"), placement.Bucket);
        }

        [Fact]
        public void GivenACompartmentMemberWithoutAPatient_WhenPlacing_ThenItIsHashed()
        {
            ResourcePlacement placement = CreatePolicy().Place("Observation", "obs-1", Array.Empty<SearchIndexEntry>());

            Assert.Equal(PlacementKind.Hashed, placement.Kind);
            Assert.Equal(ShardPlacementHash.GetResourceBucket("Observation", "obs-1"), placement.Bucket);
        }

        [Fact]
        public void GivenAReplicatedType_WhenPlacing_ThenItIsReplicatedWithAHashedHome()
        {
            ResourcePlacementPolicy policy = CreatePolicy();

            ResourcePlacement placement = policy.Place("Organization", "org-1", Array.Empty<SearchIndexEntry>());

            Assert.Equal(PlacementKind.Replicated, placement.Kind);
            Assert.Equal((short)14994, placement.Bucket);
            Assert.False(policy.IsLocated("Organization"));
            Assert.True(policy.TryGetComputedBucket("Organization", "org-1", out short bucket));
            Assert.Equal((short)14994, bucket);
        }

        [Fact]
        public void GivenAPlacementRule_WhenPlacing_ThenOnlyTheRuleParameterPlacesTheResource()
        {
            ResourcePlacementPolicy policy = CreatePolicy();
            SearchIndexEntry[] indices =
            {
                Reference("author", "Patient", "p-author"),
                Reference("source", "Patient", "p-source"),
            };

            ResourcePlacement placement = policy.Place("Linkage", "l-1", indices);

            Assert.Equal(PlacementKind.Rule, placement.Kind);
            Assert.Equal(ShardPlacementHash.GetPatientBucket("p-source"), placement.Bucket);
            Assert.Empty(placement.SecondaryPatientIds);
            Assert.True(policy.IsLocated("Linkage"));
            Assert.False(policy.HasCompartmentPointers("Linkage"));
            Assert.Empty(policy.GetCompartmentPatients("Linkage", indices));
        }

        [Fact]
        public void GivenAPatientWithLinks_WhenGettingPointerPatients_ThenEachLinkedPatientGetsAPointerAndThePatientIsPlacedByItsId()
        {
            ResourcePlacementPolicy policy = CreatePolicy();
            SearchIndexEntry[] indices =
            {
                Reference("link", "Patient", "p-other", new Uri("https://other.example.org/fhir/")),
                Reference("link", "Patient", "p-linked"),
            };

            ResourcePlacement placement = policy.Place(KnownResourceTypes.Patient, "p-1", indices);

            Assert.True(policy.HasCompartmentPointers(KnownResourceTypes.Patient));
            Assert.False(policy.IsLocated(KnownResourceTypes.Patient));
            Assert.Equal(new[] { "p-linked", "p-other" }, policy.GetCompartmentPatients(KnownResourceTypes.Patient, indices));
            Assert.Equal(ShardPlacementHash.GetPatientBucket("p-1"), placement.Bucket);
        }

        [Fact]
        public void GivenANonCompartmentType_WhenPlacing_ThenItIsHashed()
        {
            ResourcePlacementPolicy policy = CreatePolicy();

            ResourcePlacement placement = policy.Place("Group", "g-1", new[] { Reference("member", "Patient", "p-1") });

            Assert.Equal(PlacementKind.Hashed, placement.Kind);
            Assert.Equal(ShardPlacementHash.GetResourceBucket("Group", "g-1"), placement.Bucket);
            Assert.False(policy.IsLocated("Group"));
        }

        [Fact]
        public void GivenConfiguredReplicatedTypes_WhenPlacing_ThenTheyReplaceTheDefaults()
        {
            ResourcePlacementPolicy policy = CreatePolicy(new ShardingConfiguration { ReplicatedResourceTypes = new[] { "Observation" } });

            Assert.True(policy.IsReplicated("Observation"));
            Assert.False(policy.IsReplicated("Organization"));
            Assert.False(policy.IsLocated("Observation"));
        }

        private ResourcePlacementPolicy CreatePolicy(ShardingConfiguration configuration = null)
            => new ResourcePlacementPolicy(_resolver, Options.Create(configuration ?? new ShardingConfiguration()));

        private static SearchIndexEntry Reference(string code, string type, string id, Uri baseUri = null)
            => new SearchIndexEntry(
                new SearchParameterInfo(code, code),
                new ReferenceSearchValue(ReferenceKind.InternalOrExternal, baseUri, type, id));
    }
}
