// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

#pragma warning disable CA5394 // Random is used for reproducible sampling, not security.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Builds the shard-diff query corpus from samples. The corpus is deterministic for a seed, so both servers (and reruns) get
    /// the same queries.
    /// </summary>
    internal sealed class DiffCorpusBuilder
    {
        public const string PrimaryCompartment = "PrimaryCompartment";
        public const string SecondaryCompartment = "SecondaryCompartment";
        public const string ExternalReference = "ExternalReference";
        public const string Unanchored = "Unanchored";
        public const string Chained = "Chained";
        public const string ReverseChain = "ReverseChain";
        public const string Include = "Include";
        public const string Revinclude = "Revinclude";
        public const string GroupMember = "GroupMember";
        public const string ReferenceType = "ReferenceType";
        public const string SortPaging = "SortPaging";
        public const string Totals = "Totals";
        public const string History = "History";
        public const string RulePlaced = "RulePlaced";
        public const string Postload = "Postload";

        private const string DefaultForeignBase = "https://other.example.org/fhir/";

        private readonly SampleSet _samples;
        private readonly int _perTemplate;
        private readonly int _shardCount;
        private readonly Random _random;
        private readonly List<DiffQuery> _queries = new();
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

        public DiffCorpusBuilder(SampleSet samples, int perTemplate, int seed, int shardCount = 10)
        {
            ArgumentNullException.ThrowIfNull(samples);
            ArgumentOutOfRangeException.ThrowIfLessThan(perTemplate, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(shardCount, 1);
            _samples = samples;
            _perTemplate = perTemplate;
            _shardCount = shardCount;
            _random = new Random(seed);
        }

        public static IReadOnlyList<string> Categories { get; } = new[]
        {
            PrimaryCompartment, SecondaryCompartment, ExternalReference, Unanchored, Chained, ReverseChain, Include, Revinclude,
            GroupMember, ReferenceType, SortPaging, Totals, History, RulePlaced, Postload,
        };

        public List<DiffQuery> Build()
        {
            var cross = _samples.CrossPatient ?? new CrossPatientSamples();
            var patients = _samples.Patients.Where(p => p.Id != null).ToList();
            var withObservations = patients.Where(p => p.Observations.Count > 0).ToList();
            var secondary = cross.SecondaryPatients.Where(s => s.Id != null && s.Inbound.Count > 0).ToList();

            foreach (var p in Pick(patients))
            {
                Add(PrimaryCompartment, "Compartment", $"Patient/{p.Id}/*?_count=100");
                Add(PrimaryCompartment, "Everything", $"Patient/{p.Id}/$everything?_count=100");
            }

            foreach (var p in Pick(withObservations))
            {
                var o = p.Observations[0];
                Add(PrimaryCompartment, "ObservationBySubject", $"Observation?subject=Patient/{p.Id}&_count=100");
                if (o.Code != null)
                {
                    Add(PrimaryCompartment, "CompartmentByCode", $"Patient/{p.Id}/Observation?code={Esc(o.Code)}&_count=100");
                }
            }

            foreach (var s in Pick(secondary))
            {
                Add(SecondaryCompartment, "Compartment", $"Patient/{s.Id}/*?_count=100");
                Add(SecondaryCompartment, "Everything", $"Patient/{s.Id}/$everything?_count=100");
            }

            var internalInbound = secondary.SelectMany(s => s.Inbound.Where(i => !i.External && i.Param != null).Select(i => (s.Id, Ref: i))).ToList();
            foreach (var group in internalInbound.GroupBy(x => $"{x.Ref.Type}.{x.Ref.Param}", StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                foreach (var (id, inbound) in Pick(group.ToList()))
                {
                    Add(SecondaryCompartment, $"InboundSearch.{group.Key}", $"{inbound.Type}?{inbound.Param}=Patient/{id}&_count=100");
                }
            }

            AddLinks(cross.Links);

            var externalInbound = secondary.SelectMany(s => s.Inbound.Where(i => i.External && i.Param != null).Select(i => (s.Id, Ref: i))).ToList();
            foreach (var (id, inbound) in Pick(externalInbound))
            {
                Add(ExternalReference, $"InboundSearch.{inbound.Type}.{inbound.Param}", $"{inbound.Type}?{inbound.Param}=Patient/{id}&_count=100");
                Add(ExternalReference, "Compartment", $"Patient/{id}/{inbound.Type}?_count=100");
                Add(ExternalReference, "Read", $"{inbound.Type}/{inbound.Id}", DiffKind.Read);
            }

            var unanchored = cross.Unanchored.Where(r => r.Type != null && r.Id != null).ToList();
            foreach (var r in Pick(unanchored))
            {
                Add(Unanchored, "Read", $"{r.Type}/{r.Id}", DiffKind.Read);
                Add(Unanchored, "SearchById", $"{r.Type}?_id={r.Id}");
            }

            foreach (var type in unanchored.Select(r => r.Type).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal))
            {
                Add(Unanchored, "MissingSubject", $"{type}?subject:missing=true&_count=100");
            }

            var indirect = cross.Indirect.Where(r => r.Via != null && r.Via.Contains('/', StringComparison.Ordinal)).ToList();
            foreach (var r in Pick(indirect))
            {
                var viaType = r.Via[..r.Via.IndexOf('/', StringComparison.Ordinal)];
                var element = viaType.ToLowerInvariant();
                Add(Chained, $"ByIntermediate.{viaType}", $"{r.Type}?{element}={r.Via}&_count=100");
                if (r.PatientId != null)
                {
                    Add(Chained, $"ChainToPatient.{viaType}", $"{r.Type}?{element}.subject=Patient/{r.PatientId}&_count=100", chain: true);
                }

                Add(Revinclude, $"RevincludeFrom.{viaType}", $"{viaType}?_id={r.Via[(viaType.Length + 1)..]}&_revinclude={r.Type}:{element}");
            }

            foreach (var p in Pick(patients.Where(p => p.Identifiers.Count > 0).ToList()))
            {
                Add(Chained, "SubjectIdentifier", $"Observation?subject:Patient.identifier={Esc(p.Identifiers[0])}&_count=100", chain: true);
            }

            foreach (var p in Pick(withObservations.Where(p => p.Observations[0].Code != null).ToList()))
            {
                Add(ReverseChain, "HasObservationCode", $"Patient?_id={p.Id}&_has:Observation:subject:code={Esc(p.Observations[0].Code)}", chain: true);
            }

            foreach (var h in Pick(cross.Households.Where(h => h.SubscriberId != null).ToList()))
            {
                if (h.CoverageIds.Count > 0)
                {
                    Add(ReverseChain, "HasCoverageSubscriber", $"Patient?_has:Coverage:subscriber:_id={h.CoverageIds[0]}", chain: true);
                }

                Add(Include, "CoverageIncludeBeneficiary", $"Coverage?subscriber=Patient/{h.SubscriberId}&_include=Coverage:beneficiary&_include=Coverage:subscriber");
                Add(Revinclude, "PatientRevincludeCoverage", $"Patient?_id={h.SubscriberId}&_revinclude=Coverage:subscriber&_revinclude=Coverage:beneficiary");
            }

            var groups = cross.Groups.Where(g => g.Id != null).ToList();
            foreach (var g in Pick(groups))
            {
                Add(ReverseChain, "HasGroupMember", $"Patient?_has:Group:member:_id={g.Id}&_count=100", chain: true);
                Add(Include, "GroupIncludeMember", $"Group?_id={g.Id}&_include=Group:member");
                Add(GroupMember, "Read", $"Group/{g.Id}", DiffKind.Read);
                foreach (var member in PickFew(g.MemberIds, 2))
                {
                    Add(GroupMember, "ByMember", $"Group?member=Patient/{member}");
                    Add(Revinclude, "PatientRevincludeGroup", $"Patient?_id={member}&_revinclude=Group:member");
                }
            }

            foreach (var a in Pick(cross.Appointments.Where(a => a.Id != null).ToList()))
            {
                Add(Include, "AppointmentIncludeActor", $"Appointment?_id={a.Id}&_include=Appointment:actor");
            }

            foreach (var p in Pick(withObservations))
            {
                Add(Include, "ObservationIncludeSubject", $"Observation?subject=Patient/{p.Id}&_include=Observation:subject&_include=Observation:performer&_count=100");
                Add(Revinclude, "PatientRevincludeObservation", $"Patient?_id={p.Id}&_revinclude=Observation:subject&_count=100");
            }

            foreach (var (id, inbound) in Pick(internalInbound.Where(x => x.Ref.Type == "Observation" && x.Ref.Param == "performer").ToList()))
            {
                Add(Revinclude, "PatientRevincludeObservationPerformer", $"Patient?_id={id}&_revinclude=Observation:performer");
            }

            foreach (var r in Pick(cross.ReferenceTypes.Where(r => r.Type != null && r.Id != null).ToList()))
            {
                Add(ReferenceType, $"Read.{r.Type}", $"{r.Type}/{r.Id}", DiffKind.Read);
                if (!string.IsNullOrEmpty(r.Name))
                {
                    Add(ReferenceType, $"ByName.{r.Type}", $"{r.Type}?name={Esc(r.Name)}&_count=100");
                }

                if (r.Type == "Practitioner")
                {
                    Add(ReferenceType, "ObservationByPractitioner", $"Observation?performer=Practitioner/{r.Id}&_count=100");
                }
            }

            Add(SortPaging, "PatientByBirthdate", "Patient?_sort=birthdate&_count=50");
            Add(SortPaging, "PatientByFamily", "Patient?_sort=family&_count=50");
            foreach (var code in PickFew(withObservations.Select(p => p.Observations[0].Code).Where(c => c != null).Distinct(StringComparer.Ordinal).ToList(), 2))
            {
                Add(SortPaging, "ObservationByCodeDateDesc", $"Observation?code={Esc(code)}&_sort=-date&_count=50");
                Add(SortPaging, "ObservationByCodeUnsorted", $"Observation?code={Esc(code)}&_count=50");
            }

            foreach (var type in new[] { "Patient", "Observation", "Coverage", "Group", "Appointment", "Encounter" })
            {
                Add(Totals, $"SummaryCount.{type}", $"{type}?_summary=count", DiffKind.Count);
                Add(Totals, $"TotalAccurate.{type}", $"{type}?_total=accurate&_count=1", DiffKind.Count);
            }

            foreach (var p in Pick(withObservations))
            {
                Add(Totals, "TotalAccurateBySubject", $"Observation?subject=Patient/{p.Id}&_total=accurate&_count=1", DiffKind.Count);
            }

            foreach (var s in Pick(secondary))
            {
                Add(Totals, "SecondaryCompartmentCount", $"Patient/{s.Id}/*?_summary=count", DiffKind.Count);
            }

            foreach (var p in Pick(withObservations))
            {
                Add(History, "Patient", $"Patient/{p.Id}/_history", DiffKind.History);
                Add(History, "Observation", $"Observation/{p.Observations[0].Id}/_history", DiffKind.History);
            }

            foreach (var h in Pick(cross.Households.Where(h => h.CoverageIds.Count > 0).ToList()))
            {
                Add(History, "Coverage", $"Coverage/{h.CoverageIds[0]}/_history", DiffKind.History);
            }

            AddRulePlaced(cross.RulePlaced);
            AddPostload(cross.Postload);
            return _queries;
        }

        private static string Esc(string value) => Uri.EscapeDataString(value);

        /// <summary>
        /// Adds Patient.link queries for targets on a different shard from the linking Patient (whose compartment pointer the core
        /// writes for the target): <c>Patient?link=Patient/B</c> and <c>Patient/B/Patient</c>, for local and foreign-URL targets.
        /// Foreign targets also search by the reference as written. Same-shard links are used only when no cross-shard link exists.
        /// </summary>
        private void AddLinks(IReadOnlyList<SamplePatientLink> links)
        {
            var valid = links.Where(l => l.PatientId != null && l.OtherId != null).ToList();
            foreach (var external in new[] { false, true })
            {
                var kind = valid.Where(l => l.External == external).ToList();
                var crossShard = kind.Where(l => ShardPlacement.GetShard(l.PatientId, _shardCount) != ShardPlacement.GetShard(l.OtherId, _shardCount)).ToList();
                var (category, suffix) = (external ? ExternalReference : SecondaryCompartment, crossShard.Count > 0 ? "CrossShard" : "SameShard");
                foreach (var link in Pick(crossShard.Count > 0 ? crossShard : kind))
                {
                    Add(category, $"PatientByLink.{suffix}", $"Patient?link=Patient/{link.OtherId}");
                    Add(category, $"LinkCompartment.{suffix}", $"Patient/{link.OtherId}/Patient");
                    if (external && !string.IsNullOrEmpty(link.Reference))
                    {
                        Add(category, $"PatientByLinkUrl.{suffix}", $"Patient?link={Esc(link.Reference)}");
                    }
                }
            }
        }

        /// <summary>
        /// Adds checks for resources placed by a type rule with a locator (Device by <c>patient</c>, Linkage by <c>source</c>), a few
        /// entries per (type, case): read by id, search by <c>_id</c> (found through the locator), and, for every patient on the entry
        /// and every search parameter in <see cref="SampleRulePlaced.SearchParams"/>, a search by the relative reference and by the
        /// foreign reference. A relative <c>Patient/X</c> search matches internal and external references, so it must find the
        /// resource for every patient; the foreign form must find it only when the patient's reference is external (for a local
        ///         patient it is an agreement check). These resources are not Patient compartment members; <c>Patient/X/Device</c> is an
                /// agreement check only (Linkage is not in the Patient compartment definition, so it has no compartment query).
        /// </summary>
        private void AddRulePlaced(IReadOnlyList<SampleRulePlaced> entries)
        {
            var valid = entries.Where(e => e?.Type != null && e.Id != null).ToList();
            string foreignBase = valid.SelectMany(e => e.Patients ?? new())
                .Where(p => p?.External == true && p.Reference != null && p.PatientId != null && p.Reference.EndsWith("Patient/" + p.PatientId, StringComparison.Ordinal))
                .Select(p => p.Reference[..^("Patient/" + p.PatientId).Length])
                .FirstOrDefault() ?? DefaultForeignBase;

            foreach (var group in valid.GroupBy(e => (e.Type, Case: e.Case ?? "unknown")).OrderBy(g => g.Key.Type, StringComparer.Ordinal).ThenBy(g => g.Key.Case, StringComparer.Ordinal))
            {
                string prefix = $"{group.Key.Type}.{group.Key.Case}";
                foreach (var e in Pick(group.ToList()))
                {
                    var key = $"{e.Type}/{e.Id}";
                    Add(RulePlaced, $"{prefix}.Read", key, DiffKind.Read);
                    Add(RulePlaced, $"{prefix}.ById", $"{e.Type}?_id={Esc(e.Id)}", expectMatch: key);
                    foreach (var p in (e.Patients ?? new()).Where(p => p?.PatientId != null))
                    {
                        string foreign = p.External && p.Reference != null ? p.Reference : $"{foreignBase}Patient/{p.PatientId}";
                        foreach (var param in e.SearchParams ?? new())
                        {
                            Add(RulePlaced, $"{prefix}.{param}.Relative", $"{e.Type}?{param}=Patient/{Esc(p.PatientId)}&_id={Esc(e.Id)}", expectMatch: key);
                            Add(RulePlaced, $"{prefix}.{param}.Foreign", $"{e.Type}?{param}={Esc(foreign)}&_id={Esc(e.Id)}", expectMatch: p.External ? key : null);
                        }

                        if (string.Equals(e.Type, "Device", StringComparison.Ordinal))
                        {
                            Add(RulePlaced, $"{prefix}.Compartment", $"Patient/{Esc(p.PatientId)}/Device?_count=100");
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Deleted Patients must read as 410 and leave no stale pointer behind; a resource whose subject moved must be found
        /// under its new subject, by search and in the new subject's compartment.
        /// </summary>
        private void AddPostload(SamplePostload postload)
        {
            if (postload == null)
            {
                return;
            }

            foreach (var id in Pick(postload.DeletedPatientIds.Where(id => id != null).ToList()))
            {
                Add(Postload, "DeletedRead", $"Patient/{id}", DiffKind.Read, expectStatus: 410);
                Add(Postload, "DeletedSearchById", $"Patient?_id={id}");
                Add(Postload, "DeletedObservationsBySubject", $"Observation?subject=Patient/{id}&_count=100");
                Add(Postload, "DeletedCoverageByBeneficiary", $"Coverage?beneficiary=Patient/{id}");
                Add(Postload, "DeletedGroupMember", $"Group?member=Patient/{id}");
            }

            foreach (var r in Pick(postload.UpdatedResources.Where(r => r.Type != null && r.Id != null && r.SubjectPatientId != null).ToList()))
            {
                var key = $"{r.Type}/{r.Id}";
                var subject = r.SubjectPatientId;
                Add(Postload, "UpdatedRead", key, DiffKind.Read);
                Add(Postload, "UpdatedBySubject", $"{r.Type}?subject=Patient/{subject}&_id={r.Id}", expectMatch: key);
                Add(Postload, "UpdatedInCompartment", $"Patient/{subject}/{r.Type}?_id={r.Id}", expectMatch: key);
                Add(Postload, "UpdatedAllForSubject", $"{r.Type}?subject=Patient/{subject}&_count=100");
                Add(Postload, "UpdatedIncludeSubject", $"{r.Type}?_id={r.Id}&_include={r.Type}:subject");
                Add(Postload, "UpdatedHistory", $"{key}/_history", DiffKind.History);
            }
        }

        private void Add(string category, string name, string query, DiffKind kind = DiffKind.Search, bool chain = false, int? expectStatus = null, string expectMatch = null)
        {
            if (_seen.Add(query))
            {
                _queries.Add(new DiffQuery { Category = category, Name = name, Query = query, Kind = kind, Chain = chain, ExpectStatus = expectStatus, ExpectMatch = expectMatch });
            }
        }

        private List<T> Pick<T>(IReadOnlyList<T> items) => PickFew(items, _perTemplate);

        private List<T> PickFew<T>(IReadOnlyList<T> items, int count)
        {
            // A partial Fisher-Yates shuffle over indexes keeps the choice deterministic for the seed.
            var indexes = Enumerable.Range(0, items.Count).ToArray();
            int take = Math.Min(count, indexes.Length);
            for (int i = 0; i < take; i++)
            {
                int j = _random.Next(i, indexes.Length);
                (indexes[i], indexes[j]) = (indexes[j], indexes[i]);
            }

            return indexes.Take(take).Select(i => items[i]).ToList();
        }
    }
}
