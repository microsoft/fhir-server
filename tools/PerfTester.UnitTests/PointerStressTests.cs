// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------
using System.Text.Json;
using Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad;
using Xunit;

#pragma warning disable CA5394 // Test randomness.

namespace Microsoft.Health.Internal.Fhir.PerfTester.UnitTests
{
    public class PointerStressTests
    {
        [Theory]
        [InlineData("""{"resourceType":"Observation","performer":[{"reference":"Patient/b"}],"subject":{"reference":"Patient/a"}}""", "a")]
        [InlineData("""{"resourceType":"Coverage","payor":[{"reference":"Patient/x"}],"subscriber":{"reference":"Patient/s"},"beneficiary":{"reference":"Patient/b"}}""", "b")]
        [InlineData("""{"resourceType":"Observation","subject":{"reference":"https://other.example/fhir/Patient/x"},"performer":[{"reference":"#c1"},{"reference":"Patient/y"}]}""", "y")]
        [InlineData("""{"resourceType":"Appointment","participant":[{"actor":{"reference":"Practitioner/d"}},{"actor":{"reference":"Patient/p2"}},{"actor":{"reference":"Patient/p1"}}]}""", "p2")]
        [InlineData("""{"resourceType":"Specimen","collection":{"collector":{"reference":"Practitioner/d"}}}""", null)]
        public void GivenAResource_WhenTheHomePatientIsComputed_ThenThePlacementContractIsFollowed(string json, string expected)
        {
            using var doc = JsonDocument.Parse(json);

            Assert.Equal(expected, CompartmentRules.GetHomePatientId(doc.RootElement));
        }

        [Theory]
        [InlineData("Patient/p1", true, "p1", false)]
        [InlineData("https://other.example/fhir/Patient/p2", true, "p2", true)]
        [InlineData("#contained", false, null, false)]
        [InlineData("Practitioner/x", false, null, false)]
        public void GivenAReference_WhenParsed_ThenLocalAndAbsolutePatientReferencesAreRecognized(string reference, bool isPatient, string id, bool external)
        {
            bool parsed = CompartmentRules.TryParsePatientReference(reference, out var patientId, out var isExternal);

            Assert.Equal(isPatient, parsed);
            if (parsed)
            {
                Assert.Equal(id, patientId);
                Assert.Equal(external, isExternal);
            }
        }

        [Theory]
        [InlineData("Coverage")]
        [InlineData("Group")]
        [InlineData("Appointment")]
        [InlineData("CareTeam")]
        [InlineData("Communication")]
        public void GivenAMultiPatientResource_WhenBuilt_ThenItIsTaggedAndHomedOnTheFirstPatient(string resourceType)
        {
            var resource = PointerResourceFactory.Build(resourceType, null, new[] { "home", "other1", "other2" }, new Random(1));
            using var doc = JsonDocument.Parse(resource.ToJsonString());

            Assert.Equal("home", CompartmentRules.GetHomePatientId(doc.RootElement));
            var others = CompartmentRules.GetPatientReferences(doc.RootElement).Select(r => r.PatientId).ToHashSet();
            Assert.Contains("other1", others);
            Assert.Contains("other2", others);
            Assert.True(DiffCollector.IsHarnessResource(doc.RootElement));
        }

        [Fact]
        public void GivenAHousehold_WhenBuilt_ThenEveryCoverageNamesTheSubscriberAndTheShardSpanMatchesThePatients()
        {
            var bundle = PointerResourceFactory.BuildHousehold(new Random(3), 4, TestSamples.ShardCount);
            using var doc = JsonDocument.Parse(bundle.Json);
            var resources = doc.RootElement.GetProperty("entry").EnumerateArray().Select(e => e.GetProperty("resource")).ToList();
            var patients = resources.Where(r => r.GetProperty("resourceType").GetString() == "Patient").Select(r => r.GetProperty("id").GetString()).ToList();
            var coverages = resources.Where(r => r.GetProperty("resourceType").GetString() == "Coverage").ToList();

            Assert.Equal("transaction", doc.RootElement.GetProperty("type").GetString());
            Assert.Equal(4, patients.Count);
            Assert.Equal(4, coverages.Count);
            Assert.All(coverages, c => Assert.Equal("Patient/" + patients[0], c.GetProperty("subscriber").GetProperty("reference").GetString()));
            Assert.Equal(patients.ToHashSet(), coverages.Select(c => CompartmentRules.GetHomePatientId(c)).ToHashSet());
            Assert.Equal(patients.Select(p => ShardPlacement.GetShard(p, TestSamples.ShardCount)).ToHashSet(), bundle.Shards.ToHashSet());
        }

