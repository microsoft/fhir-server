// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Json;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Scaling;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

// Seeded System.Random is intentional: enrichment must be reproducible, and the values are synthetic test data.
#pragma warning disable CA5394

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Enrichment
{
    /// <summary>Settings for <see cref="CrossPatientEnricher"/>.</summary>
    internal sealed class EnrichmentOptions
    {
        public int ShardCount { get; init; } = 10;

        /// <summary>Gets the number of copies the data will be scaled into; cohort Groups that span copies draw members from all of them.</summary>
        public int Copies { get; init; } = 1;

        /// <summary>Gets the target server's base URL; needed for the "absolute URL of this server" messy case.</summary>
        public string ServerBaseUrl { get; init; }
    }

    /// <summary>A family-coverage household: the subscriber and every member (including the subscriber).</summary>
    internal sealed class Household
    {
        public string SubscriberId { get; init; }

        public List<string> MemberIds { get; } = [];

        public bool SameShard { get; init; }
    }

    /// <summary>
    /// Adds cross-patient structure to a one-file-per-type seed (such as normalized Synthea output, which has no references
    /// between patients), and optionally "messy" ungrouped-customer cases. Seed files are copied (rewritten line by line
    /// where needed); new resources go to <c>{Type}-xpat.ndjson</c> and <c>{Type}-messy.ndjson</c>. Cohort Groups that span
    /// copies go to <c>Group-xpat-copy0.ndjson</c>, which scaling emits for copy 0 only.
    /// Post-load REST work (updates, deletes, transaction bundles) goes to <c>_postload/</c>; counts go to
    /// <c>_enrichment/summary.json</c>.
    /// </summary>
    internal sealed class CrossPatientEnricher
    {
        public const string PostloadFolder = "_postload";
        public const string EnrichmentFolder = "_enrichment";
        public const string SummaryFile = "_enrichment/summary.json";
        public const string TransactionIdentifierSystem = "urn:fhir-server:patient-sharding-spike:txn";

        private static readonly HashSet<string> RewrittenTypes = new(StringComparer.Ordinal)
        {
            "Patient", "Observation", "DocumentReference", "DiagnosticReport", "Claim", "ExplanationOfBenefit",
        };

        private static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private readonly IFileStore _input;
        private readonly IFileStore _output;
        private readonly EnrichmentProfile _profile;
        private readonly EnrichmentOptions _options;
        private readonly TextWriter _log;
        private readonly Random _rng;
        private readonly string _serverBaseUrl;
        private readonly List<string> _patients = [];
        private List<string> _secondaryPool;
        private readonly Dictionary<string, (string System, string Value)> _identifiers = new(StringComparer.Ordinal);
        private readonly List<string> _encounters = [];
        private readonly List<string> _practitioners = [];
        private readonly List<string> _organizations = [];
        private readonly List<string> _locations = [];
        private readonly List<Household> _households = [];
        private readonly Dictionary<string, Household> _householdOf = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _links = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, long> _counts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Stream> _outputs = new(StringComparer.Ordinal);
        private readonly List<(string Line, string PatientId)> _updateSamples = [];
        private long _eligibleForUpdate;
        private int _sequence;

        public CrossPatientEnricher(IFileStore input, IFileStore output, EnrichmentProfile profile, EnrichmentOptions options, TextWriter log)
        {
            _input = input ?? throw new ArgumentNullException(nameof(input));
            _output = output ?? throw new ArgumentNullException(nameof(output));
            _profile = profile ?? throw new ArgumentNullException(nameof(profile));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _log = log ?? TextWriter.Null;
            ArgumentOutOfRangeException.ThrowIfLessThan(options.ShardCount, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(options.Copies, 1);
            _rng = new Random(profile.Seed);
            _serverBaseUrl = ResourcePlacer.NormalizeBaseUrl(options.ServerBaseUrl);
        }

        /// <summary>Gets the households that were planned (available after <see cref="RunAsync"/>).</summary>
        public IReadOnlyList<Household> Households => _households;

        /// <summary>Gets the patients that can be drawn as another patient's partner or as a Group member.</summary>
        public IReadOnlyList<string> SecondaryPool => _secondaryPool;

        /// <summary>Gets the per-case counts (available after <see cref="RunAsync"/>).</summary>
        public IReadOnlyDictionary<string, long> Counts => _counts;

        /// <summary>Gets the resource type from a per-type file name such as <c>Observation.ndjson</c> or <c>Group-xpat-copy0.ndjson</c>.</summary>
        public static string TypeFromFileName(string name)
        {
            string file = name[(name.LastIndexOf("/", StringComparison.Ordinal) + 1)..];
            int end = file.IndexOfAny(['.', '-']);
            return end < 0 ? file : file[..end];
        }

        /// <summary>Moves <paramref name="names"/> right after the resource header (type, id, meta, text, contained).</summary>
        public static void MoveAfterHeader(JsonObject resource, params string[] names)
        {
            List<KeyValuePair<string, JsonNode>> properties = resource.ToList();
            resource.Clear();
            string[] header = ["resourceType", "id", "meta", "text", "contained"];
            foreach (KeyValuePair<string, JsonNode> property in properties.Where(p => header.Contains(p.Key)))
            {
                resource[property.Key] = property.Value;
            }

            foreach (string name in names)
            {
                foreach (KeyValuePair<string, JsonNode> property in properties.Where(p => p.Key == name))
                {
                    resource[property.Key] = property.Value;
                }
            }

            foreach (KeyValuePair<string, JsonNode> property in properties.Where(p => !header.Contains(p.Key) && !names.Contains(p.Key)))
            {
                resource[property.Key] = property.Value;
            }
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            var files = new List<StoredFile>();
            await foreach (StoredFile file in _input.ListAsync(string.Empty, cancellationToken))
            {
                if (file.Name.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase) && !file.Name.Split('/').Any(p => p.StartsWith('_', StringComparison.Ordinal)))
                {
                    files.Add(file);
                }
            }

            files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            if (files.Count == 0)
            {
                throw new InvalidOperationException("No .ndjson input files found.");
            }

            await ScanSeedAsync(files, cancellationToken);
            if (_patients.Count < 2)
            {
                throw new InvalidOperationException("The seed needs at least two Patients.");
            }

            _log.WriteLine($"Seed: {_patients.Count:N0} patients, {_encounters.Count:N0} encounters. Profile '{_profile.Name}', {_options.ShardCount} shards, {_options.Copies} copies.");
            if (_profile.Messy != null && _serverBaseUrl == null)
            {
                _log.WriteLine("No --server-base-url: the 'absolute URL of this server' case is skipped.");
            }

            PlanSecondaryPool();
            PlanHouseholds();
            PlanLinks();

            try
            {
                await WriteGeneratedAsync(cancellationToken);
                foreach (StoredFile file in files)
                {
                    await EnrichFileAsync(file, cancellationToken);
                }

                await WritePostloadAsync(cancellationToken);
                await WriteRulePlacedAsync(cancellationToken);
            }
            finally
            {
                foreach (Stream stream in _outputs.Values)
                {
                    await stream.DisposeAsync();
                }

                _outputs.Clear();
            }

            var summary = new JsonObject
            {
                ["profile"] = JsonSerializer.SerializeToNode(_profile, EnrichmentProfile.SerializerOptions),
                ["shardCount"] = _options.ShardCount,
                ["copies"] = _options.Copies,
                ["serverBaseUrl"] = _serverBaseUrl,
                ["seedPatients"] = _patients.Count,
                ["counts"] = new JsonObject(_counts.Select(c => KeyValuePair.Create(c.Key, (JsonNode)c.Value))),
            };
            await using (Stream stream = await _output.OpenWriteAsync(SummaryFile, cancellationToken))
            {
                await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(summary, EnrichmentProfile.SerializerOptions), cancellationToken);
            }

            foreach (KeyValuePair<string, long> count in _counts)
            {
                _log.WriteLine($"  {count.Key,-45} {count.Value,12:N0}");
            }
        }

        private static JsonObject Ref(string type, string id) => new() { ["reference"] = string.Concat(type, "/", id) };

        private static JsonObject Coding(string system, string code) => new() { ["coding"] = new JsonArray(new JsonObject { ["system"] = system, ["code"] = code }) };

        private static string LocalPatient(JsonNode reference) =>
            reference is JsonObject obj && obj["reference"] is JsonValue value && value.TryGetValue(out string text) && ResourcePlacer.TryGetLocalPatientId(text, out string id) ? id : null;

        private short ShardOf(string patientId) => PlacementHash.ShardForBucket(PlacementHash.BucketForPatient(patientId), _options.ShardCount);

        private bool Chance(double probability) => probability > 0 && _rng.NextDouble() < probability;

        private int Expected(double perPatient) => (int)Math.Round(perPatient * _patients.Count);

        private T Pick<T>(IReadOnlyList<T> items) => items[_rng.Next(items.Count)];

        private string NextId(string prefix) => string.Create(CultureInfo.InvariantCulture, $"{prefix}-{++_sequence}");

        private string NewUuid()
        {
            Span<byte> bytes = stackalloc byte[16];
            _rng.NextBytes(bytes);
            return new Guid(bytes).ToString("D");
        }

        private void Count(string name, long value = 1) => _counts[name] = _counts.GetValueOrDefault(name) + value;

        private async Task ScanSeedAsync(List<StoredFile> files, CancellationToken cancellationToken)
        {
            foreach (StoredFile file in files)
            {
                string type = TypeFromFileName(file.Name);
                if (type is not ("Patient" or "Encounter" or "Practitioner" or "Organization" or "Location"))
                {
                    continue;
                }

                await using Stream stream = await _input.OpenReadAsync(file.Name, cancellationToken);
                var reader = new NdjsonLineReader(stream);
                for (ReadOnlyMemory<byte> line = await reader.ReadLineAsync(cancellationToken); !line.IsEmpty; line = await reader.ReadLineAsync(cancellationToken))
                {
                    if (!JsonStringRewriter.TryGetTypeAndId(line.Span, out string resourceType, out string id))
                    {
                        continue;
                    }

                    switch (resourceType)
                    {
                        case "Patient":
                            _patients.Add(id);
                            using (JsonDocument document = JsonDocument.Parse(line))
                            {
                                if (document.RootElement.TryGetProperty("identifier", out JsonElement identifiers) && identifiers.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (JsonElement identifier in identifiers.EnumerateArray())
                                    {
                                        if (identifier.TryGetProperty("system", out JsonElement system) && identifier.TryGetProperty("value", out JsonElement value))
                                        {
                                            _identifiers[id] = (system.GetString(), value.GetString());
                                            break;
                                        }
                                    }
                                }
                            }

                            break;
                        case "Encounter":
                            _encounters.Add(id);
                            break;
                        case "Practitioner":
                            _practitioners.Add(id);
                            break;
                        case "Organization":
                            _organizations.Add(id);
                            break;
                        case "Location":
                            _locations.Add(id);
                            break;
                    }
                }
            }

            _patients.Sort(StringComparer.Ordinal);
            _encounters.Sort(StringComparer.Ordinal);
            _practitioners.Sort(StringComparer.Ordinal);
            _organizations.Sort(StringComparer.Ordinal);
            _locations.Sort(StringComparer.Ordinal);
        }

        /// <summary>
        /// Groups patients into households. Most households take each dependent from a shard other than the subscriber's,
        /// so their Coverage and Claims cross shards; <see cref="HouseholdProfile.SameShardRate"/> of them stay on one shard
        /// as a control (true for copy 0; scaled copies get new ids and hash independently).
        /// </summary>
        private void PlanHouseholds()
        {
            HouseholdProfile profile = _profile.Households;
            if (profile == null || profile.PatientRate <= 0)
            {
                return;
            }

            List<string> chosen = _patients.OrderBy(_ => _rng.Next()).Take((int)Math.Round(profile.PatientRate * _patients.Count)).ToList();
            var pools = chosen.GroupBy(ShardOf).ToDictionary(g => g.Key, g => new Queue<string>(g));

            string Take(short shard)
            {
                Queue<string> queue = pools[shard];
                string id = queue.Dequeue();
                if (queue.Count == 0)
                {
                    pools.Remove(shard);
                }

                return id;
            }

            while (pools.Count > 0)
            {
                short headShard = Pick(pools.Keys.ToList());
                bool sameShard = _options.ShardCount == 1 || Chance(profile.SameShardRate);
                var household = new Household { SubscriberId = Take(headShard), SameShard = sameShard };
                household.MemberIds.Add(household.SubscriberId);
                int size = _rng.Next(profile.MinSize, profile.MaxSize + 1);
                while (household.MemberIds.Count < size)
                {
                    List<short> candidates = pools.Keys.Where(s => sameShard ? s == headShard : s != headShard).ToList();
                    if (candidates.Count == 0)
                    {
                        break;
                    }

                    household.MemberIds.Add(Take(Pick(candidates)));
                }

                if (household.MemberIds.Count < 2)
                {
                    continue;
                }

                _households.Add(household);
                foreach (string member in household.MemberIds)
                {
                    _householdOf[member] = household;
                }

                Count(sameShard ? "stress.households.sameShard" : "stress.households.crossShard");
                Count("stress.households.members", household.MemberIds.Count);
            }
        }

        /// <summary>Pairs patients through <c>Patient.link</c> (mostly a subscriber and a dependent, like a mother and newborn).</summary>
        private void PlanLinks()
        {
            int pairs = (int)Math.Round(_profile.PatientLinkRate * _patients.Count / 2);
            var seen = new HashSet<(string, string)>();
            for (int attempt = 0; seen.Count < pairs && attempt < pairs * 10; attempt++)
            {
                string a;
                string b;
                if (_households.Count > 0 && Chance(0.7))
                {
                    Household household = Pick(_households);
                    a = household.SubscriberId;
                    b = household.MemberIds[_rng.Next(1, household.MemberIds.Count)];
                }
                else
                {
                    a = Pick(_patients);
                    b = Pick(_patients);
                }

                if (a == b || !seen.Add(string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a)))
                {
                    continue;
                }

                AddLink(a, b);
                AddLink(b, a);
                Count("stress.patientLinkPairs");
            }

            void AddLink(string from, string to)
            {
                if (!_links.TryGetValue(from, out List<string> list))
                {
                    _links[from] = list = [];
                }

                list.Add(to);
            }
        }

        /// <summary>Another patient for a multi-patient resource: often a household member, otherwise anyone in the secondary pool (usually on another shard).</summary>
        private string Partner(string patientId)
        {
            if (_householdOf.TryGetValue(patientId, out Household household) && Chance(0.5))
            {
                List<string> others = household.MemberIds.Where(m => m != patientId).ToList();
                return Pick(others);
            }

            if (_secondaryPool.Count == 1 && _secondaryPool[0] == patientId)
            {
                return Pick(_patients.Where(p => p != patientId).ToList());
            }

            string other;
            do
            {
                other = Pick(_secondaryPool);
            }
            while (other == patientId);
            return other;
        }

        /// <summary>
        /// Chooses the patients that can be another patient's partner or a Group member. With a fraction below 1 a separate
        /// random stream is used, so the stress profiles' output does not change.
        /// </summary>
        private void PlanSecondaryPool()
        {
            double fraction = _profile.SecondaryPoolFraction;
            if (fraction >= 1)
            {
                _secondaryPool = _patients;
                return;
            }

            var rng = new Random(_profile.Seed + 1);
            _secondaryPool = _patients.OrderBy(_ => rng.Next()).Take(Math.Max(1, (int)Math.Round(fraction * _patients.Count))).ToList();
            Count("stress.secondaryPool", _secondaryPool.Count);
        }

        private async Task WriteAsync(string file, JsonNode resource, CancellationToken cancellationToken)
        {
            if (!_outputs.TryGetValue(file, out Stream stream))
            {
                stream = await _output.OpenWriteAsync(file, cancellationToken);
                _outputs[file] = stream;
            }

            await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(resource, WriteOptions), cancellationToken);
            stream.WriteByte((byte)'\n');
            Count(string.Concat("resources.", resource["resourceType"]!.GetValue<string>()));
        }

        private Task WriteNewAsync(JsonObject resource, bool messy, CancellationToken cancellationToken) =>
            WriteAsync(string.Concat(resource["resourceType"]!.GetValue<string>(), messy ? "-messy.ndjson" : "-xpat.ndjson"), resource, cancellationToken);

        private async Task WriteGeneratedAsync(CancellationToken cancellationToken)
        {
            await WriteCoveragesAsync(cancellationToken);
            await WriteRelatedPersonsAsync(cancellationToken);
            await WriteGroupsAsync(cancellationToken);
            await WriteAppointmentsAsync(cancellationToken);
            await WriteCareTeamsAsync(cancellationToken);
            await WriteCommunicationsAsync(cancellationToken);
            await WriteConsentsAndQuestionnaireResponsesAsync(cancellationToken);
            if (_profile.Messy != null)
            {
                await WriteMessyStandaloneAsync(_profile.Messy, cancellationToken);
            }
        }

        private async Task WriteCoveragesAsync(CancellationToken cancellationToken)
        {
            foreach (Household household in _households)
            {
                string subscriber = household.SubscriberId;
                foreach (string member in household.MemberIds)
                {
                    bool dependent = member != subscriber;
                    var coverage = new JsonObject
                    {
                        ["resourceType"] = "Coverage",
                        ["id"] = "xp-cov-" + member,
                        ["status"] = "active",
                    };

                    // Writing the subscriber first means document order disagrees with the priority (beneficiary wins).
                    bool secondaryFirst = dependent && Chance(_profile.SecondaryFirstRate);
                    if (secondaryFirst)
                    {
                        coverage["policyHolder"] = Ref("Patient", subscriber);
                        coverage["subscriber"] = Ref("Patient", subscriber);
                        Count("stress.coverage.secondaryFirst");
                    }

                    coverage["subscriberId"] = "SUB-" + subscriber;
                    coverage["beneficiary"] = Ref("Patient", member);
                    coverage["relationship"] = Coding("http://terminology.hl7.org/CodeSystem/subscriber-relationship", dependent ? (household.MemberIds.IndexOf(member) == 1 ? "spouse" : "child") : "self");
                    if (!secondaryFirst)
                    {
                        coverage["policyHolder"] = Ref("Patient", subscriber);
                        coverage["subscriber"] = Ref("Patient", subscriber);
                    }

                    coverage["payor"] = new JsonArray(_organizations.Count > 0 ? Ref("Organization", Pick(_organizations)) : new JsonObject { ["display"] = "Payer" });
                    await WriteNewAsync(coverage, false, cancellationToken);
                    Count(dependent ? "stress.coverage.dependent" : "stress.coverage.subscriber");
                }
            }
        }

        private async Task WriteRelatedPersonsAsync(CancellationToken cancellationToken)
        {
            for (int i = Expected(_profile.RelatedPersonsPerPatient); i > 0; i--)
            {
                await WriteNewAsync(
                    new JsonObject
                    {
                        ["resourceType"] = "RelatedPerson",
                        ["id"] = NextId("xp-rp"),
                        ["active"] = true,
                        ["patient"] = Ref("Patient", Pick(_patients)),
                        ["relationship"] = new JsonArray(Coding("http://terminology.hl7.org/CodeSystem/v3-RoleCode", "FAMMEMB")),
                        ["name"] = new JsonArray(new JsonObject { ["family"] = "Relative", ["given"] = new JsonArray("Family") }),
                    },
                    false,
                    cancellationToken);
            }
        }

        private async Task WriteGroupsAsync(CancellationToken cancellationToken)
        {
            foreach (GroupTier tier in _profile.Groups ?? [])
            {
                long population = (long)_secondaryPool.Count * (tier.SpanCopies ? _options.Copies : 1);
                int cap = Math.Max(2, (int)Math.Min(int.MaxValue, population * _profile.MaxGroupFraction));
                for (int g = 0; g < tier.Count; g++)
                {
                    int size = (int)Math.Min(population, Math.Min(cap, _rng.Next(tier.MinSize, tier.MaxSize + 1)));
                    var picked = new HashSet<long>();
                    var members = new JsonArray();
                    while (picked.Count < size)
                    {
                        long index = _rng.NextInt64(population);
                        if (picked.Add(index))
                        {
                            string id = IdScaler.ScaledId((int)(index / _secondaryPool.Count), _secondaryPool[(int)(index % _secondaryPool.Count)]);
                            members.Add(new JsonObject { ["entity"] = Ref("Patient", id) });
                        }
                    }

                    var group = new JsonObject
                    {
                        ["resourceType"] = "Group",
                        ["id"] = NextId("xp-grp-" + tier.Name),
                        ["type"] = "person",
                        ["actual"] = true,
                        ["name"] = string.Create(CultureInfo.InvariantCulture, $"Cohort {tier.Name} ({size} members)"),
                        ["quantity"] = size,
                        ["member"] = members,
                    };
                    await WriteAsync(tier.SpanCopies ? "Group-xpat-copy0.ndjson" : "Group-xpat.ndjson", group, cancellationToken);
                    Count("stress.groups." + tier.Name);
                    Count("stress.groupMembers", size);
                }
            }
        }

        private async Task WriteAppointmentsAsync(CancellationToken cancellationToken)
        {
            for (int i = Expected(_profile.AppointmentsPerPatient); i > 0; i--)
            {
                string first = Pick(_patients);
                var patients = new List<string> { first };
                int size = _rng.Next(_profile.AppointmentMinPatients, _profile.AppointmentMaxPatients + 1);
                for (int attempt = 0; patients.Count < size && attempt < size * 5; attempt++)
                {
                    string other = Partner(first);
                    if (!patients.Contains(other))
                    {
                        patients.Add(other);
                    }
                }

                string id = NextId("xp-appt");
                var participants = new JsonArray();
                foreach (string patient in patients)
                {
                    participants.Add(new JsonObject { ["actor"] = Ref("Patient", patient), ["status"] = "accepted" });
                }

                if (_practitioners.Count > 0)
                {
                    participants.Add(new JsonObject { ["actor"] = Ref("Practitioner", Pick(_practitioners)), ["status"] = "accepted" });
                }

                if (_locations.Count > 0)
                {
                    participants.Add(new JsonObject { ["actor"] = Ref("Location", Pick(_locations)), ["status"] = "accepted" });
                }

                await WriteNewAsync(
                    new JsonObject
                    {
                        ["resourceType"] = "Appointment",
                        ["id"] = id,
                        ["status"] = "booked",
                        ["description"] = "Family visit",
                        ["start"] = "2024-03-01T09:00:00Z",
                        ["end"] = "2024-03-01T09:30:00Z",
                        ["participant"] = participants,
                    },
                    false,
                    cancellationToken);
                Count("stress.appointmentPatients", patients.Count);

                foreach (string patient in patients)
                {
                    if (Chance(_profile.AppointmentResponseRate))
                    {
                        await WriteNewAsync(
                            new JsonObject
                            {
                                ["resourceType"] = "AppointmentResponse",
                                ["id"] = NextId("xp-apr"),
                                ["appointment"] = Ref("Appointment", id),
                                ["actor"] = Ref("Patient", patient),
                                ["participantStatus"] = "accepted",
                            },
                            false,
                            cancellationToken);
                    }
                }
            }
        }

        private async Task WriteCareTeamsAsync(CancellationToken cancellationToken)
        {
            for (int i = Expected(_profile.CareTeamsPerPatient); i > 0; i--)
            {
                string subject = Pick(_patients);
                var participants = new JsonArray();
                int others = _rng.Next(1, Math.Max(1, _profile.CareTeamMaxPatientMembers) + 1);
                var seen = new HashSet<string>(StringComparer.Ordinal) { subject };
                for (int attempt = 0; seen.Count <= others && attempt < others * 5; attempt++)
                {
                    string member = Partner(subject);
                    if (seen.Add(member))
                    {
                        participants.Add(new JsonObject { ["member"] = Ref("Patient", member) });
                    }
                }

                if (_practitioners.Count > 0)
                {
                    participants.Add(new JsonObject { ["member"] = Ref("Practitioner", Pick(_practitioners)) });
                }

                var careTeam = new JsonObject { ["resourceType"] = "CareTeam", ["id"] = NextId("xp-ct"), ["status"] = "active", ["name"] = "Family care team" };
                if (Chance(_profile.SecondaryFirstRate))
                {
                    careTeam["participant"] = participants;
                    careTeam["subject"] = Ref("Patient", subject);
                    Count("stress.careTeam.secondaryFirst");
                }
                else
                {
                    careTeam["subject"] = Ref("Patient", subject);
                    careTeam["participant"] = participants;
                }

                await WriteNewAsync(careTeam, false, cancellationToken);
            }
        }

        private async Task WriteCommunicationsAsync(CancellationToken cancellationToken)
        {
            for (int i = Expected(_profile.CommunicationsPerPatient); i > 0; i--)
            {
                string subject = Pick(_patients);
                string sender = Partner(subject);
                string recipient = Chance(0.5) ? subject : Partner(subject);
                var communication = new JsonObject { ["resourceType"] = "Communication", ["id"] = NextId("xp-comm"), ["status"] = "completed" };
                bool secondaryFirst = Chance(_profile.SecondaryFirstRate);
                if (secondaryFirst)
                {
                    communication["sender"] = Ref("Patient", sender);
                    communication["recipient"] = new JsonArray(Ref("Patient", recipient));
                    Count("stress.communication.secondaryFirst");
                }

                communication["subject"] = Ref("Patient", subject);
                if (!secondaryFirst)
                {
                    communication["sender"] = Ref("Patient", sender);
                    communication["recipient"] = new JsonArray(Ref("Patient", recipient));
                }

                communication["payload"] = new JsonArray(new JsonObject { ["contentString"] = "Message between family members" });
                await WriteNewAsync(communication, false, cancellationToken);
            }

            for (int i = Expected(_profile.CommunicationRequestsPerPatient); i > 0; i--)
            {
                string subject = Pick(_patients);
                var request = new JsonObject { ["resourceType"] = "CommunicationRequest", ["id"] = NextId("xp-cr"), ["status"] = "active" };
                bool secondaryFirst = Chance(_profile.SecondaryFirstRate);
                if (secondaryFirst)
                {
                    request["requester"] = Ref("Patient", Partner(subject));
                }

                request["subject"] = Ref("Patient", subject);
                if (!secondaryFirst)
                {
                    request["requester"] = Ref("Patient", Partner(subject));
                }

                request["recipient"] = new JsonArray(Ref("Patient", Partner(subject)));
                await WriteNewAsync(request, false, cancellationToken);
            }
        }

        private async Task WriteConsentsAndQuestionnaireResponsesAsync(CancellationToken cancellationToken)
        {
            for (int i = Expected(_profile.ConsentsPerPatient); i > 0; i--)
            {
                string patient = Pick(_patients);

                // Consent's only Patient compartment parameter is "patient": a Patient actor adds no compartment membership.
                await WriteNewAsync(
                    new JsonObject
                    {
                        ["resourceType"] = "Consent",
                        ["id"] = NextId("xp-cons"),
                        ["status"] = "active",
                        ["scope"] = Coding("http://terminology.hl7.org/CodeSystem/consentscope", "patient-privacy"),
                        ["category"] = new JsonArray(Coding("http://loinc.org", "59284-0")),
                        ["patient"] = Ref("Patient", patient),
                        ["policyRule"] = Coding("http://terminology.hl7.org/CodeSystem/v3-ActCode", "OPTIN"),
                        ["provision"] = new JsonObject
                        {
                            ["actor"] = new JsonArray(new JsonObject
                            {
                                ["role"] = Coding("http://terminology.hl7.org/CodeSystem/v3-RoleCode", "FAMMEMB"),
                                ["reference"] = Ref("Patient", Partner(patient)),
                            }),
                        },
                    },
                    false,
                    cancellationToken);
                Count("stress.consentActorNoCompartmentEffect");
            }

            for (int i = Expected(_profile.QuestionnaireResponsesPerPatient); i > 0; i--)
            {
                string subject = Pick(_patients);
                var response = new JsonObject { ["resourceType"] = "QuestionnaireResponse", ["id"] = NextId("xp-qr"), ["status"] = "completed" };
                bool secondaryFirst = Chance(_profile.SecondaryFirstRate);
                if (secondaryFirst)
                {
                    response["author"] = Ref("Patient", Partner(subject));
                }

                response["subject"] = Ref("Patient", subject);
                if (!secondaryFirst)
                {
                    response["author"] = Ref("Patient", Partner(subject));
                }

                response["authored"] = "2024-03-01T10:00:00Z";
                response["item"] = new JsonArray(new JsonObject
                {
                    ["linkId"] = "1",
                    ["text"] = "Completed by a family member",
                    ["answer"] = new JsonArray(new JsonObject { ["valueBoolean"] = true }),
                });
                await WriteNewAsync(response, false, cancellationToken);
            }
        }

        private async Task WriteMessyStandaloneAsync(MessyProfile messy, CancellationToken cancellationToken)
        {
            for (int i = Expected(messy.SpecimensWithoutSubjectPerPatient); i > 0; i--)
            {
                var specimen = new JsonObject
                {
                    ["resourceType"] = "Specimen",
                    ["id"] = NextId("mx-spec-ns"),
                    ["status"] = "available",
                    ["type"] = new JsonObject { ["text"] = "Unlabeled sample" },
                };
                if (_practitioners.Count > 0)
                {
                    specimen["collection"] = new JsonObject { ["collector"] = Ref("Practitioner", Pick(_practitioners)) };
                }

                await WriteNewAsync(specimen, true, cancellationToken);
                Count("messy.specimenWithoutSubject");
            }

            if (_encounters.Count > 0)
            {
                for (int i = Expected(messy.MediaEncounterOnlyPerPatient); i > 0; i--)
                {
                    await WriteNewAsync(
                        new JsonObject
                        {
                            ["resourceType"] = "Media",
                            ["id"] = NextId("mx-media"),
                            ["status"] = "completed",
                            ["encounter"] = Ref("Encounter", Pick(_encounters)),
                            ["content"] = new JsonObject { ["contentType"] = "text/plain", ["data"] = "c2FtcGxl" },
                        },
                        true,
                        cancellationToken);
                    Count("messy.mediaEncounterOnly");
                }
            }
        }

        private async Task EnrichFileAsync(StoredFile file, CancellationToken cancellationToken)
        {
            string type = TypeFromFileName(file.Name);
            if (!RewrittenTypes.Contains(type))
            {
                await using Stream source = await _input.OpenReadAsync(file.Name, cancellationToken);
                await using Stream target = await _output.OpenWriteAsync(file.Name, cancellationToken);
                await source.CopyToAsync(target, cancellationToken);
                return;
            }

            _log.WriteLine($"Enriching {file.Name} ({file.Length / 1e6:F0} MB)");
            await using Stream input = await _input.OpenReadAsync(file.Name, cancellationToken);
            await using Stream output = await _output.OpenWriteAsync(file.Name, cancellationToken);
            var reader = new NdjsonLineReader(input);
            for (ReadOnlyMemory<byte> line = await reader.ReadLineAsync(cancellationToken); !line.IsEmpty; line = await reader.ReadLineAsync(cancellationToken))
            {
                JsonObject resource = JsonNode.Parse(line.Span)!.AsObject();
                bool changed = type switch
                {
                    "Patient" => EnrichPatient(resource),
                    "Observation" => await EnrichObservationAsync(resource, cancellationToken),
                    "DocumentReference" => EnrichDocumentReference(resource),
                    "DiagnosticReport" => EnrichDiagnosticReport(resource),
                    "Claim" or "ExplanationOfBenefit" => EnrichClaim(resource),
                    _ => false,
                };

                await output.WriteAsync(changed ? JsonSerializer.SerializeToUtf8Bytes(resource, WriteOptions) : line, cancellationToken);
                output.WriteByte((byte)'\n');
            }
        }

        private bool EnrichPatient(JsonObject patient)
        {
            string id = patient["id"]!.GetValue<string>();
            if (!_links.TryGetValue(id, out List<string> others))
            {
                return false;
            }

            var links = new JsonArray();
            foreach (string other in others)
            {
                JsonObject target = Ref("Patient", other);
                if (_profile.Messy is MessyProfile messy)
                {
                    double draw = _rng.NextDouble();
                    if (draw < messy.ForeignLinkCollidingRate)
                    {
                        target = new JsonObject { ["reference"] = string.Concat(ResourcePlacer.NormalizeBaseUrl(messy.ForeignBaseUrl), "Patient/", other) };
                        Count("messy.foreignLinkCollidingId");
                    }
                    else if (draw < messy.ForeignLinkCollidingRate + messy.ForeignLinkNewIdRate)
                    {
                        JsonObject foreign = new() { ["reference"] = string.Concat(ResourcePlacer.NormalizeBaseUrl(messy.ForeignBaseUrl), "Patient/", NextId("ext-link")) };
                        links.Add(new JsonObject { ["other"] = foreign, ["type"] = "seealso" });
                        Count("messy.foreignLinkNewId");
                    }
                }

                links.Add(new JsonObject { ["other"] = target, ["type"] = "seealso" });
            }

            patient["link"] = links;
            return true;
        }

        private async Task<bool> EnrichObservationAsync(JsonObject observation, CancellationToken cancellationToken)
        {
            string id = observation["id"]!.GetValue<string>();
            string patient = LocalPatient(observation["subject"]);
            if (patient == null)
            {
                return false;
            }

            bool changed = false;
            if (_profile.Messy is MessyProfile messy)
            {
                double draw = _rng.NextDouble();
                double threshold = 0;
                if (draw < (threshold += messy.ObservationEncounterOnlyRate))
                {
                    if (observation["encounter"] != null)
                    {
                        observation.Remove("subject");
                        Count("messy.observationEncounterOnly");
                        return true;
                    }
                }
                else if (draw < (threshold += messy.ObservationViaSpecimenRate))
                {
                    string specimenId = NextId("mx-spec");
                    var specimen = new JsonObject
                    {
                        ["resourceType"] = "Specimen",
                        ["id"] = specimenId,
                        ["status"] = "available",
                        ["type"] = new JsonObject { ["text"] = "Blood" },
                        ["subject"] = Ref("Patient", patient),
                    };
                    await WriteNewAsync(specimen, true, cancellationToken);
                    observation.Remove("subject");
                    observation.Remove("encounter");
                    observation["specimen"] = Ref("Specimen", specimenId);
                    Count("messy.observationViaSpecimenOnly");
                    return true;
                }
                else if (draw < (threshold += messy.ServerBaseUrlRate))
                {
                    if (_serverBaseUrl != null)
                    {
                        observation["subject"] = new JsonObject { ["reference"] = string.Concat(_serverBaseUrl, "Patient/", patient) };
                        Count("messy.serverBaseUrlSubject");
                        return true;
                    }
                }
                else if (draw < (threshold += messy.ExternalCollidingRate))
                {
                    observation["subject"] = new JsonObject { ["reference"] = string.Concat(ResourcePlacer.NormalizeBaseUrl(messy.ForeignBaseUrl), "Patient/", patient) };
                    Count("messy.externalSubjectCollidingId");
                    return true;
                }
                else if (draw < (threshold += messy.ExternalNewIdRate))
                {
                    observation["subject"] = new JsonObject { ["reference"] = string.Concat(ResourcePlacer.NormalizeBaseUrl(messy.ForeignBaseUrl), "Patient/", NextId("ext")) };
                    Count("messy.externalSubjectNewId");
                    return true;
                }
                else if (draw < (threshold += messy.ContainedPatientRate))
                {
                    observation["contained"] = new JsonArray(new JsonObject
                    {
                        ["resourceType"] = "Patient",
                        ["id"] = "p1",
                        ["name"] = new JsonArray(new JsonObject { ["family"] = "Contained" }),
                    });
                    observation["subject"] = new JsonObject { ["reference"] = "#p1" };
                    MoveAfterHeader(observation);
                    Count("messy.containedPatientSubject");
                    return true;
                }
                else if (draw < (threshold += messy.MissingPatientRate))
                {
                    observation["subject"] = Ref("Patient", NextId("missing"));
                    Count("messy.missingPatientSubject");
                    return true;
                }
                else if (draw < (threshold += messy.ExternalPerformerRate))
                {
                    AddPerformer(observation, new JsonObject { ["reference"] = string.Concat(ResourcePlacer.NormalizeBaseUrl(messy.ForeignBaseUrl), "Patient/", Partner(patient)) });
                    Count("messy.externalPerformerCollidingId");
                    changed = true;
                }

                if (Chance(messy.ProvenancePerObservationRate))
                {
                    var provenance = new JsonObject
                    {
                        ["resourceType"] = "Provenance",
                        ["id"] = NextId("mx-prov"),
                        ["target"] = new JsonArray(Ref("Observation", id)),
                        ["recorded"] = "2024-03-01T10:00:00Z",
                        ["agent"] = new JsonArray(new JsonObject { ["who"] = _practitioners.Count > 0 ? Ref("Practitioner", Pick(_practitioners)) : new JsonObject { ["display"] = "Device" } }),
                    };
                    await WriteNewAsync(provenance, true, cancellationToken);
                    Count("messy.provenanceTargetOnly");
                }
            }

            if (Chance(_profile.ObservationPerformerRate))
            {
                bool secondaryFirst = Chance(_profile.SecondaryFirstRate);
                AddPerformer(observation, Ref("Patient", Partner(patient)));
                if (secondaryFirst)
                {
                    MoveAfterHeader(observation, "performer");
                    Count("stress.observationPerformer.secondaryFirst");
                }

                Count("stress.observationPerformer");
                changed = true;
            }

            if (_profile.Messy is MessyProfile updates && updates.SubjectChangeUpdates > 0)
            {
                // Reservoir sample of loaded Observations that a post-load update moves to another patient.
                _eligibleForUpdate++;
                if (_updateSamples.Count < updates.SubjectChangeUpdates)
                {
                    _updateSamples.Add((observation.ToJsonString(WriteOptions), patient));
                }
                else
                {
                    long slot = _rng.NextInt64(_eligibleForUpdate);
                    if (slot < updates.SubjectChangeUpdates)
                    {
                        _updateSamples[(int)slot] = (observation.ToJsonString(WriteOptions), patient);
                    }
                }
            }

            return changed;
        }

        private static void AddPerformer(JsonObject resource, JsonObject reference)
        {
            if (resource["performer"] is not JsonArray performers)
            {
                performers = [];
                resource["performer"] = performers;
            }

            performers.Insert(0, reference);
        }

        private bool EnrichDocumentReference(JsonObject document)
        {
            string patient = LocalPatient(document["subject"]);
            if (patient == null)
            {
                return false;
            }

            if (_profile.Messy is MessyProfile messy && Chance(messy.DocumentReferenceEncounterOnlyRate) && document["context"]?["encounter"] != null)
            {
                document.Remove("subject");
                Count("messy.documentReferenceContextEncounterOnly");
                return true;
            }

            if (!Chance(_profile.DocumentReferenceAuthorRate))
            {
                return false;
            }

            if (document["author"] is not JsonArray authors)
            {
                authors = [];
                document["author"] = authors;
            }

            if (Chance(_profile.SecondaryFirstRate))
            {
                authors.Insert(0, Ref("Patient", Partner(patient)));
                MoveAfterHeader(document, "author");
                Count("stress.documentReferenceAuthor.secondaryFirst");
            }
            else
            {
                authors.Add(Ref("Patient", Partner(patient)));
            }

            Count("stress.documentReferenceAuthor");
            return true;
        }

        private bool EnrichDiagnosticReport(JsonObject report)
        {
            if (_profile.Messy is MessyProfile messy && report["encounter"] != null && LocalPatient(report["subject"]) != null && Chance(messy.DiagnosticReportEncounterOnlyRate))
            {
                report.Remove("subject");
                Count("messy.diagnosticReportEncounterOnly");
                return true;
            }

            return false;
        }

        private bool EnrichClaim(JsonObject claim)
        {
            string type = claim["resourceType"]!.GetValue<string>();
            string patient = LocalPatient(claim["patient"]);
            if (patient == null)
            {
                return false;
            }

            if (type == "Claim"
                && _profile.Messy is MessyProfile messy
                && _identifiers.TryGetValue(patient, out (string System, string Value) identifier)
                && claim["item"] is JsonArray items
                && items.Any(item => item?["encounter"] != null)
                && Chance(messy.ClaimEncounterOnlyRate))
            {
                // Logical reference only: the server cannot resolve it, so the patient is reachable only through item.encounter.
                claim["patient"] = new JsonObject { ["identifier"] = new JsonObject { ["system"] = identifier.System, ["value"] = identifier.Value } };
                Count("messy.claimIdentifierPatientItemEncounter");
                return true;
            }

            if (!_householdOf.TryGetValue(patient, out Household household) || household.SubscriberId == patient || !Chance(_profile.Households.DependentClaimPayeeRate))
            {
                return false;
            }

            claim["payee"] = new JsonObject
            {
                ["type"] = Coding("http://terminology.hl7.org/CodeSystem/payeetype", "subscriber"),
                ["party"] = Ref("Patient", household.SubscriberId),
            };
            if (type == "Claim" && claim["insurance"] is JsonArray insurance && insurance.Count > 0 && insurance[0] is JsonObject focal)
            {
                focal["coverage"] = Ref("Coverage", "xp-cov-" + patient);
            }

            if (Chance(_profile.SecondaryFirstRate))
            {
                MoveAfterHeader(claim, "payee");
                Count(string.Concat("stress.", type, "Payee.secondaryFirst"));
            }

            Count(string.Concat("stress.", type, "PayeeSubscriber"));
            return true;
        }

        private async Task WritePostloadAsync(CancellationToken cancellationToken)
        {
            if (_profile.Messy is not MessyProfile messy)
            {
                return;
            }

            foreach ((string line, string patient) in _updateSamples)
            {
                JsonObject observation = JsonNode.Parse(line)!.AsObject();
                string target = Partner(patient);
                observation["subject"] = Ref("Patient", target);
                await WriteAsync(FileStore.Combine(PostloadFolder, "updates.ndjson"), observation, cancellationToken);
                Count("postload.subjectChangeUpdates");
            }

            foreach (string patient in _patients.OrderBy(_ => _rng.Next()).Take(messy.PatientDeletes))
            {
                await WriteAsync(FileStore.Combine(PostloadFolder, "deletes.ndjson"), new JsonObject { ["resourceType"] = "Patient", ["id"] = patient }, cancellationToken);
                Count("postload.patientDeletes");
            }

            for (int i = 0; i < messy.TransactionBundles; i++)
            {
                string existing = Pick(_patients);
                string conditional = _identifiers.TryGetValue(existing, out (string System, string Value) identifier)
                    ? string.Concat("Patient?identifier=", Uri.EscapeDataString(identifier.System), "|", Uri.EscapeDataString(identifier.Value))
                    : null;
                string value = string.Create(CultureInfo.InvariantCulture, $"txn-{_options.ShardCount}-{i}");
                string patientUrn = "urn:uuid:" + NewUuid();
                string encounterUrn = "urn:uuid:" + NewUuid();
                var entries = new JsonArray
                {
                    Entry(patientUrn, new JsonObject
                    {
                        ["resourceType"] = "Patient",
                        ["identifier"] = new JsonArray(new JsonObject { ["system"] = TransactionIdentifierSystem, ["value"] = value }),
                        ["name"] = new JsonArray(new JsonObject { ["family"] = "Transaction", ["given"] = new JsonArray(value) }),
                    }),
                    Entry(encounterUrn, new JsonObject
                    {
                        ["resourceType"] = "Encounter",
                        ["status"] = "finished",
                        ["class"] = new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/v3-ActCode", ["code"] = "AMB" },
                        ["subject"] = new JsonObject { ["reference"] = patientUrn },
                    }),
                    Entry("urn:uuid:" + NewUuid(), ObservationFor(new JsonObject { ["reference"] = patientUrn }, encounterUrn, conditional)),
                };
                entries[0]!["request"]!["ifNoneExist"] = string.Concat("identifier=", TransactionIdentifierSystem, "|", value);
                if (conditional != null)
                {
                    entries.Add(Entry("urn:uuid:" + NewUuid(), ObservationFor(new JsonObject { ["reference"] = conditional }, null, null)));
                    Count("postload.conditionalPatientReferences", 2);
                }

                var bundle = new JsonObject { ["resourceType"] = "Bundle", ["type"] = "transaction", ["entry"] = entries };
                await using Stream stream = await _output.OpenWriteAsync(FileStore.Combine(PostloadFolder, "transactions", string.Create(CultureInfo.InvariantCulture, $"txn-{i:D4}.json")), cancellationToken);
                await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(bundle, WriteOptions), cancellationToken);
                Count("postload.transactionBundles");
            }

            static JsonObject Entry(string fullUrl, JsonObject resource) => new()
            {
                ["fullUrl"] = fullUrl,
                ["resource"] = resource,
                ["request"] = new JsonObject { ["method"] = "POST", ["url"] = resource["resourceType"]!.GetValue<string>() },
            };

            static JsonObject ObservationFor(JsonObject subject, string encounterUrn, string performer)
            {
                var observation = new JsonObject
                {
                    ["resourceType"] = "Observation",
                    ["status"] = "final",
                    ["code"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://loinc.org", ["code"] = "8302-2" }) },
                    ["subject"] = subject,
                };
                if (encounterUrn != null)
                {
                    observation["encounter"] = new JsonObject { ["reference"] = encounterUrn };
                }

                if (performer != null)
                {
                    observation["performer"] = new JsonArray(new JsonObject { ["reference"] = performer });
                }

                observation["valueQuantity"] = new JsonObject { ["value"] = 170, ["unit"] = "cm", ["system"] = "http://unitsofmeasure.org", ["code"] = "cm" };
                return observation;
            }
        }

        /// <summary>
        /// Writes the rule-placed Linkage and Device cases. A separate random stream keeps the rest of the output identical
        /// to a run without them, so the two files can be imported incrementally on top of an earlier load.
        /// </summary>
        private async Task WriteRulePlacedAsync(CancellationToken cancellationToken)
        {
            if (_profile.Messy?.RulePlaced is not RulePlacedProfile rules)
            {
                return;
            }

            var rng = new Random(_profile.Seed + 2);
            string foreignBase = ResourcePlacer.NormalizeBaseUrl(_profile.Messy.ForeignBaseUrl);
            string PickPatient() => _patients[rng.Next(_patients.Count)];
            string Foreign(int i) => string.Concat(foreignBase, "Patient/", i % 2 == 0 ? PickPatient() : NextId("ext-rule"));
            JsonObject Item(string type, string reference) => new() { ["type"] = type, ["resource"] = new JsonObject { ["reference"] = reference } };

            for (int i = 0; i < rules.LinkagesSingleLocal; i++)
            {
                var items = new JsonArray(Item("source", "Patient/" + PickPatient()));
                if (i % 2 == 1 && _practitioners.Count > 0)
                {
                    items.Add(Item("alternate", "Practitioner/" + _practitioners[rng.Next(_practitioners.Count)]));
                    Count("rule.linkageSingleLocalWithNonPatientItem");
                }

                await WriteNewAsync(Linkage("mx-lnk-single", items), true, cancellationToken);
                Count("rule.linkageSingleLocal");
            }

            for (int i = 0; i < rules.LinkagesTwoLocal; i++)
            {
                string source = PickPatient();
                string alternate = null;
                for (int attempt = 0; attempt < 1000 && alternate == null; attempt++)
                {
                    string candidate = PickPatient();
                    if (PlacementHash.BucketForPatient(candidate) != PlacementHash.BucketForPatient(source)
                        && (_options.ShardCount == 1 || ShardOf(candidate) != ShardOf(source)))
                    {
                        alternate = candidate;
                    }
                }

                if (alternate == null)
                {
                    Count("rule.linkageTwoLocal.skippedNoCandidate");
                    continue;
                }

                JsonObject sourceItem = Item("source", "Patient/" + source);
                JsonObject alternateItem = Item("alternate", "Patient/" + alternate);
                bool alternateFirst = rng.NextDouble() < rules.LinkageAlternateFirstRate;
                await WriteNewAsync(Linkage("mx-lnk-two", alternateFirst ? [alternateItem, sourceItem] : [sourceItem, alternateItem]), true, cancellationToken);
                Count("rule.linkageTwoLocal");
                if (alternateFirst)
                {
                    Count("rule.linkageTwoLocal.alternateFirst");
                }
            }

            for (int i = 0; i < rules.LinkagesForeignOnly; i++)
            {
                await WriteNewAsync(Linkage("mx-lnk-foreign", [Item("source", Foreign(i))]), true, cancellationToken);
                Count(i % 2 == 0 ? "rule.linkageForeignOnly.collidingId" : "rule.linkageForeignOnly.newId");
            }

            for (int i = 0; i < rules.LinkagesForeignPlusLocal; i++)
            {
                await WriteNewAsync(Linkage("mx-lnk-foreignlocal", [Item("source", Foreign(i)), Item("alternate", "Patient/" + PickPatient())]), true, cancellationToken);
                Count(i % 2 == 0 ? "rule.linkageForeignPlusLocal.collidingId" : "rule.linkageForeignPlusLocal.newId");
            }

            for (int i = 0; i < rules.DevicesForeignPatient; i++)
            {
                JsonObject device = Device("mx-dev-foreign");
                device["patient"] = new JsonObject { ["reference"] = Foreign(i) };
                await WriteNewAsync(device, true, cancellationToken);
                Count(i % 2 == 0 ? "rule.deviceForeignPatient.collidingId" : "rule.deviceForeignPatient.newId");
            }

            for (int i = 0; i < rules.DevicesWithoutPatient; i++)
            {
                await WriteNewAsync(Device("mx-dev-nopat"), true, cancellationToken);
                Count("rule.deviceWithoutPatient");
            }

            JsonObject Linkage(string prefix, JsonArray items) => new()
            {
                ["resourceType"] = "Linkage",
                ["id"] = NextId(prefix),
                ["active"] = true,
                ["item"] = items,
            };

            JsonObject Device(string prefix) => new()
            {
                ["resourceType"] = "Device",
                ["id"] = NextId(prefix),
                ["status"] = "active",
                ["type"] = new JsonObject { ["text"] = "Glucose monitor" },
            };
        }
    }
}
