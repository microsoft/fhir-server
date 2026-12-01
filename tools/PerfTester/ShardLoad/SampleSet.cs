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

        /// <summary>
        /// Drops patients the postload block lists as deleted, so that sweeps and the diff's primary-patient queries skip them.
        /// </summary>
        /// <returns>The number of patients removed.</returns>
        public int RemoveDeletedPatients()
        {
            var deleted = CrossPatient?.Postload?.DeletedPatientIds;
            if (deleted == null || deleted.Count == 0)
            {
                return 0;
            }

            var set = new HashSet<string>(deleted.Where(id => id != null), StringComparer.Ordinal);
            return Patients.RemoveAll(p => p.Id != null && set.Contains(p.Id));
        }
    }
}