        [Fact]
        public void GivenAMembershipUpdate_WhenGenerated_ThenTheIdIsStablePerSlotAndThePatientsAreOnDistinctShards()
        {
            var pools = TestSamples.Pools();
            var factory = new RequestFactory(pools, new TransactionConfig(), 0);
            var entry = new MixEntry { Name = "M", Kind = CallKind.MembershipUpdate, ResourceType = "Group", PoolSize = 1, MinPatients = 3, MaxPatients = 3 };

            var first = factory.Create(entry, new Random(1));
            var second = factory.Create(entry, new Random(2));

            Assert.Equal(HttpMethod.Put, first.Method);
            Assert.Equal(first.RelativeUrl, second.RelativeUrl);
            foreach (var request in new[] { first, second })
            {
                using var doc = JsonDocument.Parse(request.Body);
                var members = CompartmentRules.GetPatientReferences(doc.RootElement).Select(r => r.PatientId).Distinct().ToList();
                Assert.Equal(3, members.Count);
                Assert.Equal(pools.All[0].Id, CompartmentRules.GetHomePatientId(doc.RootElement));
                Assert.Equal(3, members.Select(m => ShardPlacement.GetShard(m, TestSamples.ShardCount)).Distinct().Count());
            }
        }

        [Fact]
        public void GivenAProfile_WhenApplied_ThenNamedWeightsAreSetAndOthersTakeTheDefault()
        {
            var config = Config("Pointer-Stress");

            config.ApplyProfile();

            Assert.Equal(new[] { 0d, 5d, 0d }, config.Mix.Select(m => m.Weight));
        }

        [Theory]
        [InlineData("realistic")]
        [InlineData("pointer-stress")]
        public void GivenTheShippedWorkload_WhenAProfileIsApplied_ThenItValidatesAndEnablesThePointerPath(string profile)
        {
            var config = WorkloadConfig.Load(Path.Combine(AppContext.BaseDirectory, "ShardLoad", "workload.json"));
            config.Profile = profile;

            config.ApplyProfile();
            config.Validate();

            Assert.Contains(config.Mix, m => m.Category.StartsWith("Pointer", StringComparison.Ordinal) && m.Weight > 0);
            Assert.Contains(config.Mix, m => m.Category == "SinglePatient" && m.Weight > 0);
        }

        [Theory]
        [InlineData("missing", null)]
        [InlineData("pointer-stress", "Unknown")]
        public void GivenAnUnknownProfileOrEntry_WhenApplied_ThenItThrows(string profile, string extraWeight)
        {
            var config = Config(profile);
            if (extraWeight != null)
            {
                config.Profiles["pointer-stress"].Weights[extraWeight] = 1;
            }

            Assert.Throws<InvalidOperationException>(() => config.ApplyProfile());
        }

        [Fact]
        public void GivenInboundReferences_WhenCheckedForThePointerPath_ThenOnlyExternalOrOtherShardHomesCount()
        {
            var ids = Enumerable.Range(0, 200).Select(i => $"p{i}").ToList();
            var secondary = ids[0];
            int shard = ShardPlacement.GetShard(secondary, TestSamples.ShardCount);
            var sameShard = ids.Skip(1).First(i => ShardPlacement.GetShard(i, TestSamples.ShardCount) == shard);
            var otherShard = ids.First(i => ShardPlacement.GetShard(i, TestSamples.ShardCount) != shard);

            Assert.True(CrossPatientPools.IsPointer(secondary, new SampleInboundRef { HomePatientId = otherShard }, TestSamples.ShardCount));
            Assert.False(CrossPatientPools.IsPointer(secondary, new SampleInboundRef { HomePatientId = sameShard }, TestSamples.ShardCount));
            Assert.False(CrossPatientPools.IsPointer(secondary, new SampleInboundRef { HomePatientId = secondary }, TestSamples.ShardCount));
            Assert.True(CrossPatientPools.IsPointer(secondary, new SampleInboundRef { HomePatientId = secondary, External = true }, TestSamples.ShardCount));
        }

