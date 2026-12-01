// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Per-category counts of diff outcomes by status.
    /// </summary>
    internal sealed class DiffCategorySummary
    {
        public string Category { get; set; }

        public int Queries { get; set; }

        public Dictionary<DiffStatus, int> Counts { get; set; } = new();

        public int Count(DiffStatus status) => Counts.TryGetValue(status, out var count) ? count : 0;
    }
}
