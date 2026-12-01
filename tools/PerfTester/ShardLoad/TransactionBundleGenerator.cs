// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Text.Json.Nodes;

#pragma warning disable CA5394 // Load generation does not need cryptographic randomness.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Builds transaction bundles of Observation creates and updates. Same-shard bundles reference patients on one shard;
    /// cross-shard bundles reference one patient on each of 2-3 distinct shards.
    /// </summary>
    internal sealed class TransactionBundleGenerator
    {
        private readonly SamplePools _pools;
        private readonly TransactionConfig _config;

        public TransactionBundleGenerator(SamplePools pools, TransactionConfig config)
        {
            _pools = pools ?? throw new ArgumentNullException(nameof(pools));
            _config = config ?? throw new ArgumentNullException(nameof(config));
        }

        public GeneratedBundle Generate(Random random, double crossShardFraction)
        {
            ArgumentNullException.ThrowIfNull(random);
            return Generate(random, crossShardFraction > 0 && random.NextDouble() < crossShardFraction);
        }

        public GeneratedBundle Generate(Random random, bool crossShard)
        {
            ArgumentNullException.ThrowIfNull(random);
            var patients = crossShard ? PickCrossShardPatients(random) : PickSameShardPatients(random);
            int entryCount = Math.Max(_config.EntriesPerBundle, patients.Count);
            var usedObservationIds = new HashSet<string>(StringComparer.Ordinal);
            var entries = new JsonArray();
            for (int i = 0; i < entryCount; i++)
            {
                entries.Add(BuildEntry(random, patients[i % patients.Count], usedObservationIds));
            }

            var bundle = new JsonObject
            {
                ["resourceType"] = "Bundle",
                ["type"] = "transaction",
                ["entry"] = entries,
            };

            return new GeneratedBundle
            {
                Json = bundle.ToJsonString(),
                IsCrossShard = crossShard,
                PatientIds = patients.Select(p => p.Id).ToList(),
                Shards = patients.Select(p => ShardPlacement.GetShard(p.Id, _pools.ShardCount)).Distinct().OrderBy(s => s).ToList(),
                EntryCount = entryCount,
            };
        }

        private List<SamplePatient> PickSameShardPatients(Random random)
        {
            var first = _pools.All[random.Next(_pools.All.Count)];
            var shardPatients = _pools.ByShard[ShardPlacement.GetShard(first.Id, _pools.ShardCount)];
            var result = new List<SamplePatient> { first };
            int wanted = Math.Min(_config.PatientsPerSameShardBundle, shardPatients.Length);
            for (int attempts = 0; result.Count < wanted && attempts < wanted * 10; attempts++)
            {
                var candidate = shardPatients[random.Next(shardPatients.Length)];
                if (!result.Contains(candidate))
                {
                    result.Add(candidate);
                }
            }

            return result;
        }

        private List<SamplePatient> PickCrossShardPatients(Random random)
        {
            var shards = _pools.ShardsWithPatients.ToArray();
            if (shards.Length < 2)
            {
                throw new InvalidOperationException($"Cross-shard bundles need sampled patients on at least 2 of {_pools.ShardCount} shards; the samples cover {shards.Length}.");
            }

            int span = random.Next(_config.MinShardsPerCrossShardBundle, _config.MaxShardsPerCrossShardBundle + 1);
            span = Math.Min(span, shards.Length);

            // Partial Fisher-Yates: the first `span` slots become a random distinct subset of shards.
            for (int i = 0; i < span; i++)
            {
                int j = random.Next(i, shards.Length);
                (shards[i], shards[j]) = (shards[j], shards[i]);
            }

            return shards.Take(span).Select(s => _pools.ByShard[s][random.Next(_pools.ByShard[s].Length)]).ToList();
        }

        private JsonObject BuildEntry(Random random, SamplePatient patient, HashSet<string> usedObservationIds)
        {
            if (random.NextDouble() < _config.UpdateFraction)
            {
                var candidates = patient.Observations?.Where(o => !string.IsNullOrEmpty(o.Id) && !usedObservationIds.Contains(o.Id)).ToList();
                if (candidates != null && candidates.Count > 0)
                {
                    var observation = candidates[random.Next(candidates.Count)];
                    usedObservationIds.Add(observation.Id);
                    return new JsonObject
                    {
                        ["resource"] = ObservationFactory.Build(random, observation.Id, patient.Id, observation.Code ?? ObservationFactory.PickCode(random, patient)),
                        ["request"] = new JsonObject { ["method"] = "PUT", ["url"] = $"Observation/{observation.Id}" },
                    };
                }
            }

            return new JsonObject
            {
                ["fullUrl"] = "urn:uuid:" + NewGuid(random).ToString("D", CultureInfo.InvariantCulture),
                ["resource"] = ObservationFactory.Build(random, null, patient.Id, ObservationFactory.PickCode(random, patient)),
                ["request"] = new JsonObject { ["method"] = "POST", ["url"] = "Observation" },
            };
        }

        private static Guid NewGuid(Random random)
        {
            Span<byte> bytes = stackalloc byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }
    }
}