        [Theory]
        [InlineData("Coverage", false, null, true)]
        [InlineData("Coverage.subscriber", false, null, true)]
        [InlineData("Coverage.beneficiary", false, null, false)]
        [InlineData("Appointment.actor,Coverage", false, null, true)]
        [InlineData("*", false, true, false)]
        [InlineData(null, true, true, true)]
        public void GivenAFilter_WhenMatchedAgainstAnInboundReference_ThenTypeParamAndExternalAreHonored(string filter, bool external, bool? wantExternal, bool expected)
        {
            var inbound = new SampleInboundRef { Type = "Coverage", Param = "subscriber", External = external };

            Assert.Equal(expected, CrossPatientPools.Matches(inbound, filter, wantExternal));
        }

        [Fact]
        public void GivenMultiPatientResources_WhenCollected_ThenSecondaryPatientsHouseholdsGroupsAndExternalReferencesAreRecorded()
        {
            var collector = new CrossPatientCollector();
            Add(collector, """{"resourceType":"Coverage","id":"c1","beneficiary":{"reference":"Patient/b"},"subscriber":{"reference":"Patient/s"},"payor":[{"display":"x"}]}""");
            Add(collector, """{"resourceType":"Observation","id":"o1","subject":{"reference":"Patient/a"},"performer":[{"reference":"https://other.example/fhir/Patient/a"}]}""");
            Add(collector, """{"resourceType":"Group","id":"g1","quantity":5000,"member":[{"entity":{"reference":"Patient/m1"}},{"entity":{"reference":"Patient/m2"}}]}""");
            Add(collector, """{"resourceType":"Patient","id":"p1","link":[{"other":{"reference":"Patient/p2"}},{"other":{"reference":"https://other.example/fhir/Patient/p3"}},{"other":{"reference":"Patient/p1"}}]}""");

            var samples = collector.Build();

            var subscriber = Assert.Single(samples.SecondaryPatients, s => s.Id == "s");
            var coverage = Assert.Single(subscriber.Inbound);
            Assert.Equal(("Coverage", "c1", "subscriber", "b", false), (coverage.Type, coverage.Id, coverage.Param, coverage.HomePatientId, coverage.External));
            var household = Assert.Single(samples.Households);
            Assert.Equal("s", household.SubscriberId);
            Assert.Equal(new[] { "b" }, household.MemberIds);
            Assert.Equal(new[] { "c1" }, household.CoverageIds);
            var external = Assert.Single(samples.SecondaryPatients, s => s.Id == "a").Inbound.Single();
            Assert.True(external.External);
            Assert.Equal("performer", external.Param);
            var group = Assert.Single(samples.Groups);
            Assert.Equal(5000, group.Size);
            Assert.Equal(new[] { "m1", "m2" }, group.MemberIds);
            Assert.Equal(
                new[] { ("p1", "p2", false, (string)null), ("p1", "p3", true, "https://other.example/fhir/Patient/p3") },
                samples.Links.Select(l => (l.PatientId, l.OtherId, l.External, l.Reference)).OrderBy(l => l.OtherId, StringComparer.Ordinal));
        }

        [Fact]
        public void GivenNoCrossPatientSamples_WhenAPointerCallIsGenerated_ThenItFailsWithAHint()
        {
            var factory = new RequestFactory(TestSamples.Pools(), new TransactionConfig(), 0);
            var entry = new MixEntry { Name = "GroupByMember", Query = "Group?member=Patient/{groupMemberId}" };

            var ex = Assert.Throws<InvalidOperationException>(() => factory.Create(entry, new Random(1)));

            Assert.Contains("--cross-patient-samples", ex.Message, StringComparison.Ordinal);
        }

        private static void Add(CrossPatientCollector collector, string json)
        {
            using var doc = JsonDocument.Parse(json);
            collector.Add(doc.RootElement);
        }

        private static WorkloadConfig Config(string profile)
        {
            var config = new WorkloadConfig
            {
                Profile = profile,
                Mix =
                {
                    new MixEntry { Name = "A", Query = "Patient", Weight = 1 },
                    new MixEntry { Name = "B", Query = "Patient", Weight = 2 },
                    new MixEntry { Name = "C", Query = "Patient", Weight = 3 },
                },
            };
            config.Profiles["pointer-stress"] = new WorkloadProfile { DefaultWeight = 0, Weights = { ["b"] = 5 } };
            return config;
        }
    }
}
