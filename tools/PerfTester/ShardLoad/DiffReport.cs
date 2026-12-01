// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// The result of a shard-diff run: per-category summary and every query or scenario outcome.
    /// </summary>
    internal sealed class DiffReport
    {
        public DateTimeOffset GeneratedUtc { get; set; }

        public string Baseline { get; set; }

        public string Sharded { get; set; }

        public int MaxPages { get; set; }

        public int CompleteMaxPages { get; set; }

        public List<DiffCategorySummary> Summary { get; set; } = new();

        public List<DiffOutcome> Outcomes { get; set; } = new();

        public bool Passed => Outcomes.All(o => o.Status is not (DiffStatus.Mismatch or DiffStatus.Error));

        public static List<DiffCategorySummary> Summarize(IEnumerable<DiffOutcome> outcomes)
        {
            ArgumentNullException.ThrowIfNull(outcomes);
            return outcomes
                .GroupBy(o => o.Category, StringComparer.Ordinal)
                .Select(g => new DiffCategorySummary
                {
                    Category = g.Key,
                    Queries = g.Count(),
                    Counts = g.GroupBy(o => o.Status).ToDictionary(s => s.Key, s => s.Count()),
                })
                .ToList();
        }
    }
}
