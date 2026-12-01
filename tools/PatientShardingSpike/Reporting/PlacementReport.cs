// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Enrichment;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Json;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Reporting
{
    /// <summary>Settings for <see cref="PlacementReport"/>.</summary>
    internal sealed class PlacementReportOptions
    {
        public int ShardCount { get; init; } = 10;

        public string ServerBaseUrl { get; init; }

        /// <summary>Gets the cap on each sample list (secondary patients, households, unanchored resources and so on).</summary>
        public int SampleLimit { get; init; } = 2000;

        /// <summary>Gets the folder (within the output store) the reports are written to.</summary>
        public string OutputFolder { get; init; } = "_report";

        /// <summary>Gets the minimum share of compartment resources that reference two or more patients (the stress target).</summary>
        public double MultiPatientTarget { get; init; } = 0.15;

        /// <summary>Gets the minimum share of patients that have at least one inbound pointer (the stress target).</summary>
        public double InboundPointerTarget { get; init; } = 0.30;

        /// <summary>
        /// Gets a value indicating whether the <c>_postload</c> updates and deletes are applied first, so the samples match
        /// the server after <c>postload</c> (no deleted Patients, Observations under their new subject).
        /// </summary>
        public bool AfterPostload { get; init; }

        /// <summary>
        /// Gets the stores whose <c>_postload</c> batches are applied, in the order they ran on the servers. Empty means
        /// the input's own <c>_postload</c>.
        /// </summary>
        public IReadOnlyList<IFileStore> PostloadInputs { get; init; } = [];
    }

    /// <summary>
    /// Places every resource in a data set (one file per type or mixed, in any order) exactly as the sharded server would,
    /// and reports how much of it is patient-placed, hashed for lack of a clear patient, or replicated; pointer fan-out;
    /// and which resources reach their patient only indirectly. Writes <c>placement-report.json</c> and the load harness's
    /// <c>cross-patient-samples.json</c>.
    /// </summary>
    internal sealed class PlacementReport
    {
        public const string ReportFile = "placement-report.json";
        public const string SamplesFile = "cross-patient-samples.json";
        public const string PostloadOutputFolder = "_report-postload";
        private const int InboundPerPatient = 20;
        private const int GroupMemberSample = 50;
        private const int TopFanOut = 20;
        private const int RulePlacedPerCase = 200;

        private static readonly string[] HistogramLabels = ["0", "1", "2", "3-5", "6-10", "11-100", "101-1000", "1001+"];

        private static readonly JsonSerializerOptions WriteOptions = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        private readonly IFileStore _input;
        private readonly IFileStore _output;
        private readonly PlacementReportOptions _options;
        private readonly TextWriter _log;
        private readonly ResourcePlacer _placer;

        private readonly HashSet<string> _patients = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _encounterPatient = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _specimenPatient = new(StringComparer.Ordinal);
        private readonly HashSet<string> _provenanceTargets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _targetPatient = new(StringComparer.Ordinal);
        private readonly List<(string ProvenanceId, string Target)> _provenances = [];

        private readonly SortedDictionary<string, TypeStats> _types = new(StringComparer.Ordinal);
        private readonly long[] _histogram = new long[HistogramLabels.Length];
        private readonly Dictionary<string, int> _inbound = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _inboundWithoutGroups = new(StringComparer.Ordinal);
        private readonly PriorityQueue<JsonObject, int> _topFanOut = new();
        private readonly Dictionary<string, JsonArray> _secondary = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (List<string> Members, List<string> Coverages)> _households = new(StringComparer.Ordinal);
        private readonly JsonArray _groups = [];
        private readonly JsonArray _appointments = [];
        private readonly JsonArray _links = [];
        private readonly JsonArray _rulePlaced = [];
        private readonly Dictionary<string, int> _rulePlacedCases = new(StringComparer.Ordinal);
        private readonly JsonArray _unanchored = [];
        private readonly JsonArray _indirect = [];
        private readonly Dictionary<string, int> _referenceTypeSamples = new(StringComparer.Ordinal);
        private readonly JsonArray _referenceTypes = [];
        private readonly SortedDictionary<string, long> _unanchoredReasons = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, long> _indirectPaths = new(StringComparer.Ordinal);
        private readonly HashSet<string> _externalIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _postloadUpdates = new(StringComparer.Ordinal);
        private readonly HashSet<string> _postloadDeletes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _deletedPatients = new(StringComparer.Ordinal);
        private int _postloadUpdatesApplied;
        private int _postloadDeletesApplied;
        private long _externalReferences;
        private long _externalColliding;
        private long _danglingPrimary;
        private long _shardPointers;
        private long _bucketPointers;
        private long _groupPointers;
        private long _pointerCandidates;

        public PlacementReport(IFileStore input, IFileStore output, PlacementReportOptions options, TextWriter log)
        {
            _input = input ?? throw new ArgumentNullException(nameof(input));
            _output = output ?? throw new ArgumentNullException(nameof(output));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _log = log ?? TextWriter.Null;
            ArgumentOutOfRangeException.ThrowIfLessThan(options.ShardCount, 1);
            _placer = new ResourcePlacer(true, options.ServerBaseUrl);
        }

        /// <summary>Computes a percentile (nearest rank) of a sorted list.</summary>
        public static int Percentile(IReadOnlyList<int> sorted, double percentile)
        {
            if (sorted.Count == 0)
            {
                return 0;
            }

            int rank = (int)Math.Ceiling(percentile / 100 * sorted.Count);
            return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
        }

        public async Task<JsonObject> RunAsync(CancellationToken cancellationToken)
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

            if (_options.AfterPostload)
            {
                await LoadPostloadAsync(cancellationToken);
            }

            foreach (StoredFile file in files.Where(f => MayContain(f, "Patient", "Encounter", "Specimen", "Provenance")))
            {
                await ForEachResourceAsync(file, Index, cancellationToken);
            }

            _log.WriteLine($"Indexed {_patients.Count:N0} patients, {_encounterPatient.Count:N0} encounters, {_specimenPatient.Count:N0} specimens.");
            foreach (StoredFile file in files)
            {
                _log.WriteLine($"Placing {file.Name}");
                await ForEachResourceAsync(file, Analyze, cancellationToken);
            }

            ResolveProvenance();
            (JsonObject report, JsonObject samples) = await BuildAsync(cancellationToken);
            await WriteAsync(ReportFile, report, cancellationToken);
            await WriteAsync(SamplesFile, samples, cancellationToken);
            return report;
        }

        private static bool MayContain(StoredFile file, params string[] types)
        {
            // Per-type files are named after their (capitalized) type; anything else (mixed-*, late-patients-*) may hold any type.
            string type = CrossPatientEnricher.TypeFromFileName(file.Name);
            return type.Length == 0 || !char.IsUpper(type[0]) || types.Contains(type);
        }

        private static string Reference(JsonElement element, string name) =>
            element.TryGetProperty(name, out JsonElement value) ? ReferenceOf(value) : null;

        private static string ReferenceOf(JsonElement value) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty("reference", out JsonElement reference) && reference.ValueKind == JsonValueKind.String
                ? reference.GetString()
                : null;

        private static IEnumerable<string> References(JsonElement element, params string[] path)
        {
            if (path.Length == 0)
            {
                if (element.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        if (ReferenceOf(item) is string nested)
                        {
                            yield return nested;
                        }
                    }
                }
                else if (ReferenceOf(element) is string reference)
                {
                    yield return reference;
                }

                yield break;
            }

            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray())
                {
                    foreach (string reference in References(item, path))
                    {
                        yield return reference;
                    }
                }
            }
            else if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(path[0], out JsonElement child))
            {
                foreach (string reference in References(child, path[1..]))
                {
                    yield return reference;
                }
            }
        }

        private static string IdAfter(string reference, string type) =>
            reference != null && reference.StartsWith(type + "/", StringComparison.Ordinal) ? reference[(type.Length + 1)..] : null;

        private static string DisplayName(JsonElement resource)
        {
            if (!resource.TryGetProperty("name", out JsonElement name))
            {
                return null;
            }

            if (name.ValueKind == JsonValueKind.String)
            {
                return name.GetString();
            }

            if (name.ValueKind == JsonValueKind.Array && name.GetArrayLength() > 0 && name[0].TryGetProperty("family", out JsonElement family) && family.ValueKind == JsonValueKind.String)
            {
                return family.GetString();
            }

            return null;
        }

        private static int HistogramIndex(int patients) => patients switch
        {
            0 => 0,
            1 => 1,
            2 => 2,
            <= 5 => 3,
            <= 10 => 4,
            <= 100 => 5,
            <= 1000 => 6,
            _ => 7,
        };

        private static double Share(long part, long whole) => whole == 0 ? 0 : Math.Round((double)part / whole, 4);

        private static JsonObject PointerStats(Dictionary<string, int> inbound, HashSet<string> patients)
        {
            // Pointers keyed by ids that are not loaded Patients (external or missing references) are counted separately.
            List<int> withPointers = inbound.Where(i => patients.Contains(i.Key)).Select(i => i.Value).Order().ToList();
            List<KeyValuePair<string, int>> unknown = inbound.Where(i => !patients.Contains(i.Key)).ToList();
            var all = new List<int>(Enumerable.Repeat(0, Math.Max(0, patients.Count - withPointers.Count)));
            all.AddRange(withPointers);
            return new JsonObject
            {
                ["patientsWithInbound"] = withPointers.Count,
                ["patientsWithInboundShare"] = Share(withPointers.Count, patients.Count),
                ["unknownPatientIdsWithPointers"] = unknown.Count,
                ["pointersToUnknownPatientIds"] = unknown.Sum(i => (long)i.Value),
                ["p50"] = Percentile(all, 50),
                ["p99"] = Percentile(all, 99),
                ["max"] = withPointers.Count == 0 ? 0 : withPointers[^1],
                ["p50WhenAny"] = Percentile(withPointers, 50),
                ["p99WhenAny"] = Percentile(withPointers, 99),
            };
        }

        private async Task ForEachResourceAsync(StoredFile file, Action<JsonElement, string, string> action, CancellationToken cancellationToken)
        {
            await using Stream stream = await _input.OpenReadAsync(file.Name, cancellationToken);
            var reader = new NdjsonLineReader(stream);
            for (ReadOnlyMemory<byte> line = await reader.ReadLineAsync(cancellationToken); !line.IsEmpty; line = await reader.ReadLineAsync(cancellationToken))
            {
                if (!JsonStringRewriter.TryGetTypeAndId(line.Span, out string type, out string id))
                {
                    continue;
                }

                if (_postloadDeletes.Count > 0 || _postloadUpdates.Count > 0)
                {
                    string key = string.Concat(type, "/", id);
                    if (_postloadDeletes.Contains(key))
                    {
                        continue;
                    }

                    if (_postloadUpdates.TryGetValue(key, out byte[] updated))
                    {
                        line = updated;
                    }
                }

                using JsonDocument document = JsonDocument.Parse(line);
                action(document.RootElement, type, id);
            }
        }

        /// <summary>
        /// Applies each batch's <c>_postload/updates.ndjson</c>, then <c>deletes.ndjson</c>, then the PUTs of transaction
        /// bundles that <c>expected.json</c> plans to succeed, in the order <c>postload</c> runs them. Later writes win.
        /// </summary>
        private async Task LoadPostloadAsync(CancellationToken cancellationToken)
        {
            bool found = false;
            foreach (IFileStore store in _options.PostloadInputs.Count > 0 ? _options.PostloadInputs : [_input])
            {
                var files = new List<StoredFile>();
                await foreach (StoredFile file in store.ListAsync(CrossPatientEnricher.PostloadFolder, cancellationToken))
                {
                    files.Add(file);
                }

                foreach (string kind in new[] { "/updates.ndjson", "/deletes.ndjson" })
                {
                    StoredFile file = files.FirstOrDefault(f => f.Name.EndsWith(kind, StringComparison.Ordinal));
                    if (file == null)
                    {
                        continue;
                    }

                    found = true;
                    await using Stream stream = await store.OpenReadAsync(file.Name, cancellationToken);
                    var reader = new NdjsonLineReader(stream);
                    for (ReadOnlyMemory<byte> line = await reader.ReadLineAsync(cancellationToken); !line.IsEmpty; line = await reader.ReadLineAsync(cancellationToken))
                    {
                        if (JsonStringRewriter.TryGetTypeAndId(line.Span, out string type, out string id))
                        {
                            ApplyPostload(type, id, kind == "/updates.ndjson" ? line.ToArray() : null);
                        }
                    }
                }

                await ApplyTransactionPutsAsync(store, files, cancellationToken);
            }

            if (!found)
            {
                throw new InvalidOperationException($"--after-postload needs {CrossPatientEnricher.PostloadFolder}/updates.ndjson or deletes.ndjson in the input.");
            }

            _log.WriteLine($"Applying postload: {_postloadUpdates.Count:N0} updated resources, {_postloadDeletes.Count:N0} deleted ({_deletedPatients.Count:N0} Patients).");
        }

        /// <summary>Records an update (<paramref name="update"/> set) or a delete of <c>type/id</c>.</summary>
        private void ApplyPostload(string type, string id, byte[] update)
        {
            string key = string.Concat(type, "/", id);
            if (update != null)
            {
                _postloadUpdates[key] = update;
                _postloadDeletes.Remove(key);
                _postloadUpdatesApplied++;
                return;
            }

            _postloadDeletes.Add(key);
            _postloadUpdates.Remove(key);
            _postloadDeletesApplied++;
            if (type == "Patient")
            {
                _deletedPatients.Add(id);
            }
        }

        /// <summary>
        /// Transaction PUTs update existing resources (for example a subject change), so they are applied like updates.
        /// Only batches with <c>expected.json</c> have them; bundles planned to fail are skipped.
        /// </summary>
        private async Task ApplyTransactionPutsAsync(IFileStore store, List<StoredFile> files, CancellationToken cancellationToken)
        {
            StoredFile expectedFile = files.FirstOrDefault(f => f.Name.EndsWith("/expected.json", StringComparison.Ordinal));
            if (expectedFile == null)
            {
                return;
            }

            JsonObject transactions;
            await using (Stream stream = await store.OpenReadAsync(expectedFile.Name, cancellationToken))
            {
                transactions = (await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken))?["transactions"]?.AsObject() ?? [];
            }

            foreach (StoredFile file in files.Where(f => f.Name.Contains("/transactions/", StringComparison.Ordinal)).OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                string name = Path.GetFileName(file.Name);
                int status = transactions[name]?["expectedStatus"]?.GetValue<int>() ?? 0;
                if (status < 200 || status > 299)
                {
                    continue;
                }

                await using Stream stream = await store.OpenReadAsync(file.Name, cancellationToken);
                using JsonDocument bundle = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                foreach (JsonElement entry in bundle.RootElement.GetProperty("entry").EnumerateArray())
                {
                    if (entry.TryGetProperty("request", out JsonElement request) && request.GetProperty("method").GetString() == "PUT"
                        && entry.TryGetProperty("resource", out JsonElement resource)
                        && resource.TryGetProperty("id", out JsonElement id))
                    {
                        ApplyPostload(resource.GetProperty("resourceType").GetString(), id.GetString(), JsonSerializer.SerializeToUtf8Bytes(resource));
                    }
                }
            }
        }

        private void Index(JsonElement resource, string type, string id)
        {
            switch (type)
            {
                case "Patient":
                    _patients.Add(id);
                    break;
                case "Encounter":
                    if (LocalPatientOf(Reference(resource, "subject")) is string patient)
                    {
                        _encounterPatient[id] = patient;
                    }

                    break;
                case "Specimen":
                    if (LocalPatientOf(Reference(resource, "subject")) is string subject)
                    {
                        _specimenPatient[id] = subject;
                    }

                    break;
                case "Provenance":
                    foreach (string target in References(resource, "target"))
                    {
                        _provenanceTargets.Add(target);
                        _provenances.Add((id, target));
                    }

                    break;
            }
        }

        private string LocalPatientOf(string reference) =>
            _placer.Classify(reference, out string patientId) is PatientReferenceKind.Local or PatientReferenceKind.ServerBaseUrl ? patientId : null;

        private TypeStats Stats(string type)
        {
            if (!_types.TryGetValue(type, out TypeStats stats))
            {
                _types[type] = stats = new TypeStats();
            }

            return stats;
        }

        private void Analyze(JsonElement resource, string type, string id)
        {
            ResourcePlacement placement = _placer.Place(resource);
            TypeStats stats = Stats(type);
            stats.Resources++;
            bool compartment = (PlacementRules.IsPatientPlacedType(type) || PlacementRules.IsRulePlacedType(type)) && type != "Patient";
            switch (placement.Reason)
            {
                case PlacementReason.Patient:
                case PlacementReason.PrimaryPatient:
                case PlacementReason.Rule:
                    stats.PatientPlaced++;
                    break;
                case PlacementReason.Replicated:
                    stats.Replicated++;
                    break;
                default:
                    if (compartment)
                    {
                        stats.HashedNoPatient++;
                    }
                    else
                    {
                        stats.HashedOtherType++;
                    }

                    break;
            }

            if (placement.NeedsLocator)
            {
                stats.Locators++;
            }

            if (placement.Unresolved != UnresolvedPatientReferences.None)
            {
                stats.Unresolved++;
            }

            if (placement.PrimaryPatientId != null && placement.Reason == PlacementReason.PrimaryPatient && !_patients.Contains(placement.PrimaryPatientId))
            {
                stats.DanglingPrimary++;
                _danglingPrimary++;
            }

            if (_provenanceTargets.Contains(string.Concat(type, "/", id)) && placement.PrimaryPatientId != null)
            {
                _targetPatient[string.Concat(type, "/", id)] = placement.PrimaryPatientId;
            }

            int patients = placement.CompartmentPatientIds.Count + placement.ExternalPatientIds.Count(e => !placement.CompartmentPatientIds.Contains(e));
            if (compartment)
            {
                stats.Compartment++;
                _histogram[HistogramIndex(patients)]++;
                if (patients >= 2)
                {
                    stats.MultiPatient++;
                }
            }

            foreach (string external in placement.ExternalPatientIds)
            {
                stats.ExternalReferences++;
                _externalReferences++;
                _externalIds.Add(external);
                if (_patients.Contains(external))
                {
                    _externalColliding++;
                }
            }

            if (placement.Reason == PlacementReason.Hashed && compartment)
            {
                Unanchored(resource, type, id, placement);
            }

            if (placement.IsReplicated)
            {
                SampleReferenceType(resource, type, id);
            }

            CountPointers(resource, type, id, placement, stats);
            CollectSamples(resource, type, id);
            if (PlacementRules.RulePlacement.TryGetValue(type, out (string Param, string[] Path) rule))
            {
                SampleRulePlaced(resource, type, id, placement, rule.Param, rule.Path);
            }
        }

        /// <summary>
        /// Samples rule-placed resources (Device, Linkage) by case, with every Patient the rule parameter references, so the
        /// harness can query <c>Linkage?source=</c>, <c>Linkage?item=</c> and <c>Device?patient=</c> and expect each to find them.
        /// </summary>
        private void SampleRulePlaced(JsonElement resource, string type, string id, ResourcePlacement placement, string param, string[] path)
        {
            var patients = new JsonArray();
            int local = 0;
            int external = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string reference in References(resource, path))
            {
                PatientReferenceKind kind = _placer.Classify(reference, out string patientId);
                bool isLocal = kind is PatientReferenceKind.Local or PatientReferenceKind.ServerBaseUrl;
                if (!isLocal && kind != PatientReferenceKind.External)
                {
                    continue;
                }

                if (isLocal && _deletedPatients.Contains(patientId))
                {
                    return;
                }

                if (isLocal)
                {
                    local++;
                }
                else
                {
                    external++;
                }

                bool primary = isLocal && patientId == placement.PrimaryPatientId;
                patients.Add(new JsonObject
                {
                    ["patientId"] = patientId,
                    ["reference"] = reference,
                    ["external"] = !isLocal,
                    ["collidingWithLocalPatient"] = !isLocal && _patients.Contains(patientId),
                    ["primary"] = primary,
                    ["pointer"] = seen.Add(patientId) && !primary && PlacementHash.BucketForPatient(patientId) != placement.HomeBucket,
                });
            }

            string kase = type == "Device"
                ? (local, external) switch
                {
                    (> 0, _) => "localPatient",
                    (0, > 0) => _patients.Contains(placement.ExternalPatientIds[0]) ? "foreignPatientCollidingId" : "foreignPatientNewId",
                    _ => "noPatient",
                }
                : (local, external) switch
                {
                    (1, 0) => "singleLocal",
                    (> 1, 0) => "multiLocal",
                    (0, > 0) => "foreignOnly",
                    (> 0, > 0) => "foreignPlusLocal",
                    _ => "noPatient",
                };

            string key = string.Concat(type, "/", kase);
            int sampled = _rulePlacedCases.GetValueOrDefault(key);
            if (sampled >= Math.Min(_options.SampleLimit, RulePlacedPerCase))
            {
                return;
            }

            _rulePlacedCases[key] = sampled + 1;
            _rulePlaced.Add(new JsonObject
            {
                ["type"] = type,
                ["id"] = id,
                ["case"] = kase,
                ["ruleParam"] = param,
                ["searchParams"] = type == "Linkage" ? new JsonArray("source", "item") : new JsonArray(param),
                ["homeBucket"] = placement.HomeBucket,
                ["homeShard"] = PlacementHash.ShardForBucket(placement.HomeBucket, _options.ShardCount),
                ["primaryPatientId"] = placement.PrimaryPatientId,
                ["locator"] = placement.NeedsLocator,
                ["compartmentMember"] = false,
                ["patients"] = patients,
            });
        }

        private void CountPointers(JsonElement resource, string type, string id, ResourcePlacement placement, TypeStats stats)
        {
            short homeShard = PlacementHash.ShardForBucket(placement.HomeBucket, _options.ShardCount);
            List<(string Param, PatientReferenceKind Kind, string PatientId)> references = null;
            int fanOut = 0;
            foreach (string patientId in placement.PointerPatientIds())
            {
                // Contract: a pointer exists whenever the patient's bucket differs from the home bucket; the shard-level
                // count is kept only as a statistic.
                _pointerCandidates++;
                short bucket = PlacementHash.BucketForPatient(patientId);
                if (bucket == placement.HomeBucket)
                {
                    continue;
                }

                stats.BucketPointers++;
                _bucketPointers++;
                if (PlacementHash.ShardForBucket(bucket, _options.ShardCount) != homeShard)
                {
                    stats.ShardPointers++;
                    _shardPointers++;
                }

                fanOut++;
                _inbound[patientId] = _inbound.GetValueOrDefault(patientId) + 1;
                if (type == "Group")
                {
                    _groupPointers++;
                }
                else
                {
                    _inboundWithoutGroups[patientId] = _inboundWithoutGroups.GetValueOrDefault(patientId) + 1;
                }

                if (!_secondary.TryGetValue(patientId, out JsonArray inbound))
                {
                    if (_secondary.Count >= _options.SampleLimit || _deletedPatients.Contains(patientId))
                    {
                        continue;
                    }

                    _secondary[patientId] = inbound = [];
                }

                if (inbound.Count < InboundPerPatient && !(placement.PrimaryPatientId != null && _deletedPatients.Contains(placement.PrimaryPatientId)))
                {
                    references ??= _placer.GetCompartmentReferences(resource);
                    bool local = placement.CompartmentPatientIds.Contains(patientId);
                    (string param, PatientReferenceKind kind, _) = references.FirstOrDefault(r =>
                        r.PatientId == patientId && (local ? r.Kind is PatientReferenceKind.Local or PatientReferenceKind.ServerBaseUrl : r.Kind == PatientReferenceKind.External));
                    inbound.Add(new JsonObject
                    {
                        ["type"] = type,
                        ["id"] = id,
                        ["param"] = param,
                        ["homePatientId"] = placement.PrimaryPatientId,
                        ["external"] = kind == PatientReferenceKind.External,
                        ["pointer"] = true,
                        ["compartmentMember"] = !PlacementRules.IsRulePlacedType(type),
                    });
                }
            }

            if (fanOut > 0)
            {
                _topFanOut.Enqueue(new JsonObject { ["type"] = type, ["id"] = id, ["pointers"] = fanOut, ["homePatientId"] = placement.PrimaryPatientId }, fanOut);
                if (_topFanOut.Count > TopFanOut)
                {
                    _topFanOut.Dequeue();
                }
            }
        }

        private void Unanchored(JsonElement resource, string type, string id, ResourcePlacement placement)
        {
            string reason = placement.Unresolved != UnresolvedPatientReferences.None
                ? "unresolved:" + placement.Unresolved.ToString().Replace(", ", "+", StringComparison.Ordinal)
                : "noPatientReference";
            _unanchoredReasons[reason] = _unanchoredReasons.GetValueOrDefault(reason) + 1;
            if (_unanchored.Count < _options.SampleLimit)
            {
                _unanchored.Add(new JsonObject { ["type"] = type, ["id"] = id, ["reason"] = reason });
            }

            (string Via, string PatientId, string Path)? indirect = null;
            foreach ((string[] path, string chain) in new[] { (new[] { "encounter" }, "encounter.subject"), (new[] { "context", "encounter" }, "encounter.subject"), (new[] { "item", "encounter" }, "encounter.subject") })
            {
                foreach (string reference in References(resource, path))
                {
                    if (IdAfter(reference, "Encounter") is string encounter && _encounterPatient.TryGetValue(encounter, out string patient))
                    {
                        indirect = (reference, patient, chain);
                        break;
                    }
                }

                if (indirect != null)
                {
                    break;
                }
            }

            if (indirect == null)
            {
                foreach (string reference in References(resource, "specimen"))
                {
                    if (IdAfter(reference, "Specimen") is string specimen && _specimenPatient.TryGetValue(specimen, out string patient))
                    {
                        indirect = (reference, patient, "specimen.subject");
                        break;
                    }
                }
            }

            if (indirect.HasValue)
            {
                AddIndirect(type, id, indirect.Value.Via, indirect.Value.PatientId, indirect.Value.Path);
            }
            else if (type != "Provenance")
            {
                Stats(type).NoPath++;
            }
        }

        private void AddIndirect(string type, string id, string via, string patientId, string path)
        {
            Stats(type).Indirect++;
            _indirectPaths[path] = _indirectPaths.GetValueOrDefault(path) + 1;
            if (_indirect.Count < _options.SampleLimit && !_deletedPatients.Contains(patientId))
            {
                _indirect.Add(new JsonObject { ["type"] = type, ["id"] = id, ["via"] = via, ["patientId"] = patientId, ["path"] = path });
            }
        }

        private void ResolveProvenance()
        {
            foreach ((string provenance, string target) in _provenances)
            {
                if (_targetPatient.TryGetValue(target, out string patient))
                {
                    string targetType = target[..target.IndexOf('/', StringComparison.Ordinal)];
                    AddIndirect("Provenance", provenance, target, patient, string.Concat("target:", targetType, ".subject"));
                }
                else
                {
                    Stats("Provenance").NoPath++;
                }
            }
        }

        private void SampleReferenceType(JsonElement resource, string type, string id)
        {
            int perType = Math.Max(10, _options.SampleLimit / 10);
            int taken = _referenceTypeSamples.GetValueOrDefault(type);
            if (taken >= perType)
            {
                return;
            }

            _referenceTypeSamples[type] = taken + 1;
            _referenceTypes.Add(new JsonObject { ["type"] = type, ["id"] = id, ["name"] = DisplayName(resource) });
        }

        private void CollectSamples(JsonElement resource, string type, string id)
        {
            switch (type)
            {
                case "Coverage":
                    string subscriber = LocalPatientOf(Reference(resource, "subscriber"));
                    string beneficiary = LocalPatientOf(Reference(resource, "beneficiary"));
                    if (subscriber == null || beneficiary == null || _deletedPatients.Contains(subscriber) || _deletedPatients.Contains(beneficiary))
                    {
                        break;
                    }

                    if (!_households.TryGetValue(subscriber, out (List<string> Members, List<string> Coverages) household))
                    {
                        if (_households.Count >= _options.SampleLimit)
                        {
                            break;
                        }

                        _households[subscriber] = household = ([], []);
                    }

                    if (beneficiary != subscriber && !household.Members.Contains(beneficiary))
                    {
                        household.Members.Add(beneficiary);
                    }

                    household.Coverages.Add(id);
                    break;

                case "Group" when _groups.Count < _options.SampleLimit:
                    var members = new JsonArray();
                    int size = 0;
                    foreach (string reference in References(resource, "member", "entity"))
                    {
                        if (LocalPatientOf(reference) is string member)
                        {
                            size++;
                            if (members.Count < GroupMemberSample && !_deletedPatients.Contains(member))
                            {
                                members.Add(member);
                            }
                        }
                    }

                    _groups.Add(new JsonObject { ["id"] = id, ["size"] = size, ["memberIds"] = members });
                    break;

                case "Appointment" when _appointments.Count < _options.SampleLimit:
                    var participants = new JsonArray();
                    foreach (string reference in References(resource, "participant", "actor"))
                    {
                        if (LocalPatientOf(reference) is string participant && !_deletedPatients.Contains(participant))
                        {
                            participants.Add(participant);
                        }
                    }

                    if (participants.Count > 1)
                    {
                        _appointments.Add(new JsonObject { ["id"] = id, ["participantIds"] = participants });
                    }

                    break;

                case "Patient" when _links.Count < _options.SampleLimit:
                    foreach (string reference in References(resource, "link", "other"))
                    {
                        PatientReferenceKind kind = _placer.Classify(reference, out string other);
                        if (kind is PatientReferenceKind.Local or PatientReferenceKind.ServerBaseUrl or PatientReferenceKind.External
                            && !_deletedPatients.Contains(other))
                        {
                            _links.Add(new JsonObject
                            {
                                ["patientId"] = id,
                                ["otherId"] = other,
                                ["external"] = kind == PatientReferenceKind.External,
                                ["reference"] = reference,
                            });
                        }
                    }

                    break;
            }
        }

        private async Task<(JsonObject Report, JsonObject Samples)> BuildAsync(CancellationToken cancellationToken)
        {
            long resources = _types.Values.Sum(t => t.Resources);
            long compartment = _types.Values.Sum(t => t.Compartment);
            long multi = _types.Values.Sum(t => t.MultiPatient);
            long patientPlaced = _types.Values.Sum(t => t.PatientPlaced);
            long hashedNoPatient = _types.Values.Sum(t => t.HashedNoPatient);
            long hashedOther = _types.Values.Sum(t => t.HashedOtherType);
            long replicated = _types.Values.Sum(t => t.Replicated);
            JsonObject pointerStats = PointerStats(_inbound, _patients);
            JsonObject pointerStatsWithoutGroups = PointerStats(_inboundWithoutGroups, _patients);
            double multiShare = Share(multi, compartment);
            double inboundShare = pointerStats["patientsWithInboundShare"]!.GetValue<double>();
            double inboundShareWithoutGroups = pointerStatsWithoutGroups["patientsWithInboundShare"]!.GetValue<double>();

            var perType = new JsonObject();
            foreach ((string type, TypeStats stats) in _types)
            {
                perType[type] = stats.ToJson();
            }

            var histogram = new JsonObject();
            for (int i = 0; i < HistogramLabels.Length; i++)
            {
                histogram[HistogramLabels[i]] = _histogram[i];
            }

            var top = new List<(JsonObject Item, int Priority)>();
            while (_topFanOut.TryDequeue(out JsonObject item, out int priority))
            {
                top.Add((item, priority));
            }

            JsonNode enrichment = null;
            await foreach (StoredFile file in _input.ListAsync(CrossPatientEnricher.EnrichmentFolder, cancellationToken))
            {
                if (file.Name.EndsWith("summary.json", StringComparison.Ordinal))
                {
                    await using Stream stream = await _input.OpenReadAsync(file.Name, cancellationToken);
                    enrichment = await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken);
                }
            }

            var report = new JsonObject
            {
                ["shardCount"] = _options.ShardCount,
                ["bucketCount"] = PlacementHash.BucketCount,
                ["serverBaseUrl"] = _placer.ServerBaseUrl,
                ["summary"] = new JsonObject
                {
                    ["resources"] = resources,
                    ["patients"] = _patients.Count,
                    ["patientPlaced"] = patientPlaced,
                    ["patientPlacedShare"] = Share(patientPlaced, resources),
                    ["hashedNoClearPatient"] = hashedNoPatient,
                    ["hashedNoClearPatientShare"] = Share(hashedNoPatient, resources),
                    ["hashedNoClearPatientShareOfCompartment"] = Share(hashedNoPatient, compartment),
                    ["hashedNonCompartmentType"] = hashedOther,
                    ["hashedNonCompartmentTypeShare"] = Share(hashedOther, resources),
                    ["replicated"] = replicated,
                    ["replicatedShare"] = Share(replicated, resources),
                    ["compartmentResources"] = compartment,
                    ["multiPatientResources"] = multi,
                    ["multiPatientShareOfCompartment"] = multiShare,
                    ["locators"] = _types.Values.Sum(t => t.Locators),
                    ["unresolvedPatientReferences"] = _types.Values.Sum(t => t.Unresolved),
                    ["danglingPrimaryPatient"] = _danglingPrimary,
                    ["indirect"] = _types.Values.Sum(t => t.Indirect),
                    ["unanchoredNoPath"] = _types.Values.Sum(t => t.NoPath),
                },
                ["pointers"] = new JsonObject
                {
                    ["candidates"] = _pointerCandidates,
                    ["bucketGranularity"] = _bucketPointers,
                    ["fromGroups"] = _groupPointers,
                    ["shardGranularity"] = _shardPointers,
                    ["crossShardShareOfCandidates"] = Share(_shardPointers, _pointerCandidates),
                    ["perPatient"] = pointerStats,
                    ["perPatientWithoutGroups"] = pointerStatsWithoutGroups,
                    ["topFanOut"] = new JsonArray(top.OrderByDescending(t => t.Priority).Select(t => (JsonNode)t.Item).ToArray()),
                },
                ["external"] = new JsonObject
                {
                    ["references"] = _externalReferences,
                    ["distinctIds"] = _externalIds.Count,
                    ["collidingWithLocalPatient"] = _externalColliding,
                    ["notColliding"] = _externalReferences - _externalColliding,
                },
                ["patientsPerResource"] = histogram,
                ["unanchoredReasons"] = new JsonObject(_unanchoredReasons.Select(r => KeyValuePair.Create(r.Key, (JsonNode)r.Value))),
                ["indirectPaths"] = new JsonObject(_indirectPaths.Select(r => KeyValuePair.Create(r.Key, (JsonNode)r.Value))),
                ["targets"] = new JsonObject
                {
                    ["multiPatientShareOfCompartment"] = new JsonObject { ["target"] = _options.MultiPatientTarget, ["actual"] = multiShare, ["met"] = multiShare >= _options.MultiPatientTarget },
                    ["patientsWithInboundPointerShare"] = new JsonObject { ["target"] = _options.InboundPointerTarget, ["actual"] = inboundShare, ["met"] = inboundShare >= _options.InboundPointerTarget },
                    ["patientsWithInboundPointerShareWithoutGroups"] = new JsonObject { ["target"] = _options.InboundPointerTarget, ["actual"] = inboundShareWithoutGroups, ["met"] = inboundShareWithoutGroups >= _options.InboundPointerTarget },
                },
                ["perType"] = perType,
                ["enrichment"] = enrichment,
                ["unanchored"] = _unanchored.DeepClone(),
                ["indirect"] = _indirect.DeepClone(),
                ["referenceTypes"] = _referenceTypes.DeepClone(),
            };

            var households = new JsonArray();
            foreach ((string subscriber, (List<string> members, List<string> coverages)) in _households.Where(h => h.Value.Members.Count > 0))
            {
                households.Add(new JsonObject
                {
                    ["subscriberId"] = subscriber,
                    ["memberIds"] = new JsonArray(members.Select(m => (JsonNode)m).ToArray()),
                    ["coverageIds"] = new JsonArray(coverages.Select(c => (JsonNode)c).ToArray()),
                });
            }

            var samples = new JsonObject
            {
                ["shardCount"] = _options.ShardCount,
                ["secondaryPatients"] = new JsonArray(_secondary.Select(s => (JsonNode)new JsonObject { ["id"] = s.Key, ["inbound"] = s.Value }).ToArray()),
                ["households"] = households,
                ["groups"] = _groups,
                ["appointments"] = _appointments,
                ["links"] = _links,
                ["rulePlaced"] = _rulePlaced,
            };

            if (_options.AfterPostload)
            {
                JsonObject postload = PostloadSection();
                report["postload"] = postload;
                samples["postload"] = postload.DeepClone();
            }

            _log.WriteLine($"Resources {resources:N0}: patient-placed {Share(patientPlaced, resources):P1}, hashed (no clear patient) {Share(hashedNoPatient, resources):P2}, hashed (other types) {Share(hashedOther, resources):P1}, replicated {Share(replicated, resources):P2}.");
            _log.WriteLine($"Compartment resources {compartment:N0}: multi-patient {multiShare:P1} (target {_options.MultiPatientTarget:P0}).");
            _log.WriteLine($"Pointers: {_bucketPointers:N0} ({_groupPointers:N0} from Groups; {_shardPointers:N0} cross-shard); patients with inbound {inboundShare:P1} ({inboundShareWithoutGroups:P1} without Groups; target {_options.InboundPointerTarget:P0}); p50 {pointerStats["p50"]}, p99 {pointerStats["p99"]}, max {pointerStats["max"]}.");
            _log.WriteLine($"Unanchored compartment resources {hashedNoPatient:N0}: {_types.Values.Sum(t => t.Indirect):N0} reachable indirectly, {_types.Values.Sum(t => t.NoPath):N0} with no path; external refs {_externalReferences:N0} ({_externalColliding:N0} colliding); dangling primary {_danglingPrimary:N0}.");
            return (report, samples);
        }

        private JsonObject PostloadSection()
        {
            var updated = new JsonArray();
            foreach ((string key, byte[] line) in _postloadUpdates.OrderBy(u => u.Key, StringComparer.Ordinal).Take(_options.SampleLimit))
            {
                using JsonDocument document = JsonDocument.Parse(line);
                int slash = key.IndexOf('/', StringComparison.Ordinal);
                updated.Add(new JsonObject { ["type"] = key[..slash], ["id"] = key[(slash + 1)..], ["subject"] = Reference(document.RootElement, "subject") });
            }

            return new JsonObject
            {
                ["applied"] = true,
                ["updates"] = _postloadUpdatesApplied,
                ["deletes"] = _postloadDeletesApplied,
                ["deletedPatientIds"] = new JsonArray(_deletedPatients.Order(StringComparer.Ordinal).Select(p => (JsonNode)p).ToArray()),
                ["updatedResources"] = updated,
                ["note"] = "Deleted Patients are excluded from the samples; updated resources are reported with their new subject. Transaction bundle resources get server-assigned ids and are not included.",
            };
        }

        private async Task WriteAsync(string name, JsonObject content, CancellationToken cancellationToken)
        {
            string path = FileStore.Combine(_options.OutputFolder, name);
            await using Stream stream = await _output.OpenWriteAsync(path, cancellationToken);
            await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(content, WriteOptions), cancellationToken);
            _log.WriteLine($"Wrote {_output.GetUri(path)}");
        }

        private sealed class TypeStats
        {
            public long Resources { get; set; }

            public long PatientPlaced { get; set; }

            public long HashedNoPatient { get; set; }

            public long HashedOtherType { get; set; }

            public long Replicated { get; set; }

            public long Compartment { get; set; }

            public long MultiPatient { get; set; }

            public long Locators { get; set; }

            public long ShardPointers { get; set; }

            public long BucketPointers { get; set; }

            public long ExternalReferences { get; set; }

            public long Unresolved { get; set; }

            public long DanglingPrimary { get; set; }

            public long Indirect { get; set; }

            public long NoPath { get; set; }

            public JsonObject ToJson() => new()
            {
                ["resources"] = Resources,
                ["patientPlaced"] = PatientPlaced,
                ["hashedNoClearPatient"] = HashedNoPatient,
                ["hashedNonCompartmentType"] = HashedOtherType,
                ["replicated"] = Replicated,
                ["multiPatient"] = MultiPatient,
                ["locators"] = Locators,
                ["shardPointers"] = ShardPointers,
                ["bucketPointers"] = BucketPointers,
                ["externalReferences"] = ExternalReferences,
                ["unresolved"] = Unresolved,
                ["danglingPrimary"] = DanglingPrimary,
                ["indirect"] = Indirect,
                ["noPath"] = NoPath,
            };
        }
    }
}
