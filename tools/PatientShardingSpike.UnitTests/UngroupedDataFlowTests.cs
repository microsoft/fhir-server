// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Enrichment;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Json;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Partitioning;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Reporting;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Scaling;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.UnitTests
{
    public sealed class UngroupedDataFlowTests : IDisposable
    {
        private const int Shards = 2;
        private const string ServerBaseUrl = "http://localhost/fhir/";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "pss-" + Guid.NewGuid().ToString("N"));

        public UngroupedDataFlowTests()
        {
            string seed = Path.Combine(_root, "seed");
            Directory.CreateDirectory(seed);
            IEnumerable<int> patients = Enumerable.Range(0, 60);
            File.WriteAllLines(Path.Combine(seed, "Patient.ndjson"), patients.Select(i => $$$"""{"resourceType":"Patient","id":"pt-{{{i}}}","identifier":[{"system":"urn:test","value":"{{{i}}}"}]}"""));
            File.WriteAllLines(Path.Combine(seed, "Organization.ndjson"), ["""{"resourceType":"Organization","id":"org-1","name":"Payer"}"""]);
            File.WriteAllLines(Path.Combine(seed, "Practitioner.ndjson"), ["""{"resourceType":"Practitioner","id":"dr-1","name":[{"family":"Doe"}]}"""]);
            File.WriteAllLines(Path.Combine(seed, "Encounter.ndjson"), patients.Select(i => $$$"""{"resourceType":"Encounter","id":"enc-{{{i}}}","status":"finished","subject":{"reference":"Patient/pt-{{{i}}}"}}"""));
            File.WriteAllLines(Path.Combine(seed, "Observation.ndjson"), patients.SelectMany(i => Enumerable.Range(0, 5).Select(k => $$$"""{"resourceType":"Observation","id":"obs-{{{i}}}-{{{k}}}","status":"final","subject":{"reference":"Patient/pt-{{{i}}}"},"encounter":{"reference":"Encounter/enc-{{{i}}}"}}""")));
            File.WriteAllLines(Path.Combine(seed, "Claim.ndjson"), patients.Select(i => $$$"""{"resourceType":"Claim","id":"claim-{{{i}}}","patient":{"reference":"Patient/pt-{{{i}}}"},"item":[{"sequence":1,"encounter":[{"reference":"Encounter/enc-{{{i}}}"}]}]}"""));
            File.WriteAllLines(Path.Combine(seed, "ExplanationOfBenefit.ndjson"), patients.Select(i => $$$"""{"resourceType":"ExplanationOfBenefit","id":"eob-{{{i}}}","patient":{"reference":"Patient/pt-{{{i}}}"},"claim":{"reference":"Claim/claim-{{{i}}}"}}"""));
            File.WriteAllLines(Path.Combine(seed, "DocumentReference.ndjson"), patients.Select(i => $$$"""{"resourceType":"DocumentReference","id":"doc-{{{i}}}","status":"current","subject":{"reference":"Patient/pt-{{{i}}}"},"context":{"encounter":[{"reference":"Encounter/enc-{{{i}}}"}]}}"""));
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
        }

        [Fact]
        public async Task GivenTheSameSeedAndProfile_WhenEnrichedTwice_ThenTheOutputIsIdentical()
        {
            await EnrichAsync("messy", "a");
            await EnrichAsync("messy", "b");

            string[] first = Files("a");
            Assert.Equal(first, Files("b"));
            Assert.Contains("Coverage-xpat.ndjson", first);
            Assert.Contains("Specimen-messy.ndjson", first);
            foreach (string file in first)
            {
                Assert.Equal(File.ReadAllBytes(Path.Combine(_root, "a", file)), File.ReadAllBytes(Path.Combine(_root, "b", file)));
            }
        }

        [Fact]
        public async Task GivenAStressProfile_WhenEnriched_ThenHouseholdsCrossShardsAndTheBeneficiaryIsPrimaryInEitherDocumentOrder()
        {
            CrossPatientEnricher enricher = await EnrichAsync("stress", "out");

            Assert.NotEmpty(enricher.Households);
            foreach (Household household in enricher.Households)
            {
                int subscriberShard = ShardOf(household.SubscriberId);
                IEnumerable<string> dependents = household.MemberIds.Where(m => m != household.SubscriberId);
                Assert.All(dependents, d => Assert.Equal(household.SameShard, ShardOf(d) == subscriberShard));
            }

            var placer = new ResourcePlacer();
            int subscriberFirst = 0;
            int beneficiaryFirst = 0;
            foreach (string line in File.ReadAllLines(Path.Combine(_root, "out", "Coverage-xpat.ndjson")))
            {
                JsonElement coverage = JsonDocument.Parse(line).RootElement;
                ResourcePlacement placement = placer.Place(coverage);
                string beneficiary = coverage.GetProperty("beneficiary").GetProperty("reference").GetString()!["Patient/".Length..];
                Assert.Equal(beneficiary, placement.PrimaryPatientId);

                List<string> order = coverage.EnumerateObject().Select(p => p.Name).ToList();
                if (order.IndexOf("subscriber") < order.IndexOf("beneficiary"))
                {
                    subscriberFirst++;
                }
                else
                {
                    beneficiaryFirst++;
                }
            }

            Assert.True(subscriberFirst > 0, "No coverage lists the subscriber before the beneficiary.");
            Assert.True(beneficiaryFirst > 0, "No coverage lists the beneficiary first.");
        }

        [Fact]
        public async Task GivenMessyEnrichedData_WhenReported_ThenEveryResourceIsClassifiedOnceAndPointersFollowTheBucketRule()
        {
            await EnrichAsync("messy", "out");
            long lines = Directory.GetFiles(Path.Combine(_root, "out"), "*.ndjson").Sum(f => File.ReadLines(f).LongCount());

            await new PlacementReport(Store("out"), Store("out"), new PlacementReportOptions { ShardCount = Shards, ServerBaseUrl = ServerBaseUrl }, TextWriter.Null).RunAsync(default);

            JsonNode report = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "out", "_report", PlacementReport.ReportFile)))!;
            JsonNode summary = report["summary"]!;
            Assert.Equal(lines, (long)summary["resources"]!);
            Assert.Equal(
                (long)summary["resources"]!,
                (long)summary["patientPlaced"]! + (long)summary["hashedNoClearPatient"]! + (long)summary["hashedNonCompartmentType"]! + (long)summary["replicated"]!);
            Assert.True((long)summary["hashedNoClearPatient"]! > 0);
            Assert.NotEmpty(report["unanchored"]!.AsArray());
            Assert.NotEmpty(report["indirect"]!.AsArray());
            Assert.Contains(report["referenceTypes"]!.AsArray(), r => (string)r!["type"]! == "Organization");

            JsonNode samples = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "out", "_report", PlacementReport.SamplesFile)))!;
            Assert.Equal(Shards, (int)samples["shardCount"]!);
            int pointers = 0;
            foreach (JsonNode patient in samples["secondaryPatients"]!.AsArray())
            {
                string id = (string)patient!["id"]!;
                foreach (JsonNode inbound in patient["inbound"]!.AsArray())
                {
                    string home = (string)inbound!["homePatientId"];
                    if (home != null)
                    {
                        Assert.NotEqual(id, home);
                        Assert.NotEqual(PlacementHash.BucketForPatient(id), PlacementHash.BucketForPatient(home));
                        Assert.True((bool)inbound["pointer"]!);
                        pointers++;
                    }
                }
            }

            Assert.True(pointers > 0);
            Assert.NotEmpty(samples["households"]!.AsArray());
            Assert.NotEmpty(samples["groups"]!.AsArray());
        }

        [Fact]
        public async Task GivenMessyPatientLinksToForeignUrls_WhenReported_ThenLinkSamplesMarkExternalReferencesAndLinksCreatePointers()
        {
            const string foreignBase = "https://other.example.org/fhir/";
            await EnrichAsync("messy", "out", p =>
            {
                p.PatientLinkRate = 1.0;
                p.Messy.ForeignBaseUrl = foreignBase;
                p.Messy.ForeignLinkCollidingRate = 0.3;
                p.Messy.ForeignLinkNewIdRate = 0.3;
            });

            await new PlacementReport(Store("out"), Store("out"), new PlacementReportOptions { ShardCount = Shards, ServerBaseUrl = ServerBaseUrl }, TextWriter.Null).RunAsync(default);

            JsonNode samples = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "out", "_report", PlacementReport.SamplesFile)))!;
            List<JsonNode> links = samples["links"]!.AsArray().Select(l => l!).ToList();
            Assert.All(links, l => Assert.Equal((bool)l["external"]!, ((string)l["reference"]!).StartsWith(foreignBase, StringComparison.Ordinal)));
            Assert.All(links.Where(l => !(bool)l["external"]!), l => Assert.Equal("Patient/" + (string)l["otherId"]!, (string)l["reference"]!));
            List<JsonNode> external = links.Where(l => (bool)l["external"]!).ToList();
            Assert.Contains(external, l => ((string)l["otherId"]!).StartsWith("pt-", StringComparison.Ordinal));
            Assert.Contains(external, l => !((string)l["otherId"]!).StartsWith("pt-", StringComparison.Ordinal));

            JsonNode inboundFromPatient = samples["secondaryPatients"]!.AsArray()
                .SelectMany(p => p!["inbound"]!.AsArray())
                .FirstOrDefault(i => (string)i!["type"]! == "Patient");
            Assert.NotNull(inboundFromPatient);
            Assert.Equal("link", (string)inboundFromPatient["param"]);
        }

        [Fact]
        public async Task GivenMessyEnrichedData_WhenReportedAfterPostload_ThenDeletedPatientsAreNotSampledAndUpdatesAreApplied()
        {
            await EnrichAsync("messy", "out");
            string postload = Path.Combine(_root, "out", CrossPatientEnricher.PostloadFolder);
            HashSet<string> deleted = File.ReadLines(Path.Combine(postload, "deletes.ndjson"))
                .Select(l => JsonNode.Parse(l)!).Where(n => (string)n["resourceType"]! == "Patient").Select(n => (string)n["id"]!).ToHashSet(StringComparer.Ordinal);
            Dictionary<string, string> updatedSubjects = File.ReadLines(Path.Combine(postload, "updates.ndjson"))
                .Select(l => JsonNode.Parse(l)!).ToDictionary(n => (string)n["id"]!, n => (string)n["subject"]!["reference"]!, StringComparer.Ordinal);
            long lines = Directory.GetFiles(Path.Combine(_root, "out"), "*.ndjson").Sum(f => File.ReadLines(f).LongCount());
            Assert.NotEmpty(deleted);
            Assert.NotEmpty(updatedSubjects);

            var options = new PlacementReportOptions { ShardCount = Shards, ServerBaseUrl = ServerBaseUrl, AfterPostload = true, OutputFolder = PlacementReport.PostloadOutputFolder };
            await new PlacementReport(Store("out"), Store("out"), options, TextWriter.Null).RunAsync(default);

            string folder = Path.Combine(_root, "out", PlacementReport.PostloadOutputFolder);
            JsonNode report = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, PlacementReport.ReportFile)))!;
            Assert.Equal(lines - deleted.Count, (long)report["summary"]!["resources"]!);
            JsonNode samples = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, PlacementReport.SamplesFile)))!;
            var sampled = new List<string>();
            foreach (JsonNode patient in samples["secondaryPatients"]!.AsArray())
            {
                sampled.Add((string)patient!["id"]!);
                sampled.AddRange(patient["inbound"]!.AsArray().Select(i => (string)i!["homePatientId"]).Where(h => h != null));
            }

            sampled.AddRange(samples["households"]!.AsArray().SelectMany(h => h!["memberIds"]!.AsArray().Select(m => (string)m!).Append((string)h["subscriberId"]!)));
            sampled.AddRange(samples["groups"]!.AsArray().SelectMany(g => g!["memberIds"]!.AsArray().Select(m => (string)m!)));
            sampled.AddRange(samples["appointments"]!.AsArray().SelectMany(a => a!["participantIds"]!.AsArray().Select(m => (string)m!)));
            sampled.AddRange(samples["links"]!.AsArray().SelectMany(l => new[] { (string)l!["patientId"]!, (string)l["otherId"]! }));
            sampled.AddRange(report["indirect"]!.AsArray().Select(i => (string)i!["patientId"]!));
            Assert.NotEmpty(sampled);
            Assert.DoesNotContain(sampled, deleted.Contains);

            JsonNode section = samples["postload"]!;
            Assert.Equal(deleted.Order(StringComparer.Ordinal), section["deletedPatientIds"]!.AsArray().Select(p => (string)p!));
            Assert.All(section["updatedResources"]!.AsArray(), u => Assert.Equal(updatedSubjects[(string)u!["id"]!], (string)u["subject"]));
        }

        [Fact]
        public async Task GivenAModerateProfile_WhenEnriched_ThenSecondaryPatientsComeOnlyFromThePoolOrHouseholds()
        {
            CrossPatientEnricher enricher = await EnrichAsync("moderate", "out");
            await new PlacementReport(Store("out"), Store("out"), new PlacementReportOptions { ShardCount = Shards }, TextWriter.Null).RunAsync(default);

            var eligible = new HashSet<string>(enricher.SecondaryPool, StringComparer.Ordinal);
            eligible.UnionWith(enricher.Households.SelectMany(h => h.MemberIds));
            JsonNode samples = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "out", "_report", PlacementReport.SamplesFile)))!;
            List<string> secondary = samples["secondaryPatients"]!.AsArray().Select(p => (string)p!["id"]!).ToList();

            Assert.Equal(15, enricher.SecondaryPool.Count);
            Assert.NotEmpty(secondary);
            Assert.All(secondary, id => Assert.Contains(id, eligible));
        }

        [Fact]
        public async Task GivenRulePlacedCases_WhenEnriched_ThenOnlyLinkageAndDeviceFilesAreAddedAndTheRestIsUnchanged()
        {
            await EnrichAsync("messy", "without", p => p.Messy.RulePlaced = null);
            await EnrichAsync("messy", "with");

            string[] without = Files("without");
            string[] with = Files("with");
            Assert.Equal(["Device-messy.ndjson", "Linkage-messy.ndjson"], with.Except(without).Order(StringComparer.Ordinal));
            Assert.Empty(without.Except(with));
            foreach (string file in without.Where(f => f != CrossPatientEnricher.SummaryFile))
            {
                Assert.Equal(File.ReadAllBytes(Path.Combine(_root, "without", file)), File.ReadAllBytes(Path.Combine(_root, "with", file)));
            }
        }

        [Fact]
        public async Task GivenRulePlacedCases_WhenReportedAndPartitioned_ThenSamplesCoverEveryCaseAndMarkExactlyThePartitionersPointers()
        {
            await EnrichAsync("messy", "out");
            await new PlacementReport(Store("out"), Store("out"), new PlacementReportOptions { ShardCount = Shards, ServerBaseUrl = ServerBaseUrl }, TextWriter.Null).RunAsync(default);
            var partitionOptions = new PartitionOptions { ShardCount = Shards, FirstCopy = 0, LastCopy = 0, ReplicateReferenceTypes = true, Parallelism = 2 };
            await new Partitioner(Store("out"), Store("partitioned"), partitionOptions, TextWriter.Null).RunAsync(default);

            JsonNode samples = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "out", "_report", PlacementReport.SamplesFile)))!;
            List<JsonNode> rulePlaced = samples["rulePlaced"]!.AsArray().Select(r => r!).ToList();
            Assert.Equal(
                ["Device/foreignPatientCollidingId", "Device/foreignPatientNewId", "Device/noPatient", "Linkage/foreignOnly", "Linkage/foreignPlusLocal", "Linkage/multiLocal", "Linkage/singleLocal"],
                rulePlaced.Select(r => $"{(string)r["type"]}/{(string)r["case"]}").Distinct().Order(StringComparer.Ordinal));

            HashSet<string> pointerRows = Directory.GetFiles(Path.Combine(_root, "partitioned"), Partitioner.PointerTable + "-*.tsv", SearchOption.AllDirectories)
                .SelectMany(File.ReadAllLines)
                .Select(l => l.Split('\t'))
                .Where(r => r[1] is "Linkage" or "Device")
                .Select(r => $"{r[0]}/{r[1]}/{r[2]}/{r[3]}")
                .ToHashSet(StringComparer.Ordinal);
            var sampledPointers = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonNode sample in rulePlaced)
            {
                string type = (string)sample["type"]!;
                string id = (string)sample["id"]!;
                string primary = (string)sample["primaryPatientId"];
                List<JsonNode> patients = sample["patients"]!.AsArray().Select(p => p!).ToList();
                Assert.True((bool)sample["locator"]!);
                Assert.Equal(primary, (string)patients.FirstOrDefault(p => !(bool)p["external"]!)?["patientId"]);
                short home = primary == null ? PlacementHash.BucketForResource(type, id) : PlacementHash.BucketForPatient(primary);
                Assert.Equal(home, (short)sample["homeBucket"]!);
                foreach (JsonNode patient in patients.Where(p => (bool)p["pointer"]!))
                {
                    sampledPointers.Add($"{(string)patient["patientId"]}/{type}/{id}/{home}");
                }

                if ((string)sample["case"]! == "multiLocal")
                {
                    Assert.NotEqual(ShardOf((string)patients[0]["patientId"]!), ShardOf((string)patients[1]["patientId"]!));
                }
            }

            Assert.NotEmpty(sampledPointers);
            Assert.Equal(pointerRows.Order(StringComparer.Ordinal), sampledPointers.Order(StringComparer.Ordinal));

            JsonNode alternateFirst = File.ReadLines(Path.Combine(_root, "out", "Linkage-messy.ndjson"))
                .Select(l => JsonNode.Parse(l)!)
                .First(l => (string)l["item"]![0]!["type"] == "alternate");
            JsonNode alternateFirstSample = rulePlaced.Single(r => (string)r["id"] == (string)alternateFirst["id"]);
            Assert.Equal((string)alternateFirst["item"]![0]!["resource"]!["reference"], "Patient/" + (string)alternateFirstSample["primaryPatientId"]);
        }

        [Theory]
        [InlineData(50, 3)]
        [InlineData(99, 5)]
        [InlineData(100, 5)]
        [InlineData(0, 1)]
        public void GivenASortedList_WhenAPercentileIsComputed_ThenTheNearestRankIsReturned(double percentile, int expected)
        {
            Assert.Equal(expected, PlacementReport.Percentile([1, 2, 3, 4, 5], percentile));
        }

        [Fact]
        public async Task GivenPostloadFiles_WhenApplied_ThenUpdatesDeletesAndTransactionsAreSentInOrderAndFailuresCounted()
        {
            string postload = Path.Combine(_root, "enriched", CrossPatientEnricher.PostloadFolder);
            Directory.CreateDirectory(Path.Combine(postload, "transactions"));
            File.WriteAllLines(Path.Combine(postload, "updates.ndjson"), ["""{"resourceType":"Observation","id":"obs-1","status":"final","subject":{"reference":"Patient/pt-2"}}"""]);
            File.WriteAllLines(Path.Combine(postload, "deletes.ndjson"), ["""{"resourceType":"Patient","id":"pt-9"}"""]);
            File.WriteAllText(Path.Combine(postload, "transactions", "txn-0000.json"), """{"resourceType":"Bundle","type":"transaction","entry":[]}""");

            var listenerSocket = new TcpListener(IPAddress.Loopback, 0);
            listenerSocket.Start();
            int port = ((IPEndPoint)listenerSocket.LocalEndpoint).Port;
            listenerSocket.Stop();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/fhir/");
            listener.Start();
            var received = new List<string>();
            Task server = Task.Run(async () =>
            {
                for (int i = 0; i < 3; i++)
                {
                    HttpListenerContext context = await listener.GetContextAsync();
                    using var reader = new StreamReader(context.Request.InputStream);
                    string body = await reader.ReadToEndAsync();
                    received.Add($"{context.Request.HttpMethod} {context.Request.Url!.AbsolutePath} {body.Length > 0}");
                    context.Response.StatusCode = context.Request.HttpMethod == "DELETE" ? 404 : 200;
                    context.Response.Close();
                }
            });

            var runner = new PostloadRunner(FileStore.Open(Path.Combine(_root, "enriched")), new Uri($"http://localhost:{port}/fhir"), null, 1, TextWriter.Null);
            await runner.RunAsync(CancellationToken.None);
            await server.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(["PUT /fhir/Observation/obs-1 True", "DELETE /fhir/Patient/pt-9 False", "POST /fhir/ True"], received);
            Assert.Equal(1, runner.Failed);
            Assert.Equal(1, runner.Outcomes["delete 404"]);
        }

        [Fact]
        public async Task GivenPerTypeFiles_WhenShuffledWithCopiesAndPatientsLast_ThenEveryResourceIsWrittenOnceAndPatientsAreSeparated()
        {
            File.WriteAllLines(Path.Combine(_root, "seed", "Group-xpat-copy0.ndjson"), ["""{"resourceType":"Group","id":"g1","type":"person","actual":true}"""]);
            var expected = new List<string>();
            foreach (string file in Directory.GetFiles(Path.Combine(_root, "seed"), "*.ndjson"))
            {
                foreach (JsonElement resource in File.ReadAllLines(file).Select(l => JsonDocument.Parse(l).RootElement))
                {
                    string type = resource.GetProperty("resourceType").GetString()!;
                    string id = resource.GetProperty("id").GetString()!;
                    expected.Add(type + "/" + id);
                    if (!IdScaler.IsSharedType(type) && !IdScaler.IsCopyZeroOnlyFile(Path.GetFileName(file)))
                    {
                        expected.Add(type + "/" + IdScaler.ScaledId(1, id));
                    }
                }
            }

            var shuffler = new Shuffler(Store("seed"), Store("shuffled"), new ShuffleOptions { FirstCopy = 0, LastCopy = 1, Files = 3, PatientsLast = true }, TextWriter.Null);
            await shuffler.RunAsync(default);

            string[] files = Files("shuffled");
            Assert.Equal(6, files.Length);
            List<JsonElement> mixed = Read(files.Where(f => f.StartsWith(Shuffler.MixedPrefix, StringComparison.Ordinal)));
            List<JsonElement> late = Read(files.Where(f => f.StartsWith(Shuffler.LatePatientsPrefix, StringComparison.Ordinal)));
            Assert.All(late, r => Assert.Equal("Patient", r.GetProperty("resourceType").GetString()));
            Assert.DoesNotContain(mixed, r => r.GetProperty("resourceType").GetString() == "Patient");
            Assert.Equal(expected.Order(StringComparer.Ordinal), mixed.Concat(late).Select(Key).Order(StringComparer.Ordinal));
            Assert.Equal(expected.Count, shuffler.Resources);
            Assert.Equal(120, shuffler.LatePatients);

            // Not grouped by type: the first types seen in a mixed file are interleaved rather than one per file.
            Assert.True(mixed.Take(50).Select(r => r.GetProperty("resourceType").GetString()).Distinct().Count() > 2);
        }

        [Fact]
        public async Task GivenNonAsciiText_WhenShuffled_ThenEveryOutputByteIsAsciiAndTheJsonValuesAreUnchanged()
        {
            string seed = Path.Combine(_root, "unicode");
            Directory.CreateDirectory(seed);
            string[] names = ["Jim\u00e9nez", "Pe\u00f1a \U0001F600", "\u5c71\u7530", "plain"];
            File.WriteAllLines(
                Path.Combine(seed, "Patient.ndjson"),
                names.Select((n, i) => $$"""{"resourceType":"Patient","id":"u{{i}}","name":[{"family":"{{n}}"}]}"""),
                new UTF8Encoding(false));

            var shuffler = new Shuffler(Store("unicode"), Store("shuffled"), new ShuffleOptions { LastCopy = 1, Files = 1 }, TextWriter.Null);
            await shuffler.RunAsync(default);

            byte[] output = File.ReadAllBytes(Path.Combine(_root, "shuffled", Files("shuffled").Single()));
            Assert.All(output, b => Assert.True(b < 0x80));
            Assert.Equal(6, shuffler.Escaped);
            Dictionary<string, string> families = Read(Files("shuffled")).ToDictionary(Key, r => r.GetProperty("name")[0].GetProperty("family").GetString()!);
            for (int i = 0; i < names.Length; i++)
            {
                Assert.Equal(names[i], families[$"Patient/u{i}"]);
                Assert.Equal(names[i], families["Patient/" + IdScaler.ScaledId(1, $"u{i}")]);
            }

            byte[] latin1 = [.. "{\"a\":\"Jim"u8, 0xE9, .. "nez\"}"u8];
            Assert.Throws<InvalidDataException>(() => AsciiJsonEscaper.Escape(latin1, new ArrayBufferWriter<byte>()));
        }

        [Fact]
        public async Task GivenUngroupedFiles_WhenImportInputsAreListed_ThenRootFilesAreSelectedByPrefixAndMixedFilesHaveNoType()
        {
            await new Shuffler(Store("seed"), Store("shuffled"), new ShuffleOptions { LastCopy = 0, Files = 2, PatientsLast = true }, TextWriter.Null).RunAsync(default);
            File.Copy(Path.Combine(_root, "seed", "Encounter.ndjson"), Path.Combine(_root, "shuffled", "Encounter.ndjson"));
            Directory.CreateDirectory(Path.Combine(_root, "shuffled", "_report"));
            File.WriteAllText(Path.Combine(_root, "shuffled", "_report", "x.ndjson"), "{}");

            IReadOnlyList<ImportInput> all = await ImportRunner.ListInputsAsync(Store("shuffled"), ImportRunner.All, default);
            IReadOnlyList<ImportInput> late = await ImportRunner.ListInputsAsync(Store("shuffled"), Shuffler.LatePatientsPrefix, default);

            Assert.Equal(5, all.Count);
            Assert.Equal("Encounter", all[0].ResourceType);
            Assert.All(all.Skip(1), i => Assert.Null(i.ResourceType));
            Assert.Equal(2, late.Count);
            Assert.All(late, i => Assert.Contains(Shuffler.LatePatientsPrefix, i.Url.ToString(), StringComparison.Ordinal));

            JsonNode input = ImportRunner.BuildRequest(late.Take(1), "InitialLoad")["parameter"]!.AsArray().Single(p => (string)p!["name"]! == "input")!;
            Assert.Equal(["url"], input["part"]!.AsArray().Select(p => (string)p!["name"]!));
        }

        [Theory]
        [InlineData("all", true)]
        [InlineData("late-patients-", true)]
        [InlineData("mixed-", true)]
        [InlineData("shard-", false)]
        [InlineData("shard-00", false)]
        [InlineData("baseline", false)]
        public void GivenATarget_WhenCheckedForUngroupedInput_ThenOnlyAllAndFilePrefixesMatch(string target, bool expected)
        {
            Assert.Equal(expected, ImportRunner.IsUngroupedTarget(target));
        }

        [Theory]
        [InlineData("Observation.ndjson", "Observation")]
        [InlineData("Group-xpat-copy0.ndjson", "Group")]
        [InlineData("mixed-c0-3-0001.ndjson", null)]
        [InlineData("late-patients-c0-3-0001.ndjson", null)]
        public void GivenAnUngroupedFileName_WhenTheTypeIsRead_ThenMixedFilesHaveNone(string file, string expected)
        {
            Assert.Equal(expected, ImportRunner.TypeFromUngroupedName(file));
        }

        private static int ShardOf(string patientId) => PlacementHash.ShardForBucket(PlacementHash.BucketForPatient(patientId), Shards);

        private static string Key(JsonElement resource) => resource.GetProperty("resourceType").GetString() + "/" + resource.GetProperty("id").GetString();

        private IFileStore Store(string folder) => FileStore.Open(Path.Combine(_root, folder));

        private string[] Files(string folder) =>
            Directory.GetFiles(Path.Combine(_root, folder), "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(Path.Combine(_root, folder), f).Replace('\\', '/'))
                .Order(StringComparer.Ordinal)
                .ToArray();

        private List<JsonElement> Read(IEnumerable<string> files) =>
            files.SelectMany(f => File.ReadAllLines(Path.Combine(_root, "shuffled", f))).Select(l => JsonDocument.Parse(l).RootElement).ToList();

        private async Task<CrossPatientEnricher> EnrichAsync(string profile, string output, Action<EnrichmentProfile> configure = null)
        {
            EnrichmentProfile loaded = EnrichmentProfile.Load(profile);
            configure?.Invoke(loaded);
            var enricher = new CrossPatientEnricher(
                Store("seed"),
                Store(output),
                loaded,
                new EnrichmentOptions { ShardCount = Shards, ServerBaseUrl = ServerBaseUrl },
                TextWriter.Null);
            await enricher.RunAsync(default);
            return enricher;
        }
    }
}
