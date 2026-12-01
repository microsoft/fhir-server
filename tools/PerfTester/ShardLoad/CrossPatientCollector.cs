// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Text.Json;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Builds <see cref="CrossPatientSamples"/> from resources read off a server. Each resource's home patient and external references
    /// come from <see cref="CompartmentRules"/>, so the samples match the placement the core applies. Not thread-safe.
    /// </summary>
    internal sealed class CrossPatientCollector
    {
        private readonly int _maxGroupMembers;
        private readonly Dictionary<string, SampleSecondaryPatient> _secondary = new(StringComparer.Ordinal);
        private readonly HashSet<string> _inboundSeen = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SampleHousehold> _households = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SampleGroup> _groups = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SampleAppointment> _appointments = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SamplePatientLink> _links = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SampleResourceRef> _unanchored = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SampleIndirect> _indirect = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SampleResourceRef> _referenceTypes = new(StringComparer.Ordinal);

        public CrossPatientCollector(int maxGroupMembers = 200)
        {
            _maxGroupMembers = Math.Max(1, maxGroupMembers);
        }

        public int IndirectCount => _indirect.Count;

        /// <summary>
        /// Records a resource's patient references: every reference to a patient other than its home (or an external one) is an inbound
        /// reference for that secondary patient. Coverage, Group, Appointment and Patient.link also feed their own sections.
        /// </summary>
        public void Add(JsonElement resource)
        {
            var type = FhirBundle.GetString(resource, "resourceType");
            var id = FhirBundle.GetString(resource, "id");
            if (type == null || id == null)
            {
                return;
            }

            var home = CompartmentRules.GetHomePatientId(resource);
            var references = CompartmentRules.GetPatientReferences(resource);
            int groupMembers = 0;
            foreach (var reference in references)
            {
                if (type == "Group" && ++groupMembers > _maxGroupMembers)
                {
                    break;
                }

                if (reference.External || !string.Equals(reference.PatientId, home, StringComparison.Ordinal))
                {
                    AddInbound(reference.PatientId, new SampleInboundRef { Type = type, Id = id, Param = reference.Param, HomePatientId = home, External = reference.External });
                }
            }

            var local = references.Where(r => !r.External).ToList();
            switch (type)
            {
                case "Coverage":
                    var subscriber = local.FirstOrDefault(r => r.Param == "subscriber")?.PatientId;
                    var beneficiary = local.FirstOrDefault(r => r.Param == "beneficiary")?.PatientId;
                    if (subscriber != null)
                    {
                        if (!_households.TryGetValue(subscriber, out var household))
                        {
                            household = new SampleHousehold { SubscriberId = subscriber };
                            _households.Add(subscriber, household);
                        }

                        AddDistinct(household.CoverageIds, id);
                        if (beneficiary != null && beneficiary != subscriber)
                        {
                            AddDistinct(household.MemberIds, beneficiary);
                        }
                    }

                    break;
                case "Group":
                    var members = local.Where(r => r.Param == "member").Select(r => r.PatientId).Distinct(StringComparer.Ordinal).ToList();
                    int size = resource.TryGetProperty("quantity", out var quantity) && quantity.ValueKind == JsonValueKind.Number && quantity.TryGetInt32(out var q) ? q : 0;
                    _groups[id] = new SampleGroup { Id = id, Size = Math.Max(size, members.Count), MemberIds = members.Take(_maxGroupMembers).ToList() };
                    break;
                case "Appointment":
                    _appointments[id] = new SampleAppointment { Id = id, ParticipantIds = local.Select(r => r.PatientId).Distinct(StringComparer.Ordinal).ToList() };
                    break;
                case "Patient":
                    foreach (var link in references.Where(r => r.Param == "link" && (r.External || r.PatientId != id)))
                    {
                        _links.TryAdd(
                            id + "|" + (link.External ? link.Reference : link.PatientId),
                            new SamplePatientLink { PatientId = id, OtherId = link.PatientId, External = link.External, Reference = link.External ? link.Reference : null });
                    }

                    break;
            }
        }

        /// <summary>
        /// Records a resource with no patient reference, which the core places by hashing the resource.
        /// </summary>
        public void AddUnanchored(JsonElement resource)
        {
            var key = FhirBundle.Key(resource);
            if (key != null && CompartmentRules.GetHomePatientId(resource) == null)
            {
                _unanchored.TryAdd(key, new SampleResourceRef { Type = FhirBundle.GetString(resource, "resourceType"), Id = FhirBundle.GetString(resource, "id") });
            }
        }

        /// <summary>
        /// Records the resources of a search like <c>Observation?_include=Observation:specimen</c>: each match whose
        /// <paramref name="referenceElement"/> points at an included resource with a local patient reference becomes an indirect sample.
        /// </summary>
        public void AddIndirect(JsonDocument bundle, string referenceElement)
        {
            ArgumentNullException.ThrowIfNull(bundle);
            var includedHome = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var included in FhirBundle.Includes(bundle))
            {
                var key = FhirBundle.Key(included);
                var home = CompartmentRules.GetHomePatientId(included);
                if (key != null && home != null)
                {
                    includedHome[key] = home;
                }
            }

            foreach (var match in FhirBundle.Matches(bundle))
            {
                var key = FhirBundle.Key(match);
                if (key == null || !match.TryGetProperty(referenceElement, out var reference))
                {
                    continue;
                }

                foreach (var element in reference.ValueKind == JsonValueKind.Array ? reference.EnumerateArray().ToArray() : new[] { reference })
                {
                    var via = FhirBundle.GetString(element, "reference");
                    if (via != null && includedHome.TryGetValue(via, out var patientId))
                    {
                        _indirect.TryAdd(key, new SampleIndirect { Type = FhirBundle.GetString(match, "resourceType"), Id = FhirBundle.GetString(match, "id"), Via = via, PatientId = patientId });
                        break;
                    }
                }
            }
        }

        /// <summary>
        /// Records a replicated reference-type resource (Practitioner, Organization, Location) with a searchable name.
        /// </summary>
        public void AddReferenceType(JsonElement resource)
        {
            var key = FhirBundle.Key(resource);
            if (key == null)
            {
                return;
            }

            string name = FhirBundle.GetString(resource, "name");
            if (name == null && resource.TryGetProperty("name", out var names) && names.ValueKind == JsonValueKind.Array)
            {
                name = names.EnumerateArray().Select(n => FhirBundle.GetString(n, "family")).FirstOrDefault(f => !string.IsNullOrEmpty(f));
            }

            _referenceTypes.TryAdd(key, new SampleResourceRef { Type = FhirBundle.GetString(resource, "resourceType"), Id = FhirBundle.GetString(resource, "id"), Name = name });
        }

        public CrossPatientSamples Build()
        {
            return new CrossPatientSamples
            {
                SecondaryPatients = _secondary.Values.OrderBy(s => s.Id, StringComparer.Ordinal).ToList(),
                Households = _households.Values.Where(h => h.MemberIds.Count > 0).OrderBy(h => h.SubscriberId, StringComparer.Ordinal).ToList(),
                Groups = _groups.Values.OrderBy(g => g.Id, StringComparer.Ordinal).ToList(),
                Appointments = _appointments.Values.Where(a => a.ParticipantIds.Count > 1).OrderBy(a => a.Id, StringComparer.Ordinal).ToList(),
                Links = _links.Values.OrderBy(l => l.PatientId, StringComparer.Ordinal).ThenBy(l => l.OtherId, StringComparer.Ordinal).ToList(),
                Unanchored = _unanchored.Values.OrderBy(r => r.Type, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal).ToList(),
                Indirect = _indirect.Values.OrderBy(r => r.Type, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal).ToList(),
                ReferenceTypes = _referenceTypes.Values.OrderBy(r => r.Type, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal).ToList(),
            };
        }

        public string Summary()
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"secondary patients: {_secondary.Count} ({_inboundSeen.Count} inbound refs), households: {_households.Values.Count(h => h.MemberIds.Count > 0)}, groups: {_groups.Count}, appointments: {_appointments.Count}, links: {_links.Count}, unanchored: {_unanchored.Count}, indirect: {_indirect.Count}, reference types: {_referenceTypes.Count}");
        }

        private static void AddDistinct(List<string> list, string value)
        {
            if (!list.Contains(value, StringComparer.Ordinal))
            {
                list.Add(value);
            }
        }

        private void AddInbound(string patientId, SampleInboundRef inbound)
        {
            if (!_inboundSeen.Add(string.Join('|', patientId, inbound.Type, inbound.Id, inbound.Param)))
            {
                return;
            }

            if (!_secondary.TryGetValue(patientId, out var secondary))
            {
                secondary = new SampleSecondaryPatient { Id = patientId };
                _secondary.Add(patientId, secondary);
            }

            secondary.Inbound.Add(inbound);
        }
    }
}
