// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Partitioning;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Scaling;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.UnitTests
{
    public sealed class PartitionerTests : IDisposable
    {
        private const int Shards = 2;
        private readonly string _root = Path.Combine(Path.GetTempPath(), "pss-" + Guid.NewGuid().ToString("N"));
        private readonly string _p1;
        private readonly string _p2;

        public PartitionerTests()
        {
            // Two patients whose buckets map to different shards in every copy used by the tests.
            string[] candidates = Enumerable.Range(0, 1000).Select(i => "p" + i).ToArray();
            _p1 = candidates[0];
            _p2 = candidates.First(c => Enumerable.Range(0, 3).All(k => ShardOf(IdScaler.ScaledId(k, c)) != ShardOf(IdScaler.ScaledId(k, _p1))));

            Directory.CreateDirectory(Path.Combine(_root, "in"));
            File.WriteAllLines(Path.Combine(_root, "in", "Patient.ndjson"), [Patient(_p1), Patient(_p2)]);
            File.WriteAllLines(Path.Combine(_root, "in", "Practitioner.ndjson"), ["""{"resourceType":"Practitioner","id":"dr"}"""]);
            File.WriteAllLines(Path.Combine(_root, "in", "Observation.ndjson"), [
                $$"""{"resourceType":"Observation","id":"o1","subject":{"reference":"Patient/{{_p1}}"},"performer":[{"reference":"Patient/{{_p2}}"},{"reference":"Practitioner/dr"}]}""",
                """{"resourceType":"Observation","id":"orphan","subject":{"reference":"Group/g"}}""",
            ]);
            Directory.CreateDirectory(Path.Combine(_root, "in", "_skip"));
            File.WriteAllLines(Path.Combine(_root, "in", "_skip", "Patient.ndjson"), ["not json"]);
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
        }

        [Fact]
        public async Task GivenSeedData_WhenPartitionedWithCopies_ThenEveryResourceLandsOnceOnItsHomeShardAndSharedTypesOnce()
        {
            PartitionManifest manifest = await PartitionAsync(copies: (0, 2), replicate: true);

            Dictionary<string, List<JsonElement>> byFolder = ReadOutput();
            Assert.Single(byFolder["shared"]);
            Assert.Equal("dr", byFolder["shared"][0].GetProperty("id").GetString());
            Assert.Equal(2, manifest.SkippedSharedInCopies);

            var shardResources = byFolder.Where(f => f.Key.StartsWith("shard-", StringComparison.Ordinal)).SelectMany(f => f.Value.Select(r => (Folder: f.Key, Resource: r))).ToList();
            Assert.Equal(3 * 4, shardResources.Count);
            Assert.Equal(shardResources.Count, shardResources.Select(r => Key(r.Resource)).Distinct().Count());

            var placer = new ResourcePlacer();
            foreach ((string folder, JsonElement resource) in shardResources)
            {
                ResourcePlacement placement = placer.Place(resource);
                Assert.Equal(Partitioner.ShardFolder(ShardOf(placement.HomeBucket)), folder);
            }

            for (int k = 0; k < 3; k++)
            {
                string o1 = IdScaler.ScaledId(k, "o1");
                JsonElement observation = shardResources.Single(r => Key(r.Resource) == "Observation/" + o1).Resource;
                Assert.Equal("Patient/" + IdScaler.ScaledId(k, _p1), observation.GetProperty("subject").GetProperty("reference").GetString());
                Assert.Equal("Practitioner/dr", observation.GetProperty("performer")[1].GetProperty("reference").GetString());
            }
        }

        [Fact]
        public async Task GivenSeedData_WhenPartitioned_ThenLocatorAndPointerRowsAreOnTheirOwningShards()
        {
            await PartitionAsync(copies: (0, 0), replicate: true);

            List<string[]> locators = ReadRouting(Partitioner.LocatorTable);
            List<string[]> pointers = ReadRouting(Partitioner.PointerTable);

            Assert.Equal(2, locators.Count);
            foreach (string[] row in locators)
            {
                Assert.Equal(Partitioner.ShardFolder(ShardOf(PlacementHash.BucketForResource(row[1], row[2]))), row[0]);
            }

            string[] o1 = locators.Single(r => r[2] == "o1");
            Assert.Equal(PlacementHash.BucketForPatient(_p1).ToString(System.Globalization.CultureInfo.InvariantCulture), o1[3]);

            string[] pointer = Assert.Single(pointers);
            Assert.Equal([Partitioner.ShardFolder(ShardOf(PlacementHash.BucketForPatient(_p2))), _p2, "Observation", "o1"], pointer[..4]);
        }

        [Fact]
        public async Task GivenReplicationOff_WhenPartitioned_ThenReferenceTypesAreHashedToASingleShard()
        {
            await PartitionAsync(copies: (0, 0), replicate: false);

            Dictionary<string, List<JsonElement>> byFolder = ReadOutput();
            Assert.False(byFolder.ContainsKey("shared"));
            string home = Partitioner.ShardFolder(ShardOf(PlacementHash.BucketForResource("Practitioner", "dr")));
            Assert.Contains(byFolder[home], r => r.GetProperty("resourceType").GetString() == "Practitioner");
        }

        [Fact]
        public async Task GivenACompletedCopyRange_WhenPartitionedAgain_ThenTheExistingManifestIsReturnedAndNothingIsRewritten()
        {
            PartitionManifest first = await PartitionAsync(copies: (0, 0), replicate: true);
            string patientFile = Directory.GetFiles(Path.Combine(_root, "out", "shared"), "*.ndjson").First();
            DateTime written = File.GetLastWriteTimeUtc(patientFile);

            PartitionManifest second = await PartitionAsync(copies: (0, 0), replicate: true);

            Assert.Equal(first.TotalResources, second.TotalResources);
            Assert.Equal(written, File.GetLastWriteTimeUtc(patientFile));
            await Assert.ThrowsAsync<InvalidOperationException>(() => PartitionAsync(copies: (0, 0), replicate: false));
        }

        [Fact]
        public async Task GivenSecondaryPatientsInTheSameAndOtherBuckets_WhenPartitioned_ThenPointersExistForEveryOtherBucketIncludingExternalAndLinkReferences()
        {
            short home = PlacementHash.BucketForPatient(_p1);
            string sameShard = Enumerable.Range(0, 1000).Select(i => "q" + i).First(c => ShardOf(c) == ShardOf(_p1) && PlacementHash.BucketForPatient(c) != home);
            string sameBucket = Enumerable.Range(0, 2_000_000).Select(i => "s" + i).First(c => PlacementHash.BucketForPatient(c) == home);
            string externalOther = Enumerable.Range(0, 1000).Select(i => "x" + i).First(c => ShardOf(c) != ShardOf(_p1));
            string externalSameBucket = Enumerable.Range(0, 2_000_000).Select(i => "y" + i).First(c => PlacementHash.BucketForPatient(c) == home);
            File.WriteAllLines(Path.Combine(_root, "in", "Patient.ndjson"), [
                $$"""
                {"resourceType":"Patient","id":"{{_p1}}","link":[{"other":{"reference":"Patient/{{_p2}}"},"type":"seealso"},{"other":{"reference":"Patient/{{sameBucket}}"},"type":"seealso"},
                {"other":{"reference":"https://other.example.org/Patient/{{externalOther}}"},"type":"seealso"}]}
                """.ReplaceLineEndings(string.Empty),
                Patient(_p2),
            ]);
            File.WriteAllLines(Path.Combine(_root, "in", "Observation.ndjson"), [
                $$"""
                {"resourceType":"Observation","id":"o1","subject":{"reference":"Patient/{{_p1}}"},"performer":[{"reference":"Patient/{{sameShard}}"},{"reference":"Patient/{{sameBucket}}"},
                {"reference":"Patient/{{_p2}}"},{"reference":"https://other.example.org/Patient/{{externalOther}}"},{"reference":"https://other.example.org/Patient/{{externalSameBucket}}"}]}
                """.ReplaceLineEndings(string.Empty),
            ]);

            await PartitionAsync(copies: (0, 0), replicate: true);

            List<string[]> pointers = ReadRouting(Partitioner.PointerTable);
            string homeText = home.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(
                new[] { $"{_p2}/Observation/o1", $"{_p2}/Patient/{_p1}", $"{externalOther}/Observation/o1", $"{externalOther}/Patient/{_p1}", $"{sameShard}/Observation/o1" }.Order(StringComparer.Ordinal),
                pointers.Select(p => $"{p[1]}/{p[2]}/{p[3]}").Order(StringComparer.Ordinal));
            Assert.All(pointers, p => Assert.Equal(Partitioner.ShardFolder(ShardOf(p[1])), p[0]));
            Assert.All(pointers, p => Assert.Equal(homeText, p[4]));
        }

        [Fact]
        public async Task GivenALineThatIsNotValidUtf8_WhenPartitioned_ThenPartitioningFailsInsteadOfWritingIt()
        {
            byte[] latin1 = System.Text.Encoding.Latin1.GetBytes("""{"resourceType":"Observation","id":"bad","subject":{"display":"Jiménez"}}""" + "\n");
            File.WriteAllBytes(Path.Combine(_root, "in", "Observation.ndjson"), latin1);

            InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() => PartitionAsync(copies: (0, 0), replicate: true));

            Assert.Contains("Observation.ndjson: line 1", exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task GivenAFileFailsAfterAnotherWasWritten_WhenPartitioned_ThenTheOutputFilesAreClosed()
        {
            // Inputs run largest first, so with one worker Patient.ndjson is fully written before Observation.ndjson fails.
            File.WriteAllLines(Path.Combine(_root, "in", "Patient.ndjson"), Enumerable.Range(0, 50).Select(i => Patient("p" + i)));
            File.Delete(Path.Combine(_root, "in", "Practitioner.ndjson"));
            File.WriteAllText(Path.Combine(_root, "in", "Observation.ndjson"), "not json\n");
            var options = new PartitionOptions { ShardCount = Shards, ReplicateReferenceTypes = true, Parallelism = 1 };

            await Assert.ThrowsAnyAsync<Exception>(() => new Partitioner(FileStore.Open(Path.Combine(_root, "in")), FileStore.Open(Path.Combine(_root, "out")), options, TextWriter.Null).RunAsync(default));

            Assert.NotEmpty(Directory.GetFiles(Path.Combine(_root, "out"), "Patient-*.ndjson", SearchOption.AllDirectories));
            Directory.Delete(Path.Combine(_root, "out"), recursive: true);
        }

        [Fact]
        public async Task GivenPartitionedOutput_WhenImportInputsAreListed_ThenShardsGetTheirFolderPlusSharedAndTheBaselineGetsEverything()
        {
            await PartitionAsync(copies: (0, 0), replicate: true);
            IFileStore output = FileStore.Open(Path.Combine(_root, "out"));

            IReadOnlyList<ImportInput> shard0 = await ImportRunner.ListInputsAsync(output, Partitioner.ShardFolder(0), default);
            IReadOnlyList<ImportInput> baseline = await ImportRunner.ListInputsAsync(output, ImportRunner.Baseline, default);

            Assert.Contains(shard0, i => i.ResourceType == "Practitioner");
            Assert.DoesNotContain(shard0, i => i.Url.ToString().Contains("shard-01", StringComparison.Ordinal));
            Assert.DoesNotContain(baseline, i => i.Url.ToString().Contains("_routing", StringComparison.Ordinal));
            Assert.Equal(["Observation", "Patient", "Practitioner"], baseline.Select(i => i.ResourceType).Distinct().Order(StringComparer.Ordinal));
            Assert.Single(baseline, i => i.ResourceType == "Practitioner");

            string request = ImportRunner.BuildRequest(baseline, "InitialLoad").ToJsonString();
            Assert.Contains("\"valueString\":\"InitialLoad\"", request, StringComparison.Ordinal);
        }

        private static int ShardOf(string patientId) => ShardOf(PlacementHash.BucketForPatient(patientId));

        private static int ShardOf(short bucket) => PlacementHash.ShardForBucket(bucket, Shards);

        private static string Patient(string id) => $$"""{"resourceType":"Patient","id":"{{id}}","identifier":[{"value":"{{id}}"}]}""";

        private static string Key(JsonElement resource) => resource.GetProperty("resourceType").GetString() + "/" + resource.GetProperty("id").GetString();

        private async Task<PartitionManifest> PartitionAsync((int First, int Last) copies, bool replicate)
        {
            var options = new PartitionOptions { ShardCount = Shards, FirstCopy = copies.First, LastCopy = copies.Last, ReplicateReferenceTypes = replicate, Parallelism = 2 };
            return await new Partitioner(FileStore.Open(Path.Combine(_root, "in")), FileStore.Open(Path.Combine(_root, "out")), options, TextWriter.Null).RunAsync(default);
        }

        private Dictionary<string, List<JsonElement>> ReadOutput()
        {
            string output = Path.Combine(_root, "out");
            return Directory.GetDirectories(output)
                .Where(d => !Path.GetFileName(d).StartsWith('_'))
                .ToDictionary(
                    d => Path.GetFileName(d),
                    d => Directory.GetFiles(d, "*.ndjson").SelectMany(File.ReadAllLines).Select(l => JsonDocument.Parse(l).RootElement).ToList());
        }

        private List<string[]> ReadRouting(string table)
        {
            return Directory.GetDirectories(Path.Combine(_root, "out"), "shard-*")
                .Where(d => Directory.Exists(Path.Combine(d, Partitioner.RoutingFolder)))
                .SelectMany(d => Directory.GetFiles(Path.Combine(d, Partitioner.RoutingFolder), table + "-*.tsv").SelectMany(File.ReadAllLines).Select(l => new[] { Path.GetFileName(d) }.Concat(l.Split('\t')).ToArray()))
                .ToList();
        }
    }
}
