// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;
using System.Text.Json.Serialization;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class TransactionConfig
    {
        /// <summary>Gets or sets the cross-shard fractions to sweep; each fraction is a separate sweep per target.</summary>
        public List<double> CrossShardFractions { get; set; } = new() { 0.05 };

        public int EntriesPerBundle { get; set; } = 4;

        public int MinShardsPerCrossShardBundle { get; set; } = 2;

        public int MaxShardsPerCrossShardBundle { get; set; } = 3;

        /// <summary>Gets or sets how many patients (all on one shard) a same-shard bundle touches.</summary>
        public int PatientsPerSameShardBundle { get; set; } = 1;

        /// <summary>Gets or sets the fraction of bundle entries that update an existing Observation instead of creating one.</summary>
        public double UpdateFraction { get; set; } = 0.5;

        public void Validate(int shardCount, bool transactionsInMix)
        {
            if (CrossShardFractions.Count == 0 || CrossShardFractions.Any(f => f < 0 || f > 1))
            {
                throw new InvalidOperationException("transactions.crossShardFractions must be a non-empty list of values in [0, 1].");
            }

            if (EntriesPerBundle < 1 || PatientsPerSameShardBundle < 1 || UpdateFraction < 0 || UpdateFraction > 1)
            {
                throw new InvalidOperationException("transactions.entriesPerBundle and patientsPerSameShardBundle must be positive; updateFraction must be in [0, 1].");
            }

            if (MinShardsPerCrossShardBundle < 2 || MaxShardsPerCrossShardBundle < MinShardsPerCrossShardBundle)
            {
                throw new InvalidOperationException("transactions.minShardsPerCrossShardBundle must be at least 2 and not above maxShardsPerCrossShardBundle.");
            }

            if (transactionsInMix && CrossShardFractions.Any(f => f > 0) && shardCount < MinShardsPerCrossShardBundle)
            {
                throw new InvalidOperationException($"Cross-shard bundles need shardCount >= {MinShardsPerCrossShardBundle}; shardCount is {shardCount}.");
            }
        }
    }
}
