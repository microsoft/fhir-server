// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Identity;
using Azure.Storage.Blobs;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Values sampled from a loaded dataset. Produced by <see cref="Sampler"/> and consumed by the sweep runner.
    /// </summary>
    internal sealed class SampleSet
    {
        public DateTimeOffset GeneratedUtc { get; set; }

        public List<SamplePatient> Patients { get; set; } = new();

        /// <summary>Gets or sets multi-patient and unanchored resources; null when not sampled.</summary>
        public CrossPatientSamples CrossPatient { get; set; }
    }
}
