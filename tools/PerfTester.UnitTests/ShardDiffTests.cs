// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------
using System.Text.Json;
using Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PerfTester.UnitTests
{
    public class ShardDiffTests
    {
        private static readonly DiffQuery Unsorted = new() { Category = "C", Name = "N", Query = "Observation?code=x" };
        private static readonly DiffQuery SortedByDate = new() { Category = "C", Name = "N", Query = "Observation?code=x&_sort=-date" };

        [Fact]
        public void GivenABundlePage_WhenCollected_ThenMatchesIncludesAndTotalAreKeptAndHarnessResourcesAndOutcomesSkipped()
        {
            using var doc = JsonDocument.Parse("""
                {"resourceType":"Bundle","total":3,"entry":[
                  {"search":{"mode":"match"},"resource":{"resourceType":"Observation","id":"o1","meta":{"versionId":"2"}}},
                  {"search":{"mode":"match"},"resource":{"resourceType":"Observation","id":"o2","meta":{"tag":[{"system":"https://github.com/microsoft/fhir-server/tools/PerfTester","code":"shard-diff"}]}}},
                  {"search":{"mode":"include"},"resource":{"resourceType":"Patient","id":"p1"}},
                  {"search":{"mode":"outcome"},"resource":{"resourceType":"OperationOutcome","id":"x"}}]}
                """);
            var set = new DiffResultSet { Status = 200 };

            DiffCollector.AddPage(set, doc.RootElement, Unsorted);

            Assert.Equal(3, set.Total);
            Assert.Equal(1, set.Excluded);
            var match = Assert.Single(set.Matches);
            Assert.Equal(("Observation/o1", "2"), (match.Key, match.VersionId));
            Assert.Equal(new[] { "Patient/p1" }, set.Includes.Keys);
        }

        [Fact]
        public void GivenResources_WhenHashed_ThenServerAssignedMetaAndPropertyOrderAreIgnoredButContentIsNot()
        {
            string Hash(string json)
            {
                using var doc = JsonDocument.Parse(json);
                return DiffCollector.Hash(doc.RootElement);
            }

            var a = Hash("""{"resourceType":"Patient","id":"p","meta":{"versionId":"1","lastUpdated":"2024-01-01T00:00:00Z","tag":[{"code":"t"}]},"gender":"male"}""");
            var b = Hash("""{"gender":"male","id":"p","meta":{"tag":[{"code":"t"}],"lastUpdated":"2025-06-01T00:00:00Z","versionId":"7"},"resourceType":"Patient"}""");
            var c = Hash("""{"resourceType":"Patient","id":"p","meta":{"tag":[{"code":"t"}]},"gender":"female"}""");

            Assert.Equal(a, b);
            Assert.NotEqual(a, c);
        }

        [Theory]
        [InlineData("o1,o2,o3", "o3,o1,o2", false, "Pass")]
        [InlineData("o1,o2,o3", "o1,o2", false, "Mismatch")]
        [InlineData("o1,o2", "o1,o2,o9", false, "Mismatch")]
        [InlineData("o1,o2,o3", "o1,o2,o4", true, "Inconclusive")]
        public void GivenUnsortedResults_WhenCompared_ThenSetsAreCompared(string baseline, string sharded, bool truncated, string expected)
        {
            var outcome = DiffComparer.Compare(Unsorted, Set(baseline, truncated: truncated), Set(sharded));

            Assert.Equal(Enum.Parse<DiffStatus>(expected), outcome.Status);
        }

        [Theory]
        [InlineData("o1:3,o2:2,o3:2,o4:1", "o1:3,o3:2,o2:2,o4:1", "Pass")]
        [InlineData("o1:3,o2:2,o4:1", "o2:2,o1:3,o4:1", "Mismatch")]
        [InlineData("o1:3,o2:2,o3:2", "o1:3,o2:2,o5:2", "Mismatch")]
        public void GivenSortedResults_WhenCompared_ThenOrderIsComparedAndTiesMayReorder(string baseline, string sharded, string expected)
        {
            var outcome = DiffComparer.Compare(SortedByDate, Set(baseline), Set(sharded));

            Assert.Equal(Enum.Parse<DiffStatus>(expected), outcome.Status);
        }

        [Fact]
        public void GivenTruncatedSortedResults_WhenTheLastTieGroupIsCut_ThenTheyAreNotAMismatch()
        {
            var outcome = DiffComparer.Compare(SortedByDate, Set("o1:3,o2:2,o3:2", truncated: true), Set("o1:3,o4:2,o2:2", truncated: true));

            Assert.Equal(DiffStatus.Inconclusive, outcome.Status);
        }

        [Fact]
        public void GivenTheSameKeysWithDifferentVersionsOrContent_WhenCompared_ThenItIsAMismatch()
        {
            var version = DiffComparer.Compare(Unsorted, Set("o1"), Set("o1", version: "2"));
            var content = DiffComparer.Compare(Unsorted, Set("o1"), Set("o1", hash: "other"));

            Assert.Equal(DiffStatus.Mismatch, version.Status);
            Assert.Contains(version.Details, d => d.Contains("version differs", StringComparison.Ordinal));
            Assert.Equal(DiffStatus.Mismatch, content.Status);
        }

        [Fact]
        public void GivenDifferentIncludes_WhenCompared_ThenItIsAMismatch()
        {
            var baseline = Set("o1");
            baseline.Includes["Patient/p1"] = new DiffEntry("Patient/p1", "1", "h", null);

            var outcome = DiffComparer.Compare(Unsorted, baseline, Set("o1"));

            Assert.Equal(DiffStatus.Mismatch, outcome.Status);
            Assert.Contains(outcome.Details, d => d.StartsWith("include missing from sharded", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(0, "Mismatch")]
        [InlineData(1, "Inconclusive")]
        public void GivenDifferentTotals_WhenCompared_ThenTheyMismatchUnlessHarnessResourcesWereExcluded(int excluded, string expected)
        {
            var query = new DiffQuery { Category = "C", Name = "N", Query = "Patient?_summary=count", Kind = DiffKind.Count };
            var baseline = Set(string.Empty, total: 10);
            baseline.Excluded = excluded;

            var outcome = DiffComparer.Compare(query, baseline, Set(string.Empty, total: 11));

            Assert.Equal(Enum.Parse<DiffStatus>(expected), outcome.Status);
        }

        [Theory]
        [InlineData(true, 200, 400, "ChainCap")]
        [InlineData(false, 200, 400, "Mismatch")]
        [InlineData(true, 400, 400, "Unsupported")]
        [InlineData(false, 200, 0, "Error")]
        public void GivenErrorStatuses_WhenCompared_ThenTheyAreClassified(bool chain, int baselineStatus, int shardedStatus, string expected)
        {
            var query = new DiffQuery { Category = "C", Name = "N", Query = "Observation?subject:Patient.identifier=x", Chain = chain };

            var outcome = DiffComparer.Compare(query, Set("o1", status: baselineStatus), Set(string.Empty, status: shardedStatus));

            Assert.Equal(Enum.Parse<DiffStatus>(expected), outcome.Status);
        }

        [Fact]
        public void GivenWriteScenarioFacts_WhenCompared_ThenAnyDifferenceIsAMismatch()
        {
            var baseline = new DiffScenarioResult { Name = "S", Facts = { "create: 201", "count: 1" } };
            var same = new DiffScenarioResult { Name = "S", Facts = { "create: 201", "count: 1" } };
            var different = new DiffScenarioResult { Name = "S", Facts = { "create: 201", "count: 2" } };

            Assert.Equal(DiffStatus.Pass, DiffComparer.CompareFacts("Writes", baseline, same).Status);
            var mismatch = DiffComparer.CompareFacts("Writes", baseline, different);
            Assert.Equal(DiffStatus.Mismatch, mismatch.Status);
            Assert.Equal("baseline 'count: 1', sharded 'count: 2'", Assert.Single(mismatch.Details));
        }

        [Fact]
        public void GivenRichSamples_WhenTheCorpusIsBuilt_ThenEveryCategoryIsCoveredDeterministicallyAndChainsAreFlagged()
        {
            var samples = RichSamples();

            var corpus = new DiffCorpusBuilder(samples, 3, 7).Build();
            var again = new DiffCorpusBuilder(samples, 3, 7).Build();

            Assert.Equal(DiffCorpusBuilder.Categories.ToHashSet(), corpus.Select(q => q.Category).ToHashSet());
            Assert.Equal(corpus.Select(q => q.Query), again.Select(q => q.Query));
            Assert.Equal(corpus.Count, corpus.Select(q => q.Query).Distinct().Count());
            Assert.All(corpus.Where(q => q.Query.Contains("_has:", StringComparison.Ordinal) || q.Query.Contains(".subject=", StringComparison.Ordinal) || q.Query.Contains(":Patient.identifier", StringComparison.Ordinal)), q => Assert.True(q.Chain, q.Query));
            Assert.Contains(corpus, q => q.Category == DiffCorpusBuilder.ExternalReference && q.Query == "Observation?performer=Patient/s2&_count=100");
            Assert.Equal("-date", corpus.First(q => q.Name == "ObservationByCodeDateDesc").Sort);
        }

        [Fact]
        public void GivenSampledPatients_WhenWritePatientsArePicked_ThenTheyAreOnDistinctShards()
        {
            var ids = TestSamples.Create(100).Patients.Select(p => p.Id).ToList();

            var picked = DiffWriteScenarios.PickPatients(ids, TestSamples.ShardCount);

            Assert.Equal(3, picked.Count);
            Assert.Equal(3, picked.Select(p => ShardPlacement.GetShard(p, TestSamples.ShardCount)).Distinct().Count());
        }

        [Theory]
        [InlineData("Patient/abc/_history/1", "abc")]
        [InlineData("https://fhir.example/Patient/abc/_history/1", "abc")]
        [InlineData("Observation/o1/_history/1", null)]
        public void GivenATransactionLocation_WhenParsed_ThenThePatientIdIsReturned(string location, string expected)
        {
            Assert.Equal(expected, DiffWriteScenarios.IdFromLocation(location, "Patient"));
        }

        private static DiffResultSet Set(string entries, bool truncated = false, string version = "1", string hash = "h", long? total = null, int status = 200)
        {
            var set = new DiffResultSet { Status = status, Truncated = truncated, Total = total };
            foreach (var entry in entries.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = entry.Split(':');
                set.Matches.Add(new DiffEntry("Observation/" + parts[0], version, hash, parts.Length > 1 ? parts[1] : null));
            }

            return set;
        }

        private static SampleSet RichSamples()
        {
            var samples = TestSamples.Create(20);
            samples.CrossPatient = new CrossPatientSamples
            {
                SecondaryPatients =
                {
                    new SampleSecondaryPatient { Id = "s1", Inbound = { new SampleInboundRef { Type = "Coverage", Id = "c1", Param = "subscriber", HomePatientId = "b1" } } },
                    new SampleSecondaryPatient { Id = "s2", Inbound = { new SampleInboundRef { Type = "Observation", Id = "o9", Param = "performer", HomePatientId = "s2", External = true } } },
                },
                Households = { new SampleHousehold { SubscriberId = "s1", MemberIds = { "b1" }, CoverageIds = { "c1" } } },
                Groups = { new SampleGroup { Id = "g1", Size = 5000, MemberIds = { "m1", "m2" } } },
                Appointments = { new SampleAppointment { Id = "a1", ParticipantIds = { "s1", "b1" } } },
                Links = { new SamplePatientLink { PatientId = "s1", OtherId = "l1" } },
                Unanchored = { new SampleResourceRef { Type = "Specimen", Id = "sp1" } },
                Indirect = { new SampleIndirect { Type = "Observation", Id = "o5", Via = "Specimen/sp2", PatientId = "patient-1" } },
                ReferenceTypes = { new SampleResourceRef { Type = "Practitioner", Id = "pr1", Name = "Smith" } },
            };
            return samples;
        }
    }
}
