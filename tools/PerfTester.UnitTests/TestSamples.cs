// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------
using Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad;

namespace Microsoft.Health.Internal.Fhir.PerfTester.UnitTests
{
    internal static class TestSamples
    {
        public const int ShardCount = 10;

        public static SampleSet Create(int patients = 500, int observationsPerPatient = 3)
        {
            var set = new SampleSet { GeneratedUtc = DateTimeOffset.UtcNow };
            for (int p = 0; p < patients; p++)
            {
                var patient = new SamplePatient { Id = $"patient-{p}", Identifiers = { $"urn:test|mrn-{p}" } };
                for (int o = 0; o < observationsPerPatient; o++)
                {
                    patient.Observations.Add(new SampleObservation
                    {
                        Id = $"obs-{p}-{o}",
                        Code = "http://loinc.org|8867-4",
                        Date = new DateTimeOffset(2024, 1, 1, 12, 0, 0, TimeSpan.Zero).AddDays(o),
                    });
                }

                set.Patients.Add(patient);
            }

            return set;
        }

        public static SamplePools Pools(int patients = 500, int observationsPerPatient = 3, int shardCount = ShardCount)
        {
            return new SamplePools(Create(patients, observationsPerPatient), shardCount);
        }
    }
}
