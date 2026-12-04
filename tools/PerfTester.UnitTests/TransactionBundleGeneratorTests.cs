// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------
using System.Text.Json.Nodes;
using Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad;
using Xunit;

#pragma warning disable CA5394 // Test randomness.

namespace Microsoft.Health.Internal.Fhir.PerfTester.UnitTests
{
    public class TransactionBundleGeneratorTests
    {
        private readonly SamplePools _pools = TestSamples.Pools();

        [Fact]
        public void GivenASameShardBundle_WhenGenerated_ThenAllEntriesReferencePatientsOnOneShard()
        {
            var generator = new TransactionBundleGenerator(_pools, new TransactionConfig { PatientsPerSameShardBundle = 3, EntriesPerBundle = 6 });
            var random = new Random(1);

            for (int i = 0; i < 500; i++)
            {
                var bundle = generator.Generate(random, crossShard: false);

                Assert.False(bundle.IsCrossShard);
                Assert.Single(bundle.Shards);
                Assert.Equal(bundle.Shards, ShardsReferencedBy(bundle.Json));
                Assert.Equal(6, bundle.EntryCount);
            }
        }

        [Fact]
        public void GivenACrossShardBundle_WhenGenerated_ThenEntriesSpanTwoToThreeShardsMatchingTheSubjects()
        {
            var generator = new TransactionBundleGenerator(_pools, new TransactionConfig { EntriesPerBundle = 4 });
            var random = new Random(2);
            var spans = new HashSet<int>();

            for (int i = 0; i < 500; i++)
            {
                var bundle = generator.Generate(random, crossShard: true);

                Assert.True(bundle.IsCrossShard);
                Assert.InRange(bundle.Shards.Count, 2, 3);
                Assert.Equal(bundle.Shards, ShardsReferencedBy(bundle.Json));
                Assert.Equal(bundle.Shards.Count, bundle.PatientIds.Count);
                spans.Add(bundle.Shards.Count);
            }

            Assert.Equal(new[] { 2, 3 }, spans.Order());
        }

        [Fact]
        public void GivenMoreShardsPerBundleThanEntries_WhenGenerated_ThenEveryPatientStillGetsAnEntry()
        {
            var generator = new TransactionBundleGenerator(_pools, new TransactionConfig { EntriesPerBundle = 1, MinShardsPerCrossShardBundle = 3, MaxShardsPerCrossShardBundle = 3 });

            var bundle = generator.Generate(new Random(3), crossShard: true);

            Assert.Equal(3, bundle.EntryCount);
            Assert.Equal(3, ShardsReferencedBy(bundle.Json).Count);
        }

        [Theory]
        [InlineData(0.0)]
        [InlineData(0.05)]
        [InlineData(0.2)]
        public void GivenACrossShardFraction_WhenManyBundlesAreGenerated_ThenTheCrossShardShareMatches(double fraction)
        {
            var generator = new TransactionBundleGenerator(_pools, new TransactionConfig());
            var random = new Random(4);
            const int bundles = 20000;

            int crossShard = Enumerable.Range(0, bundles).Count(_ => generator.Generate(random, fraction).IsCrossShard);

            Assert.InRange(crossShard / (double)bundles, fraction - 0.01, fraction + 0.01);
        }

        [Fact]
        public void GivenUpdatesInABundle_WhenGenerated_ThenNoObservationIsUpdatedTwice()
        {
            var generator = new TransactionBundleGenerator(_pools, new TransactionConfig { EntriesPerBundle = 10, UpdateFraction = 1 });
            var random = new Random(5);

            for (int i = 0; i < 200; i++)
            {
                var entries = JsonNode.Parse(generator.Generate(random, crossShard: false).Json)["entry"].AsArray();
                var putUrls = entries.Select(e => e["request"]).Where(r => (string)r["method"] == "PUT").Select(r => (string)r["url"]).ToList();

                Assert.NotEmpty(putUrls);
                Assert.Equal(putUrls.Count, putUrls.Distinct(StringComparer.Ordinal).Count());
            }
        }

        [Fact]
        public void GivenSamplesOnOneShard_WhenACrossShardBundleIsRequested_ThenItThrows()
        {
            var onePatient = new SamplePools(TestSamples.Create(patients: 1), TestSamples.ShardCount);
            var generator = new TransactionBundleGenerator(onePatient, new TransactionConfig());

            Assert.Throws<InvalidOperationException>(() => generator.Generate(new Random(6), crossShard: true));
        }

        [Fact]
        public void GivenAnObservationNotOnItsPatientsShard_WhenBundlesAreGenerated_ThenItIsNeverUpdatedAndTheSpanFollowsTheHomeShards()
        {
            const int shardCount = 10;
            const string patientId = "p-1";
            int patientShard = ShardPlacement.GetShard(patientId, shardCount);
            string foreignId = Enumerable.Range(0, 1000).Select(i => $"o-{i}").First(id => ShardPlacement.GetShard("Observation/" + id, shardCount) != patientShard);
            string localById = Enumerable.Range(0, 1000).Select(i => $"l-{i}").First(id => ShardPlacement.GetShard("Observation/" + id, shardCount) == patientShard);
            var patient = new SamplePatient
            {
                Id = patientId,
                Observations =
                {
                    new SampleObservation { Id = foreignId, Code = "s|c", PlacedById = true },
                    new SampleObservation { Id = "moved", Code = "s|c", HomeShard = (patientShard + 1) % shardCount },
                    new SampleObservation { Id = "local", Code = "s|c", HomeShard = patientShard },
                    new SampleObservation { Id = localById, Code = "s|c", PlacedById = true },
                },
            };
            var pools = new SamplePools(new SampleSet { Patients = { patient } }, shardCount);
            var generator = new TransactionBundleGenerator(pools, new TransactionConfig { PatientsPerSameShardBundle = 1, EntriesPerBundle = 2, UpdateFraction = 1 });
            var random = new Random(7);

            var putUrls = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < 200; i++)
            {
                var bundle = generator.Generate(random, crossShard: false);
                Assert.Equal(new[] { patientShard }, bundle.Shards);
                foreach (var request in JsonNode.Parse(bundle.Json)["entry"].AsArray().Select(e => e["request"]).Where(r => (string)r["method"] == "PUT"))
                {
                    putUrls.Add((string)request["url"]);
                }
            }

            Assert.Equal(new[] { "Observation/" + localById, "Observation/local" }, putUrls.Order(StringComparer.Ordinal));
        }

        private static List<int> ShardsReferencedBy(string bundleJson)
        {
            var bundle = JsonNode.Parse(bundleJson);
            Assert.Equal("transaction", (string)bundle["type"]);
            return bundle["entry"].AsArray()
                .Select(e => ((string)e["resource"]["subject"]["reference"])["Patient/".Length..])
                .Select(id => ShardPlacement.GetShard(id, TestSamples.ShardCount))
                .Distinct()
                .Order()
                .ToList();
        }
    }
}
