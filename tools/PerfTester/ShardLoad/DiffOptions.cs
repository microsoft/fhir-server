// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Options for shard-diff, the correctness comparison of a sharded server against a single-database baseline holding the same data.
    /// </summary>
    internal sealed class DiffOptions
    {
        public string Baseline { get; set; }

        public string Sharded { get; set; }

        public string SamplesPath { get; set; }

        public List<string> CrossPatientSamplesPaths { get; set; } = new();

        public string CorpusPath { get; set; }

        public string WriteCorpusPath { get; set; }

        public string OutputDirectory { get; set; } = "shard-diff-results";

        public int MaxPages { get; set; } = 100;

        /// <summary>Gets or sets the page limit for the complete form of a truncated unsorted search; 0 disables completion.</summary>
        public int CompleteMaxPages { get; set; } = 2000;

        public int PerTemplate { get; set; } = 5;

        public bool Writes { get; set; } = true;

        public int Parallel { get; set; } = 8;

        public int Seed { get; set; } = 1;

        public int ShardCount { get; set; } = 10;

        public int RequestTimeoutSeconds { get; set; } = 120;

        public AuthConfig Auth { get; set; } = new();

        public void Validate()
        {
            if (string.IsNullOrEmpty(Baseline) || string.IsNullOrEmpty(Sharded))
            {
                throw new ArgumentException("--baseline and --sharded are required.");
            }

            if (string.IsNullOrEmpty(SamplesPath) && string.IsNullOrEmpty(CorpusPath))
            {
                throw new ArgumentException("--samples (or --corpus) is required.");
            }

            ArgumentOutOfRangeException.ThrowIfLessThan(MaxPages, 1);
            ArgumentOutOfRangeException.ThrowIfNegative(CompleteMaxPages);
            ArgumentOutOfRangeException.ThrowIfLessThan(PerTemplate, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(Parallel, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(ShardCount, 1);
        }
    }
}
