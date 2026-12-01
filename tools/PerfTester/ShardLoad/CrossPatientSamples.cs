// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Resources that reference more than one patient, or no patient at all. Read from cross-patient-samples.json and
    /// placement-report.json (produced by the data generator), or derived from a server by shard-sample. Every section is optional.
    /// </summary>
    internal sealed class CrossPatientSamples
    {
        /// <summary>Gets or sets patients referenced by resources whose home is another patient.</summary>
        public List<SampleSecondaryPatient> SecondaryPatients { get; set; } = new();

        public List<SampleHousehold> Households { get; set; } = new();

        public List<SampleGroup> Groups { get; set; } = new();

        public List<SampleAppointment> Appointments { get; set; } = new();

        public List<SamplePatientLink> Links { get; set; } = new();

        /// <summary>Gets or sets resources with no patient reference, which are placed by hashing the resource.</summary>
        public List<SampleResourceRef> Unanchored { get; set; } = new();

        /// <summary>Gets or sets resources reachable from a patient only through a chain, such as Observation -> Specimen -> Patient.</summary>
        public List<SampleIndirect> Indirect { get; set; } = new();

        /// <summary>Gets or sets replicated reference-type resources (Practitioner, Organization, Location, ...).</summary>
        public List<SampleResourceRef> ReferenceTypes { get; set; } = new();

        /// <summary>Gets or sets resources placed by a type rule with a locator (Device by patient, Linkage by source).</summary>
        public List<SampleRulePlaced> RulePlaced { get; set; } = new();

        /// <summary>Gets or sets changes applied after the load; present only in the data generator's post-postload reports.</summary>
        public SamplePostload Postload { get; set; }

        public bool IsEmpty =>
            SecondaryPatients.Count == 0 && Households.Count == 0 && Groups.Count == 0 && Appointments.Count == 0
            && Links.Count == 0 && Unanchored.Count == 0 && Indirect.Count == 0 && ReferenceTypes.Count == 0
                        && RulePlaced.Count == 0 && (Postload == null || (Postload.DeletedPatientIds.Count == 0 && Postload.UpdatedResources.Count == 0));

        /// <summary>
        /// Appends the other set's entries, skipping ones already present (by id, or by patient id for secondary patients,
        /// whose inbound lists are merged).
        /// </summary>
        public void Merge(CrossPatientSamples other)
        {
            if (other == null)
            {
                return;
            }

            var secondary = SecondaryPatients.Where(s => s.Id != null).ToDictionary(s => s.Id, StringComparer.Ordinal);
            foreach (var patient in other.SecondaryPatients ?? new())
            {
                if (patient?.Id == null)
                {
                    continue;
                }

                if (!secondary.TryGetValue(patient.Id, out var existing))
                {
                    existing = new SampleSecondaryPatient { Id = patient.Id };
                    secondary.Add(patient.Id, existing);
                    SecondaryPatients.Add(existing);
                }

                foreach (var inbound in patient.Inbound ?? new())
                {
                    if (inbound != null && !existing.Inbound.Any(i => i.Type == inbound.Type && i.Id == inbound.Id && i.Param == inbound.Param))
                    {
                        existing.Inbound.Add(inbound);
                    }
                }
            }

            AddNew(Households, other.Households, h => h.SubscriberId);
            AddNew(Groups, other.Groups, g => g.Id);
            AddNew(Appointments, other.Appointments, a => a.Id);
            AddNew(Links, other.Links, l => l.PatientId + "|" + (l.External ? l.Reference ?? "ext:" + l.OtherId : l.OtherId));
            AddNew(Unanchored, other.Unanchored, r => r.Type + "/" + r.Id);
            AddNew(Indirect, other.Indirect, r => r.Type + "/" + r.Id);
            AddNew(ReferenceTypes, other.ReferenceTypes, r => r.Type + "/" + r.Id);
            AddNew(RulePlaced, other.RulePlaced, r => r.Type + "/" + r.Id);

            if (other.Postload != null)
            {
                Postload ??= new SamplePostload();
                AddNew(Postload.DeletedPatientIds, other.Postload.DeletedPatientIds, id => id);
                AddNew(Postload.UpdatedResources, other.Postload.UpdatedResources, r => r.Type + "/" + r.Id);
            }
        }

        private static void AddNew<T>(List<T> target, List<T> source, Func<T, string> key)
            where T : class
        {
            if (source == null)
            {
                return;
            }

            var seen = new HashSet<string>(target.Select(key), StringComparer.Ordinal);
            foreach (var item in source)
            {
                if (item != null && seen.Add(key(item)))
                {
                    target.Add(item);
                }
            }
        }
    }
}
