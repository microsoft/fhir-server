// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Cross-patient samples indexed for the pointer-path call types.
    /// </summary>
    internal sealed class CrossPatientPools
    {
        private readonly SampleSecondaryPatient[] _secondary;
        private readonly int _shardCount;
        private readonly ConcurrentDictionary<string, (string PatientId, SampleInboundRef Inbound)[]> _inbound = new(StringComparer.Ordinal);

        public CrossPatientPools(CrossPatientSamples samples, int shardCount)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(shardCount, 1);
            samples ??= new CrossPatientSamples();
            _shardCount = shardCount;
            _secondary = (samples.SecondaryPatients ?? new()).Where(s => !string.IsNullOrWhiteSpace(s?.Id)).ToArray();
            Groups = (samples.Groups ?? new()).Where(g => !string.IsNullOrWhiteSpace(g?.Id)).ToArray();

            // The largest tenth of the groups (at least one) by member count.
            var bySize = Groups.OrderByDescending(g => Math.Max(g.Size, g.MemberIds?.Count ?? 0)).ToArray();
            LargeGroups = bySize.Take(Math.Max(1, bySize.Length / 10)).ToArray();
            GroupMembers = Groups.SelectMany(g => (g.MemberIds ?? new()).Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => (g.Id, m))).ToArray();
            Links = (samples.Links ?? new()).Where(l => !string.IsNullOrWhiteSpace(l?.PatientId) && !string.IsNullOrWhiteSpace(l.OtherId)).ToArray();
        }

        public IReadOnlyList<SampleGroup> Groups { get; }

        public IReadOnlyList<SampleGroup> LargeGroups { get; }

        public IReadOnlyList<(string GroupId, string MemberId)> GroupMembers { get; }

        public IReadOnlyList<SamplePatientLink> Links { get; }

        /// <summary>
        /// Returns whether a reference from a resource to a secondary patient goes through a compartment pointer: the resource's home
        /// patient is on another shard, the home is unknown, or the reference is external (pointers for those are kept by id).
        /// </summary>
        public static bool IsPointer(string secondaryPatientId, SampleInboundRef inbound, int shardCount)
        {
            ArgumentNullException.ThrowIfNull(inbound);
            return inbound.External
                || string.IsNullOrEmpty(inbound.HomePatientId)
                || (inbound.HomePatientId != secondaryPatientId
                    && ShardPlacement.GetShard(inbound.HomePatientId, shardCount) != ShardPlacement.GetShard(secondaryPatientId, shardCount));
        }

        /// <summary>
        /// Returns whether an inbound reference matches a filter: a comma-separated list of "Type" or "Type.param" (null or "*" for any),
        /// and an external flag (null for any).
        /// </summary>
        public static bool Matches(SampleInboundRef inbound, string inboundTypes, bool? external)
        {
            ArgumentNullException.ThrowIfNull(inbound);
            if (external.HasValue && inbound.External != external.Value)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(inboundTypes) || inboundTypes.Trim() == "*")
            {
                return true;
            }

            foreach (var filter in inboundTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int dot = filter.IndexOf('.', StringComparison.Ordinal);
                var type = dot < 0 ? filter : filter[..dot];
                var param = dot < 0 ? null : filter[(dot + 1)..];
                if (string.Equals(inbound.Type, type, StringComparison.Ordinal) && (param == null || string.Equals(inbound.Param, param, StringComparison.Ordinal)))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Returns (secondary patient, inbound resource) pairs that reach the patient through a compartment pointer.
        /// </summary>
        public IReadOnlyList<(string PatientId, SampleInboundRef Inbound)> Inbound(string inboundTypes, bool? external)
        {
            var key = (inboundTypes ?? "*") + "|" + (external?.ToString() ?? "any");
            return _inbound.GetOrAdd(key, _ => _secondary
                .SelectMany(s => (s.Inbound ?? new())
                    .Where(i => i != null && !string.IsNullOrEmpty(i.Type) && Matches(i, inboundTypes, external) && IsPointer(s.Id, i, _shardCount))
                    .Select(i => (s.Id, i)))
                .ToArray());
        }
    }
}
