// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;
using System.Text.Json.Serialization;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Sweep configuration, read from a JSON file (see workload.json).
    /// </summary>
    internal sealed class WorkloadConfig
    {
        /// <summary>Gets or sets the topologies to sweep, one after another, with identical settings.</summary>
        public List<TargetConfig> Targets { get; set; } = new();

        /// <summary>Gets or sets a local path or blob URL of the sample file produced by shard-sample.</summary>
        public string SamplesPath { get; set; } = "samples.json";

        public string OutputDirectory { get; set; } = "shard-load-results";

        /// <summary>
        /// Gets or sets the shard count N of the sharded topology. Used for both targets, so they receive the same
        /// same-shard / cross-shard bundle mix.
        /// </summary>
        public int ShardCount { get; set; } = 10;

        public List<int> ConcurrencySteps { get; set; } = new() { 32, 64, 128, 256, 512 };

        public int WarmupSeconds { get; set; } = 60;

        public int StepDurationSeconds { get; set; } = 300;

        public int CooldownSeconds { get; set; } = 10;

        public int RequestTimeoutSeconds { get; set; } = 100;

        /// <summary>Gets or sets how many times a call is retried on a status in <see cref="RetryStatusCodes"/>.</summary>
        public int MaxRetries { get; set; } = 3;

        public List<int> RetryStatusCodes { get; set; } = new() { 429, 503 };

        public int RetryBackoffMilliseconds { get; set; } = 200;

        public int Seed { get; set; } = 20261130;

        /// <summary>
        /// Gets or sets the response header carrying server-side transaction retries, summed per call type. A response without
        /// it counts as "not reported", not as zero. Set to null to ignore it.
        /// </summary>
        public string TransactionRetryHeader { get; set; } = "x-ms-sharding-transaction-retries";

        /// <summary>
        /// Gets or sets the response header carrying the number of shards a transaction bundle enlisted. Each successful bundle's
        /// value is recorded against the span the generator intended. A response without it counts as "not reported".
        /// </summary>
        public string TransactionShardsHeader { get; set; } = "x-ms-sharding-transaction-shards";

        /// <summary>Gets or sets the Prefer header sent on writes.</summary>
        public string WritePrefer { get; set; } = "return=minimal";

        public AuthConfig Auth { get; set; } = new();

        public TransactionConfig Transactions { get; set; } = new();

        public List<MixEntry> Mix { get; set; } = new();

        public static WorkloadConfig Load(string path)
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<WorkloadConfig>(json, ConfigJson.Options) ?? throw new InvalidOperationException($"Config '{path}' is empty.");
        }

        public void Validate()
        {
            if (Targets.Count == 0)
            {
                throw new InvalidOperationException("At least one target is required.");
            }

            foreach (var target in Targets)
            {
                if (string.IsNullOrWhiteSpace(target.Label) || !Uri.TryCreate(target.Endpoint, UriKind.Absolute, out _))
                {
                    throw new InvalidOperationException($"Target '{target.Label}' needs a label and an absolute endpoint.");
                }
            }

            if (Targets.Select(t => t.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Targets.Count)
            {
                throw new InvalidOperationException("Target labels must be unique.");
            }

            if (ShardCount < 1 || ConcurrencySteps.Count == 0 || ConcurrencySteps.Any(c => c < 1) || StepDurationSeconds < 1 || WarmupSeconds < 0)
            {
                throw new InvalidOperationException("shardCount, concurrencySteps and stepDurationSeconds must be positive; warmupSeconds must not be negative.");
            }

            Transactions.Validate(ShardCount, Mix.Any(m => m.Kind == CallKind.Transaction && m.Weight > 0));
            WorkloadMix.Validate(Mix);
        }
    }
}
