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
        public void GivenATruncatedIncludesPage_WhenItsIncludesLinkIsFollowed_ThenEveryResourceIsAnIncludeAndTheTotalIsKept()
        {
            using var search = JsonDocument.Parse("""
                {"resourceType":"Bundle","total":1,"link":[
                  {"relation":"self","url":"https://s/Patient?_id=p1&_revinclude=Observation:subject"},
                  {"relation":"related","url":"https://s/Patient/$includes?_id=p1&includesCt=abc"}],
                 "entry":[{"search":{"mode":"match"},"resource":{"resourceType":"Patient","id":"p1"}},
                  {"search":{"mode":"include"},"resource":{"resourceType":"Observation","id":"o1"}}]}
                """);
            using var includes = JsonDocument.Parse("""
                {"resourceType":"Bundle","total":99,"entry":[
                  {"search":{"mode":"match"},"resource":{"resourceType":"Observation","id":"o2"}},
                  {"resource":{"resourceType":"Observation","id":"o1"}},
                  {"search":{"mode":"outcome"},"resource":{"resourceType":"OperationOutcome","id":"x"}}]}
                """);
            var set = new DiffResultSet { Status = 200 };

            DiffCollector.AddPage(set, search.RootElement, Unsorted);
            DiffCollector.AddIncludesPage(set, includes.RootElement, Unsorted);

            Assert.Equal("https://s/Patient/$includes?_id=p1&includesCt=abc", FhirBundle.IncludesLink(search.RootElement));
            Assert.Null(FhirBundle.IncludesLink(includes.RootElement));
            Assert.Equal(1, set.Total);
            Assert.Equal(new[] { "Patient/p1" }, set.Matches.Select(m => m.Key));
            Assert.Equal(new[] { "Observation/o1", "Observation/o2" }, set.Includes.Keys.Order());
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

        [Theory]
        [InlineData("family", "Abernathy524")]
        [InlineData("-family", "Rippin620")]
        [InlineData("birthdate", "")]
        public void GivenAPatientWithSeveralNames_WhenItsSortValueIsRead_ThenTheLowestFamilySortsAscendingAndTheHighestDescending(string sort, string expected)
        {
            using var patient = JsonDocument.Parse("""{"resourceType":"Patient","id":"p","name":[{"family":"Rippin620"},{"given":["A"]},{"family":"abernathy524"},{"family":"Abernathy524"}]}""");

            var value = DiffCollector.SortValue(patient.RootElement, sort);

            Assert.Equal(expected, value, ignoreCase: true);
        }

        [Fact]
        public void GivenTruncatedSortedResults_WhenTheLastTieGroupIsCut_ThenTheyAreNotAMismatch()
        {
            var outcome = DiffComparer.Compare(SortedByDate, Set("o1:3,o2:2,o3:2", truncated: true), Set("o1:3,o4:2,o2:2", truncated: true));

            Assert.Equal(DiffStatus.Inconclusive, outcome.Status);
        }

        [Theory]
        [InlineData("Observation?subject:missing=true&_count=100", "Observation?subject:missing=true&_elements=id&_count=1000")]
        [InlineData("Patient/p1/*?_count=100", "Patient/p1/*?_elements=id&_count=1000")]
        [InlineData("Patient/p1/$everything?_count=100", "Patient/p1/$everything")]
        [InlineData("Observation?code=x&_sort=-date", null)]
        [InlineData("Patient?_id=p1&_revinclude=Coverage:subscriber", null)]
        [InlineData("Observation?_summary=count", null)]
        public void GivenAQuery_WhenItsCompletionFormIsDerived_ThenOnlyUnsortedPlainSearchesHaveOne(string query, string expected)
        {
            Assert.Equal(expected, new DiffQuery { Query = query }.CompletionQuery);
        }

        [Theory]
        [InlineData("o1,o2,o3", "o3,o2,o1", "Pass")]
        [InlineData("o1,o2,o3", "o1,o2", "Mismatch")]
        public void GivenATruncatedInconclusiveSearch_WhenCompleted_ThenTheCompleteSetsDecide(string baseline, string sharded, string expected)
        {
            var query = new DiffQuery { Category = "C", Name = "N", Query = "Observation?code=x&_count=1" };
            var truncated = DiffComparer.Compare(query, Set("o1", truncated: true), Set("o2", truncated: true));
            Assert.True(DiffComparer.NeedsCompletion(query, truncated));

            var outcome = DiffComparer.Complete(truncated, query.ToCompletion(), Set(baseline), Set(sharded));

            Assert.Equal(Enum.Parse<DiffStatus>(expected), outcome.Status);
            Assert.Equal(query.Query, outcome.Query);
            Assert.StartsWith("completed with Observation?code=x&_elements=id&_count=1000", outcome.Details[0], StringComparison.Ordinal);
        }

        [Fact]
        public void GivenACompletionForm_WhenItSubsetsWithElements_ThenOnlyKeysAndVersionsAreCompared()
        {
            var subsetted = new DiffQuery { Query = "Patient/p1/*?_count=100" }.ToCompletion();
            var everything = new DiffQuery { Query = "Patient/p1/$everything?_count=100" }.ToCompletion();
            using var withSubject = JsonDocument.Parse("""{"resourceType":"Bundle","entry":[{"resource":{"resourceType":"Observation","id":"o1","status":"final","subject":{"reference":"Patient/p1"}}}]}""");
            using var withoutSubject = JsonDocument.Parse("""{"resourceType":"Bundle","entry":[{"resource":{"resourceType":"Observation","id":"o1","status":"final"}}]}""");
            var baseline = new DiffResultSet { Status = 200 };
            var sharded = new DiffResultSet { Status = 200 };

            DiffCollector.AddPage(baseline, withSubject.RootElement, subsetted);
            DiffCollector.AddPage(sharded, withoutSubject.RootElement, subsetted);

            Assert.True(subsetted.IdsOnly);
            Assert.False(everything.IdsOnly);
            Assert.Equal(DiffStatus.Pass, DiffComparer.Compare(subsetted, baseline, sharded).Status);
        }

        [Fact]
        public void GivenACompletionThatIsItselfTruncated_WhenCompleted_ThenTheOutcomeStaysInconclusive()
        {
            var query = new DiffQuery { Category = "C", Name = "N", Query = "Observation?code=x&_count=1" };
            var truncated = DiffComparer.Compare(query, Set("o1", truncated: true), Set("o2", truncated: true));

            var outcome = DiffComparer.Complete(truncated, query.ToCompletion(), Set("o1,o2", truncated: true), Set("o2,o3", truncated: true));

            Assert.Equal(DiffStatus.Inconclusive, outcome.Status);
            Assert.Contains(outcome.Details, d => d.StartsWith("completion ", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("same", "Pass")]
        [InlineData("differentIdentifier", "Mismatch")]
        [InlineData("presentOnOtherServer", "Mismatch")]
        [InlineData("noIdentifier", "Mismatch")]
        public async Task GivenTransactionCreatedResourcesWithServerAssignedIds_WhenReconciled_ThenOnlyIdentifierAnchoredTwinsAbsentFromTheOtherServerPair(string variant, string expected)
        {
            // As a postload transaction: a urn:uuid Patient (identified), an Encounter for it, and an Observation for both, POSTed to each server.
            string Patient(string id, string value) => variant == "noIdentifier"
                ? $$$"""{"resourceType":"Patient","id":"{{{id}}}","name":[{"family":"Transaction"}]}"""
                : $$$"""{"resourceType":"Patient","id":"{{{id}}}","identifier":[{"system":"urn:txn","value":"{{{value}}}"}]}""";
            string Encounter(string id, string patient) => $$$"""{"resourceType":"Encounter","id":"{{{id}}}","status":"finished","subject":{"reference":"Patient/{{{patient}}}"}}""";
            string Observation(string id, string patient, string encounter, string value) =>
                $$$"""{"resourceType":"Observation","id":"{{{id}}}","meta":{"versionId":"1"},"subject":{"reference":"Patient/{{{patient}}}"},"encounter":{"reference":"Encounter/{{{encounter}}}"},"performer":[{"reference":"Patient/shared"}],"valueQuantity":{"value":{{{value}}}}}""";
            var shared = variant == "noIdentifier"
                ? """{"resourceType":"Patient","id":"shared"}"""
                : """{"resourceType":"Patient","id":"shared","identifier":[{"system":"urn:s","value":"1"}]}""";
            var baselineServer = new Dictionary<string, string>
            {
                ["Patient/pb"] = Patient("pb", "txn-2-30"),
                ["Encounter/eb"] = Encounter("eb", "pb"),
                ["Observation/ob"] = Observation("ob", "pb", "eb", "170.0"),
                ["Patient/shared"] = shared,
            };
            var shardedServer = new Dictionary<string, string>
            {
                ["Patient/ps"] = Patient("ps", variant == "differentIdentifier" ? "txn-2-31" : "txn-2-30"),
                ["Encounter/es"] = Encounter("es", "ps"),
                ["Observation/os"] = Observation("os", "ps", "es", "170"),
                ["Patient/shared"] = shared,
            };
            if (variant == "presentOnOtherServer")
            {
                shardedServer["Observation/ob"] = baselineServer["Observation/ob"];
            }

            var query = new DiffQuery { Category = "C", Name = "N", Query = "Observation?performer=Patient/shared" };
            var baseline = new DiffResultSet { Status = 200, Total = 2 };
            baseline.Matches.Add(new DiffEntry("Observation/o1", "1", "h", null));
            baseline.Matches.Add(new DiffEntry("Observation/ob", "1", "hb", null));
            var sharded = new DiffResultSet { Status = 200, Total = 2 };
            sharded.Matches.Add(new DiffEntry("Observation/o1", "1", "h", null));
            sharded.Matches.Add(new DiffEntry("Observation/os", "1", "hs", null));
            var mismatch = DiffComparer.Compare(query, baseline, sharded);
            Assert.True(DiffReconciler.NeedsReconcile(query, mismatch));

            var outcome = await DiffReconciler.ReconcileAsync(query, mismatch, Reader(baselineServer), Reader(shardedServer), CancellationToken.None);

            Assert.Equal(Enum.Parse<DiffStatus>(expected), outcome.Status);
            if (outcome.Status == DiffStatus.Pass)
            {
                Assert.Equal("paired 1 server-assigned ids by logical key (baseline = sharded): Observation/ob = sharded Observation/os", outcome.Details[0]);
                Assert.Equal(2, outcome.Sharded.MatchCount);
            }
            else
            {
                Assert.Contains(outcome.Details, d => d.Contains("Observation/ob", StringComparison.Ordinal));
            }
        }

        [Fact]
        public void GivenAMismatchOfVersionsOnly_WhenCheckedForReconciliation_ThenItIsNotReconciled()
        {
            var outcome = DiffComparer.Compare(Unsorted, Set("o1"), Set("o1", version: "2"));

            Assert.False(DiffReconciler.NeedsReconcile(Unsorted, outcome));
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

        [Theory]
        [InlineData(410, 410, "Pass")]
        [InlineData(410, 200, "Mismatch")]
        [InlineData(404, 410, "Mismatch")]
        public void GivenAnExpectedStatus_WhenCompared_ThenBothServersMustReturnIt(int baselineStatus, int shardedStatus, string expected)
        {
            var query = new DiffQuery { Category = "C", Name = "N", Query = "Patient/d1", Kind = DiffKind.Read, ExpectStatus = 410 };

            var outcome = DiffComparer.Compare(query, Set(string.Empty, status: baselineStatus), Set(string.Empty, status: shardedStatus));

            Assert.Equal(Enum.Parse<DiffStatus>(expected), outcome.Status);
        }

        [Theory]
        [InlineData("o1,o2", "o1,o2", "Pass", 0)]
        [InlineData("o2", "o2", "Mismatch", 2)]
        public void GivenAnExpectedMatch_WhenCompared_ThenBothServersMustReturnIt(string baseline, string sharded, string expected, int missing)
        {
            var query = new DiffQuery { Category = "C", Name = "N", Query = "Observation?subject=Patient/p&_id=o1", ExpectMatch = "Observation/o1" };

            var outcome = DiffComparer.Compare(query, Set(baseline), Set(sharded));

            Assert.Equal(Enum.Parse<DiffStatus>(expected), outcome.Status);
            Assert.Equal(missing, outcome.Details.Count(d => d.StartsWith("expected match Observation/o1 missing", StringComparison.Ordinal)));
        }

        [Fact]
        public void GivenAnExpectedMatchTheHarnessRewrote_WhenCompared_ThenItIsInconclusive()
        {
            var query = new DiffQuery { Category = "C", Name = "N", Query = "Observation?subject=Patient/p&_id=o1", ExpectMatch = "Observation/o1" };
            var baseline = Set(string.Empty);
            baseline.ExcludedKeys.Add("Observation/o1");
            baseline.Excluded = 1;

            var outcome = DiffComparer.Compare(query, baseline, Set("o1"));

            Assert.Equal(DiffStatus.Mismatch, outcome.Status);
            Assert.DoesNotContain(outcome.Details, d => d.Contains("missing from baseline", StringComparison.Ordinal));

            var sharded = Set(string.Empty);
            sharded.ExcludedKeys.Add("Observation/o1");
            sharded.Excluded = 1;
            Assert.Equal(DiffStatus.Inconclusive, DiffComparer.Compare(query, baseline, sharded).Status);
        }

        [Fact]
        public void GivenAPostPostloadReport_WhenDeserialized_ThenThePostloadBlockIsRead()
        {
            const string json = """
                {"secondaryPatients":[],"postload":{"deletedPatientIds":["d1","d2"],"updatedResources":[{"type":"Observation","id":"o1","subject":"p9"}]}}
                """;

            var samples = System.Text.Json.JsonSerializer.Deserialize<CrossPatientSamples>(json, SampleStore.JsonOptions);

            Assert.Equal(new[] { "d1", "d2" }, samples.Postload.DeletedPatientIds);
            var updated = Assert.Single(samples.Postload.UpdatedResources);
            Assert.Equal(("Observation", "o1", "p9"), (updated.Type, updated.Id, updated.SubjectPatientId));
        }

        [Fact]
        public void GivenPostloadBlocks_WhenMergedAndApplied_ThenTheyAreUnitedAndDeletedPatientsLeaveTheSamples()
        {
            var samples = TestSamples.Create(5);
            samples.CrossPatient = new CrossPatientSamples { Postload = new SamplePostload { DeletedPatientIds = { "patient-1" } } };
            samples.CrossPatient.Merge(new CrossPatientSamples
            {
                Postload = new SamplePostload
                {
                    DeletedPatientIds = { "patient-1", "patient-3" },
                    UpdatedResources = { new SampleUpdatedResource { Type = "Observation", Id = "o1", Subject = "Patient/patient-2" } },
                },
            });

            int removed = samples.RemoveDeletedPatients();

            Assert.Equal(new[] { "patient-1", "patient-3" }, samples.CrossPatient.Postload.DeletedPatientIds);
            Assert.Equal("patient-2", Assert.Single(samples.CrossPatient.Postload.UpdatedResources).SubjectPatientId);
            Assert.Equal(2, removed);
            Assert.Equal(new[] { "patient-0", "patient-2", "patient-4" }, samples.Patients.Select(p => p.Id));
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
            Assert.Equal(410, corpus.Single(q => q.Name == "DeletedRead").ExpectStatus);
            var moved = corpus.Single(q => q.Name == "UpdatedBySubject");
            Assert.Equal(("Observation?subject=Patient/s1&_id=o7", "Observation/o7"), (moved.Query, moved.ExpectMatch));
        }

        [Fact]
        public void GivenPatientLinks_WhenTheCorpusIsBuilt_ThenOnlyCrossShardTargetsAreQueriedForLocalAndForeignLinks()
        {
            const int shards = 10;
            var ids = Enumerable.Range(0, 200).Select(i => "p" + i).ToList();
            var source = ids[0];
            var cross = ids.Where(id => ShardPlacement.GetShard(id, shards) != ShardPlacement.GetShard(source, shards)).Take(2).ToList();
            var same = ids.Skip(1).First(id => ShardPlacement.GetShard(id, shards) == ShardPlacement.GetShard(source, shards));
            var samples = TestSamples.Create(5);
            samples.CrossPatient = new CrossPatientSamples
            {
                Links =
                {
                    new SamplePatientLink { PatientId = source, OtherId = cross[0] },
                    new SamplePatientLink { PatientId = source, OtherId = same },
                    new SamplePatientLink { PatientId = source, OtherId = cross[1], External = true, Reference = $"https://other.example/fhir/Patient/{cross[1]}" },
                },
            };

            var links = new DiffCorpusBuilder(samples, 3, 7, shards).Build().Where(q => q.Query.Contains("link", StringComparison.Ordinal) || q.Query.EndsWith("/Patient", StringComparison.Ordinal)).ToList();

            Assert.Equal(
                new[]
                {
                    (DiffCorpusBuilder.SecondaryCompartment, $"Patient?link=Patient/{cross[0]}"),
                    (DiffCorpusBuilder.SecondaryCompartment, $"Patient/{cross[0]}/Patient"),
                    (DiffCorpusBuilder.ExternalReference, $"Patient?link=Patient/{cross[1]}"),
                    (DiffCorpusBuilder.ExternalReference, $"Patient/{cross[1]}/Patient"),
                    (DiffCorpusBuilder.ExternalReference, $"Patient?link={Uri.EscapeDataString($"https://other.example/fhir/Patient/{cross[1]}")}"),
                },
                links.Select(q => (q.Category, q.Query)));
            Assert.All(links, q => Assert.EndsWith(".CrossShard", q.Name, StringComparison.Ordinal));
        }

        [Fact]
        public void GivenRulePlacedEntries_WhenDeserializedMergedAndBuilt_ThenEachPatientIsSearchedByEveryParamInBothFormsAndOnlyDevicesGetACompartmentCheck()
        {
            const string json = """
                {"rulePlaced":[
                  {"type":"Linkage","id":"lk1","case":"foreignPlusLocal","ruleParam":"source","searchParams":["source","item"],"homeBucket":6897,"homeShard":0,"primaryPatientId":"p1","locator":true,"compartmentMember":false,
                   "patients":[{"patientId":"x1","reference":"https://other.example.org/fhir/Patient/x1","external":true,"collidingWithLocalPatient":true,"primary":false,"pointer":true},
                               {"patientId":"p1","reference":"Patient/p1","external":false,"collidingWithLocalPatient":false,"primary":true,"pointer":false}]},
                  {"type":"Device","id":"dv1","case":"localPatient","ruleParam":"patient","searchParams":["patient"],"homeBucket":1,"homeShard":0,"primaryPatientId":"p2","locator":true,"compartmentMember":false,
                   "patients":[{"patientId":"p2","reference":"Patient/p2","external":false,"collidingWithLocalPatient":false,"primary":true,"pointer":false}]}]}
                """;
            var report = System.Text.Json.JsonSerializer.Deserialize<CrossPatientSamples>(json, SampleStore.JsonOptions);
            var samples = TestSamples.Create(5);
            samples.CrossPatient = new CrossPatientSamples();
            samples.CrossPatient.Merge(report);
            samples.CrossPatient.Merge(report);

            var queries = new DiffCorpusBuilder(samples, 3, 7, 2).Build().Where(q => q.Category == DiffCorpusBuilder.RulePlaced).ToList();

            var linkage = Assert.Single(samples.CrossPatient.RulePlaced, r => r.Type == "Linkage");
            Assert.Equal((6897, true, true), (linkage.HomeBucket, linkage.Locator, linkage.Patients[0].CollidingWithLocalPatient));
            const string foreignX1 = "https%3A%2F%2Fother.example.org%2Ffhir%2FPatient%2Fx1";
            const string foreignP1 = "https%3A%2F%2Fother.example.org%2Ffhir%2FPatient%2Fp1";
            const string foreignP2 = "https%3A%2F%2Fother.example.org%2Ffhir%2FPatient%2Fp2";
            Assert.Equal(
                new (string Query, string ExpectMatch)[]
                {
                    ("Device/dv1", null),
                    ("Device?_id=dv1", "Device/dv1"),
                    ("Device?patient=Patient/p2&_id=dv1", "Device/dv1"),
                    ($"Device?patient={foreignP2}&_id=dv1", null),
                    ("Patient/p2/Device?_count=100", null),
                    ("Linkage/lk1", null),
                    ("Linkage?_id=lk1", "Linkage/lk1"),
                    ("Linkage?source=Patient/x1&_id=lk1", "Linkage/lk1"),
                    ($"Linkage?source={foreignX1}&_id=lk1", "Linkage/lk1"),
                    ("Linkage?item=Patient/x1&_id=lk1", "Linkage/lk1"),
                    ($"Linkage?item={foreignX1}&_id=lk1", "Linkage/lk1"),
                    ("Linkage?source=Patient/p1&_id=lk1", "Linkage/lk1"),
                    ($"Linkage?source={foreignP1}&_id=lk1", null),
                    ("Linkage?item=Patient/p1&_id=lk1", "Linkage/lk1"),
                    ($"Linkage?item={foreignP1}&_id=lk1", null),
                },
                queries.Select(q => (q.Query, q.ExpectMatch)));
            Assert.Equal(DiffKind.Read, queries[0].Kind);
            Assert.Equal("Linkage.foreignPlusLocal.source.Foreign", queries[8].Name);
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

        private static DiffReconciler.ResourceReader Reader(Dictionary<string, string> server)
        {
            return (key, _) => Task.FromResult(server.TryGetValue(key, out var json)
                ? (200, (JsonElement?)JsonDocument.Parse(json).RootElement.Clone())
                : (404, (JsonElement?)null));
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
                RulePlaced = { new SampleRulePlaced { Type = "Device", Id = "dv1", Case = "noPatient", SearchParams = { "patient" } } },
                Postload = new SamplePostload
                {
                    DeletedPatientIds = { "d1" },
                    UpdatedResources = { new SampleUpdatedResource { Type = "Observation", Id = "o7", Subject = "Patient/s1" } },
                },
            };
            return samples;
        }
    }
}
