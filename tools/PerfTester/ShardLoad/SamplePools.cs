// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;

#pragma warning disable CA5394 // Load generation does not need cryptographic randomness.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Sampled patients indexed by what they can supply to a request, and by shard.
    /// </summary>
    internal sealed class SamplePools
    {
        private readonly SamplePatient[] _all;
        private readonly ConcurrentDictionary<SampleRequirements, SamplePatient[]> _byRequirements = new();

        public SamplePools(SampleSet samples, int shardCount)
        {
            ArgumentNullException.ThrowIfNull(samples);
            ArgumentOutOfRangeException.ThrowIfLessThan(shardCount, 1);
            ShardCount = shardCount;
            _all = samples.Patients.Where(p => !string.IsNullOrWhiteSpace(p.Id)).ToArray();
            if (_all.Length == 0)
            {
                throw new InvalidOperationException("The sample set has no patients with ids.");
            }

            // An Observation that does not live on its patient's shard (first written with an external subject) is dropped: a PUT would
            // rewrite that subject into a local one, and a bundle entry for it would enlist a shard the patient does not predict.
            foreach (var patient in _all.Where(p => p.Observations != null))
            {
                int patientShard = ShardPlacement.GetShard(patient.Id, shardCount);
                patient.Observations.RemoveAll(o => o.GetHomeShard(patientShard, shardCount) != patientShard);
            }

            ByShard = _all.GroupBy(p => ShardPlacement.GetShard(p.Id, shardCount)).ToDictionary(g => g.Key, g => g.ToArray());
            ShardsWithPatients = ByShard.Keys.OrderBy(k => k).ToArray();
            CrossPatient = new CrossPatientPools(samples.CrossPatient, shardCount);
        }

        public int ShardCount { get; }

        public CrossPatientPools CrossPatient { get; }

        public IReadOnlyDictionary<int, SamplePatient[]> ByShard { get; }

        public IReadOnlyList<int> ShardsWithPatients { get; }

        public IReadOnlyList<SamplePatient> All => _all;

        public static bool Satisfies(SampleObservation observation, SampleRequirements requirements)
        {
            ArgumentNullException.ThrowIfNull(observation);
            return (!requirements.HasFlag(SampleRequirements.ObservationId) || !string.IsNullOrEmpty(observation.Id))
                && (!requirements.HasFlag(SampleRequirements.Code) || !string.IsNullOrEmpty(observation.Code))
                && (!requirements.HasFlag(SampleRequirements.Date) || observation.Date.HasValue);
        }

        public IReadOnlyList<SamplePatient> Get(SampleRequirements requirements)
        {
            return _byRequirements.GetOrAdd(requirements, r => _all.Where(p => Satisfies(p, r)).ToArray());
        }

        private static bool Satisfies(SamplePatient patient, SampleRequirements requirements)
        {
            if (requirements.HasFlag(SampleRequirements.Identifier) && (patient.Identifiers == null || patient.Identifiers.Count == 0))
            {
                return false;
            }

            var observationRequirements = requirements & ~SampleRequirements.Identifier;
            return observationRequirements == SampleRequirements.None
                || (patient.Observations != null && patient.Observations.Any(o => Satisfies(o, observationRequirements)));
        }
    }
}
