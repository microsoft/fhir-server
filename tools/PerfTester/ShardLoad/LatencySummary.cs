// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class LatencySummary
    {
        public double P50 { get; set; }

        public double P95 { get; set; }

        public double P99 { get; set; }

        public double Max { get; set; }

        public double Mean { get; set; }

        public static LatencySummary FromSorted(double[] sorted)
        {
            ArgumentNullException.ThrowIfNull(sorted);
            if (sorted.Length == 0)
            {
                return new LatencySummary();
            }

            return new LatencySummary
            {
                P50 = Math.Round(Percentile(sorted, 50), 2),
                P95 = Math.Round(Percentile(sorted, 95), 2),
                P99 = Math.Round(Percentile(sorted, 99), 2),
                Max = Math.Round(sorted[^1], 2),
                Mean = Math.Round(sorted.Average(), 2),
            };
        }

        /// <summary>Nearest-rank percentile of an ascending array.</summary>
        public static double Percentile(double[] sorted, double percentile)
        {
            ArgumentNullException.ThrowIfNull(sorted);
            if (sorted.Length == 0)
            {
                return 0;
            }

            int rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Length);
            return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
        }
    }
}
