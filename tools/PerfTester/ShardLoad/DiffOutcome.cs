// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// The comparison result for one query or write scenario.
    /// </summary>
    internal sealed class DiffOutcome
    {
        public string Category { get; set; }

        public string Name { get; set; }

        public string Query { get; set; }

        public DiffStatus Status { get; set; }

        /// <summary>Gets or sets a short description of each difference (at most a few sample keys each).</summary>
        public List<string> Details { get; set; } = new();

        public DiffResultSet Baseline { get; set; }

        public DiffResultSet Sharded { get; set; }

        public List<string> BaselineFacts { get; set; }

        public List<string> ShardedFacts { get; set; }
    }
}
