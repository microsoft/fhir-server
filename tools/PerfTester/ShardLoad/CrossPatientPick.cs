// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

#pragma warning disable CA5394 // Load generation does not need cryptographic randomness.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Picks cross-patient values for one expansion of a query template, once each, so placeholders such as {secondaryPatientId}
    /// and {inboundId} in the same query refer to the same pair.
    /// </summary>
    internal sealed class CrossPatientPick
    {
        private const string Hint = "Pass --cross-patient-samples, or re-run shard-sample with --cross-patient-scan, against a dataset with multi-patient resources.";

        private readonly CrossPatientPools _pools;
        private readonly MixEntry _entry;
        private readonly Random _random;
        private (string PatientId, SampleInboundRef Inbound)? _inbound;
        private SampleGroup _group;
        private SampleGroup _largeGroup;
        private (string GroupId, string MemberId)? _groupMember;
        private SamplePatientLink _link;

        public CrossPatientPick(CrossPatientPools pools, MixEntry entry, Random random)
        {
            _pools = pools ?? throw new ArgumentNullException(nameof(pools));
            _entry = entry ?? throw new ArgumentNullException(nameof(entry));
            _random = random ?? throw new ArgumentNullException(nameof(random));
        }

        public (string PatientId, SampleInboundRef Inbound) Inbound => _inbound ??= Pick(
            _pools.Inbound(_entry.InboundType, _entry.External),
            $"secondary patients with cross-shard inbound references of type '{_entry.InboundType ?? "*"}'{(_entry.External.HasValue ? $" (external={_entry.External})" : string.Empty)}");

        public SampleGroup Group => _group ??= Pick(_pools.Groups, "groups");

        public SampleGroup LargeGroup => _largeGroup ??= Pick(_pools.LargeGroups, "groups");

        public (string GroupId, string MemberId) GroupMember => _groupMember ??= Pick(_pools.GroupMembers, "group members");

        public SamplePatientLink Link => _link ??= Pick(_pools.Links, "Patient.link pairs");

        private T Pick<T>(IReadOnlyList<T> pool, string what)
        {
            if (pool.Count == 0)
            {
                throw new InvalidOperationException($"Mix entry '{_entry.Name}' needs {what}, but the cross-patient samples have none. {Hint}");
            }

            return pool[_random.Next(pool.Count)];
        }
    }
}
