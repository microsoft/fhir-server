// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class SweepResult
    {
        public string Label { get; set; }

        public string Role { get; set; }

        public string Endpoint { get; set; }

        public double CrossShardFraction { get; set; }

        public int ShardCount { get; set; }

        public int WarmupSeconds { get; set; }

        public int StepDurationSeconds { get; set; }

        public DateTimeOffset StartedUtc { get; set; }

        public DateTimeOffset CompletedUtc { get; set; }

        public List<StepResult> Steps { get; set; } = new();
    }
}
