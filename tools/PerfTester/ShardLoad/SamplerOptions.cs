// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;

#pragma warning disable CA1303 // Console output is not localized.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class SamplerOptions
    {
        public string Endpoint { get; set; }

        public string Output { get; set; } = "samples.json";

        public int Patients { get; set; } = 2000;

        public int ObservationsPerPatient { get; set; } = 20;

        /// <summary>Gets or sets how many _lastUpdated time slices patients are drawn from, so the sample spreads across the dataset.</summary>
        public int Slices { get; set; } = 100;

        public int Parallel { get; set; } = 16;

        public int ShardCount { get; set; } = 10;

        /// <summary>Gets or sets how many resources each cross-patient scan reads (multi-patient types, links, unanchored, ...); 0 disables.</summary>
        public int CrossPatientScan { get; set; } = 500;

        public int RequestTimeoutSeconds { get; set; } = 120;

        public AuthConfig Auth { get; set; } = new();
    }
}
