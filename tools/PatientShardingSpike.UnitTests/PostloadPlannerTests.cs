// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Enrichment;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Reporting;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.UnitTests
{
    public sealed class PostloadPlannerTests : IDisposable
    {
        private const int Shards = 2;
        private const int Patients = 1000;
        private readonly string _root = Path.Combine(Path.GetTempPath(), "pss-plan-" + Guid.NewGuid().ToString("N"));
        private readonly string _seed;

        public PostloadPlannerTests()
        {
            _seed = Path.Combine(_root, "seed");
            string postload = Path.Combine(_seed, CrossPatientEnricher.PostloadFolder);
            Directory.CreateDirectory(Path.Combine(postload, "transactions"));
            IEnumerable<int> patients = Enumerable.Range(0, Patients);
            File.WriteAllLines(Path.Combine(_seed, "Patient.ndjson"), patients.Select(i => $$$"""{"resourceType":"Patient","id":"pt-{{{i}}}","identifier":[{"system":"urn:test","value":"{{{i}}}"}]}"""));
            File.WriteAllLines(Path.Combine(_seed, "Observation.ndjson"), patients.SelectMany(i => Enumerable.Range(0, 3).Select(k => $$$"""{"resourceType":"Observation","id":"obs-{{{i}}}-{{{k}}}","status":"final","subject":{"reference":"Patient/pt-{{{i}}}"}}""")));

            // An earlier batch: updated obs-1-0, deleted pt-5, and a transaction referencing pt-6 literally and pt-7 conditionally.
            File.WriteAllLines(Path.Combine(postload, "updates.ndjson"), ["""{"resourceType":"Observation","id":"obs-1-0","status":"final","subject":{"reference":"Patient/pt-2"}}"""]);
            File.WriteAllLines(Path.Combine(postload, "deletes.ndjson"), ["""{"resourceType":"Patient","id":"pt-5"}"""]);
            File.WriteAllText(Path.Combine(postload, "transactions", "txn-0000.json"), Bundle("p1-0000-0", "Patient/pt-6", "Patient?identifier=urn:test|7"));
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
        }

        [Fact]
        public async Task GivenEnrichedData_WhenPlanned_ThenTheBatchHasTheRequestedMixAndEveryUpdateMovesToTheOtherShard()
        {
            (JsonObject plan, string output) = await PlanAsync("out");

            JsonObject transactions = plan["transactions"]!.AsObject();
            Assert.Equal(50, transactions.Count);
            Assert.Equal(50, Directory.GetFiles(Path.Combine(output, CrossPatientEnricher.PostloadFolder, "transactions")).Length);
            Dictionary<string, int> kinds = transactions.GroupBy(t => (string)t.Value!["kind"]!).ToDictionary(g => g.Key, g => g.Count());
            Assert.Equal(new Dictionary<string, int> { ["fail-412"] = 3, ["fail-404"] = 2, ["subject-change"] = 5, ["cross-shard-existing"] = 10, ["standard"] = 30 }, kinds);

            List<JsonElement> updates = ReadNdjson(output, "updates.ndjson");
            Assert.Equal(200, updates.Count);
            Assert.Equal(200, updates.Select(Key).Distinct().Count());
            Assert.DoesNotContain("Observation/obs-1-0", updates.Select(Key));
            foreach (JsonNode update in plan["updates"]!.AsArray())
            {
                Assert.NotEqual((int)update!["homeShard"]!, ShardOf((string)update["newSubject"]!));
                Assert.Equal((int)update["homeShard"]!, ShardOf((string)update["oldSubject"]!));
            }

            foreach (JsonObject expected in transactions.Select(t => t.Value!.AsObject()).Where(t => (string)t["kind"]! != "standard"))
            {
                Assert.Equal(Shards, expected["shards"]!.AsArray().Count);
            }

            List<string> markers = transactions.SelectMany(t => t.Value!["entries"]!.AsArray()).Select(e => (string)e!["marker"]!["value"]!).ToList();
            Assert.Equal(markers.Count, markers.Distinct().Count());
            Assert.All(markers, m => Assert.StartsWith("p2-", m, StringComparison.Ordinal));
        }

        [Fact]
        public async Task GivenFailingBundles_WhenPlanned_ThenTheLastEntryFailsOnOneShardAfterWritesOnTheOther()
        {
            (JsonObject plan, string output) = await PlanAsync("out");
            HashSet<string> seedObservations = Enumerable.Range(0, Patients).SelectMany(i => Enumerable.Range(0, 3).Select(k => $"obs-{i}-{k}")).ToHashSet();

            foreach ((string file, JsonNode node) in plan["transactions"]!.AsObject().Where(t => ((string)t.Value!["kind"]!).StartsWith("fail-", StringComparison.Ordinal)))
            {
                JsonObject expected = node!.AsObject();
                JsonObject failing = expected["failingEntry"]!.AsObject();
                JsonElement last = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, CrossPatientEnricher.PostloadFolder, "transactions", file))).RootElement.GetProperty("entry").EnumerateArray().Last();
                bool exists = (bool)failing["targetExists"]!;
                int failShard = (int)failing["homeShard"]!;

                Assert.Equal(exists ? 412 : 404, (int)expected["expectedStatus"]!);
                Assert.Equal("PUT", last.GetProperty("request").GetProperty("method").GetString());
                Assert.Equal("Observation/" + (string)failing["targetId"]!, last.GetProperty("request").GetProperty("url").GetString());
                Assert.Equal(exists ? "W/\"999\"" : "W/\"1\"", last.GetProperty("request").GetProperty("ifMatch").GetString());
                Assert.Equal(exists, seedObservations.Contains((string)failing["targetId"]!));
                Assert.Contains(expected["entries"]!.AsArray(), e => e!["homeShard"] is JsonNode s && (int)s != failShard && (string)e["method"]! == "POST");
                foreach (JsonNode change in expected["subjectChanges"]?.AsArray() ?? [])
                {
                    Assert.True((bool)change!["mustNotPersist"]!);
                    Assert.NotEqual(failShard, (int)change["homeShard"]!);
                }
            }
        }

        [Fact]
        public async Task GivenEarlierBatches_WhenPlanned_ThenDeletesAvoidEveryPatientTheBatchesTouch()
        {
            (JsonObject plan, string output) = await PlanAsync("out");
            var touched = new HashSet<string>(StringComparer.Ordinal) { "pt-2", "pt-5", "pt-6", "pt-7" };
            foreach (JsonElement update in ReadNdjson(output, "updates.ndjson"))
            {
                touched.Add(update.GetProperty("subject").GetProperty("reference").GetString()["Patient/".Length..]);
            }

            touched.UnionWith(plan["updates"]!.AsArray().Select(u => (string)u!["oldSubject"]!));
            foreach (string file in Directory.GetFiles(Path.Combine(output, CrossPatientEnricher.PostloadFolder, "transactions")))
            {
                touched.UnionWith(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file), "Patient/(pt-\\d+)").Select(m => m.Groups[1].Value));
            }

            touched.UnionWith(plan["transactions"]!.AsObject().SelectMany(t => t.Value!["conditionalTargets"]!.AsObject()).Select(c => (string)c.Value!));
            touched.UnionWith(plan["transactions"]!.AsObject().SelectMany(t => t.Value!["subjectChanges"]?.AsArray() ?? []).Select(c => (string)c!["oldSubject"]!));

            List<string> deletes = ReadNdjson(output, "deletes.ndjson").Select(d => d.GetProperty("id").GetString()).ToList();
            Assert.Equal(20, deletes.Count);
            Assert.Empty(deletes.Intersect(touched));
        }

        [Fact]
        public async Task GivenTheSameSeed_WhenPlannedTwice_ThenTheOutputIsIdentical()
        {
            (JsonObject _, string first) = await PlanAsync("a");
            (JsonObject _, string second) = await PlanAsync("b");

            string[] files = Directory.GetFiles(first, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(first, f)).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(files, Directory.GetFiles(second, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(second, f)).Order(StringComparer.Ordinal));
            Assert.All(files, f => Assert.Equal(File.ReadAllText(Path.Combine(first, f)), File.ReadAllText(Path.Combine(second, f))));
        }

        [Fact]
        public async Task GivenAnEarlierBatchUsedTheSameMarkers_WhenPlanned_ThenPlanningFails()
        {
            File.WriteAllText(Path.Combine(_seed, CrossPatientEnricher.PostloadFolder, "transactions", "txn-0001.json"), Bundle("p2-0000-0", "Patient/pt-8", "Patient/pt-9"));

            await Assert.ThrowsAsync<InvalidOperationException>(() => PlanAsync("out"));
        }

        private static string Bundle(string marker, string subject, string performer) =>
            $$$"""{"resourceType":"Bundle","type":"transaction","entry":[{"fullUrl":"urn:uuid:1","resource":{"resourceType":"Observation","identifier":[{"system":"{{{CrossPatientEnricher.TransactionIdentifierSystem}}}","value":"{{{marker}}}"}],"status":"final","subject":{"reference":"{{{subject}}}"},"performer":[{"reference":"{{{performer}}}"}]},"request":{"method":"POST","url":"Observation"}}]}""";

        private static int ShardOf(string patientId) => PlacementHash.ShardForBucket(PlacementHash.BucketForPatient(patientId), Shards);

        private static string Key(JsonElement resource) => resource.GetProperty("resourceType").GetString() + "/" + resource.GetProperty("id").GetString();

        [Fact]
        public async Task GivenTwoBatches_WhenReportedAfterPostload_ThenBothApplyInOrderAndOnlySuccessfulSubjectChangesCount()
        {
            (JsonObject plan, string output) = await PlanAsync("out");
            Dictionary<string, string> updates = ReadNdjson(output, "updates.ndjson").ToDictionary(u => u.GetProperty("id").GetString()!, u => u.GetProperty("subject").GetProperty("reference").GetString()!);
            List<JsonNode> changes = plan["transactions"]!.AsObject().SelectMany(t => t.Value!["subjectChanges"]?.AsArray() ?? []).Select(c => c!).ToList();
            Dictionary<string, JsonNode> committed = plan["transactions"]!.AsObject().Where(t => (int)t.Value!["expectedStatus"]! == 200)
                .SelectMany(t => t.Value!["subjectChanges"]?.AsArray() ?? []).ToDictionary(c => ((string)c!["key"]!)["Observation/".Length..], c => c!);
            Assert.NotEmpty(committed);
            Assert.Contains(changes, c => !committed.ContainsKey(((string)c["key"]!)["Observation/".Length..]));

            var options = new PlacementReportOptions
            {
                ShardCount = Shards,
                AfterPostload = true,
                OutputFolder = PlacementReport.PostloadOutputFolder,
                PostloadInputs = [FileStore.Open(_seed), FileStore.Open(output)],
            };
            await new PlacementReport(FileStore.Open(_seed), FileStore.Open(output), options, TextWriter.Null).RunAsync(CancellationToken.None);

            JsonNode section = JsonNode.Parse(File.ReadAllText(Path.Combine(output, PlacementReport.PostloadOutputFolder, PlacementReport.SamplesFile)))!["postload"]!;
            List<string> deleted = section["deletedPatientIds"]!.AsArray().Select(p => (string)p!).ToList();
            Assert.Contains("pt-5", deleted);
            Assert.Equal(21, deleted.Count);
            Dictionary<string, string> subjects = section["updatedResources"]!.AsArray().ToDictionary(u => (string)u!["id"]!, u => (string)u!["subject"]!);
            Assert.Equal("Patient/pt-2", subjects["obs-1-0"]);
            Assert.All(updates, u => Assert.Equal(u.Value, subjects[u.Key]));
            Assert.All(committed, c => Assert.Equal("Patient/" + (string)c.Value["newSubject"]!, subjects[c.Key]));
            Assert.All(changes.Where(c => !committed.ContainsKey(((string)c["key"]!)["Observation/".Length..])), c => Assert.False(subjects.ContainsKey(((string)c["key"]!)["Observation/".Length..])));
        }

        private static List<JsonElement> ReadNdjson(string output, string name) =>
            File.ReadAllLines(Path.Combine(output, CrossPatientEnricher.PostloadFolder, name)).Where(l => l.Length > 0).Select(l => JsonDocument.Parse(l).RootElement).ToList();

        private async Task<(JsonObject Plan, string Output)> PlanAsync(string folder)
        {
            string output = Path.Combine(_root, folder);
            var planner = new PostloadPlanner(FileStore.Open(_seed), [FileStore.Open(_seed)], FileStore.Open(output), new PostloadPlanOptions { ShardCount = Shards }, TextWriter.Null);
            await planner.RunAsync(CancellationToken.None);
            return (JsonNode.Parse(File.ReadAllText(Path.Combine(output, CrossPatientEnricher.PostloadFolder, PostloadPlanner.ExpectedFileName)))!.AsObject(), output);
        }
    }
}
