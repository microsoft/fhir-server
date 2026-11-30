// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class CallTypeResult
    {
        public string Name { get; set; }

        public string Category { get; set; }

        public long Completed { get; set; }

        public long Succeeded { get; set; }

        public double ThroughputPerSecond { get; set; }

        public double SuccessPerSecond { get; set; }

        /// <summary>Gets or sets latency over successful (2xx) calls, including client retries.</summary>
        public LatencySummary LatencyMs { get; set; }

        public SortedDictionary<string, long> ErrorsByStatus { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Gets or sets the number of calls that needed at least one client retry.</summary>
        public long RetriedCalls { get; set; }

        public long RetryAttempts { get; set; }

        /// <summary>Gets or sets transaction bundles that finally failed (the server rolled the whole bundle back).</summary>
        public long Aborted { get; set; }

        /// <summary>Gets or sets the sum of the server retry header over the calls that reported it.</summary>
        public long ServerRetries { get; set; }

        /// <summary>Gets or sets how many calls carried the server retry header; 0 means the server did not report retries.</summary>
        public long ServerRetriesReportedCalls { get; set; }

        /// <summary>Gets or sets how many successful bundles carried the enlisted-shards header.</summary>
        public long ShardSpanReportedCalls { get; set; }

        /// <summary>Gets or sets how many of those bundles enlisted a different number of shards than the generator intended.</summary>
        public long ShardSpanMismatches { get; set; }

        /// <summary>Gets or sets reported bundles counted by "intended-&gt;enlisted" shard span, e.g. "2-&gt;2".</summary>
        public SortedDictionary<string, long> ShardSpans { get; set; } = new(StringComparer.Ordinal);
    }
}
