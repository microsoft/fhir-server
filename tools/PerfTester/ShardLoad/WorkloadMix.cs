// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

#pragma warning disable CA5394 // Load generation does not need cryptographic randomness.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Picks mix entries in proportion to their weights. Thread-safe; callers pass their own <see cref="Random"/>.
    /// </summary>
    internal sealed class WorkloadMix
    {
        private readonly MixEntry[] _entries;
        private readonly double[] _cumulativeWeights;
        private readonly double _totalWeight;

        public WorkloadMix(IEnumerable<MixEntry> entries)
        {
            ArgumentNullException.ThrowIfNull(entries);
            var list = entries.ToList();
            Validate(list);
            _entries = list.Where(e => e.Weight > 0).ToArray();
            _cumulativeWeights = new double[_entries.Length];
            double sum = 0;
            for (int i = 0; i < _entries.Length; i++)
            {
                sum += _entries[i].Weight;
                _cumulativeWeights[i] = sum;
            }

            _totalWeight = sum;
        }

        public IReadOnlyList<MixEntry> Entries => _entries;

        public MixEntry Pick(Random random)
        {
            ArgumentNullException.ThrowIfNull(random);
            double point = random.NextDouble() * _totalWeight;
            int index = Array.BinarySearch(_cumulativeWeights, point);
            index = index < 0 ? ~index : index + 1; // An exact hit on a boundary belongs to the next entry.
            return _entries[Math.Min(index, _entries.Length - 1)];
        }

        public static void Validate(IReadOnlyCollection<MixEntry> entries)
        {
            ArgumentNullException.ThrowIfNull(entries);
            if (entries.Count == 0 || !entries.Any(e => e.Weight > 0))
            {
                throw new InvalidOperationException("The mix needs at least one entry with a positive weight.");
            }

            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Name) || entry.Weight < 0 || double.IsNaN(entry.Weight) || double.IsInfinity(entry.Weight))
                {
                    throw new InvalidOperationException($"Mix entry '{entry.Name}' needs a name and a finite, non-negative weight.");
                }

                if (entry.Kind == CallKind.Get && string.IsNullOrWhiteSpace(entry.Query))
                {
                    throw new InvalidOperationException($"Mix entry '{entry.Name}' of kind Get needs a query.");
                }

                if (entry.Kind is CallKind.MultiPatientCreate or CallKind.MembershipUpdate && !PointerResourceFactory.IsSupported(entry.ResourceType))
                {
                    throw new InvalidOperationException($"Mix entry '{entry.Name}' of kind {entry.Kind} needs resourceType: {string.Join(", ", PointerResourceFactory.SupportedTypes)}.");
                }

                if (entry.MinPatients < 1 || entry.MaxPatients < entry.MinPatients || entry.PoolSize < 1)
                {
                    throw new InvalidOperationException($"Mix entry '{entry.Name}' needs 1 <= minPatients <= maxPatients and a positive poolSize.");
                }

                RequestFactory.GetRequirements(entry.Query);

                if (entry.DateWindowHours <= 0)
                {
                    throw new InvalidOperationException($"Mix entry '{entry.Name}' needs a positive dateWindowHours.");
                }
            }

            if (entries.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
            {
                throw new InvalidOperationException("Mix entry names must be unique.");
            }
        }
    }
}
