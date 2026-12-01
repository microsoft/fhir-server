// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class StepResult
    {
        public int Concurrency { get; set; }

        public double MeasuredSeconds { get; set; }

        /// <summary>Gets or sets when the measured window started, to line up server-side metrics (SQL, App Insights) with the step.</summary>
        public DateTimeOffset MeasureStartedUtc { get; set; }

        /// <summary>Gets or sets when the measured window ended.</summary>
        public DateTimeOffset MeasureEndedUtc { get; set; }

        public List<CallTypeResult> CallTypes { get; set; } = new();

        public CallTypeResult Total { get; set; }
    }
}
