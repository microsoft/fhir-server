// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Enrichment;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Json;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

// Seeded System.Random is intentional: the plan must be reproducible, and the values are synthetic test data.
#pragma warning disable CA5394

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading
{
    /// <summary>Settings for <see cref="PostloadPlanner"/>.</summary>
    internal sealed class PostloadPlanOptions
    {
        public int ShardCount { get; init; } = 2;

        public int Seed { get; init; } = 2612;

        /// <summary>Gets the prefix of every new identifier value and bundle file name, so batches never collide.</summary>
        public string Prefix { get; init; } = "p2";

        public int Updates { get; init; } = 200;

        public int Deletes { get; init; } = 20;

        /// <summary>Gets the total number of transaction bundles, including the failing, subject-change and cross-shard ones.</summary>
        public int Transactions { get; init; } = 50;

        public int Failing { get; init; } = 5;

        public int SubjectChanges { get; init; } = 5;

        public int CrossShardExisting { get; init; } = 10;
    }

    /// <summary>
    /// Plans a further batch of post-load REST work on data that is already loaded and has had earlier <c>_postload</c>
    /// batches applied. It writes <c>_postload/</c> (updates, deletes, transaction bundles) in the layout
    /// <see cref="PostloadRunner"/> reads, plus <c>_postload/expected.json</c> for <see cref="PostloadVerifier"/>.
    /// Resources, patients and conditional targets touched by earlier batches are avoided; deleted patients are never
    /// referenced. Bundle kinds:
    /// <list type="bullet">
    /// <item><c>standard</c>: new Patient (conditional create) with urn:uuid Encounter/Observations, conditional
    /// <c>Patient?identifier=</c> references and an existing patient on the other shard.</item>
    /// <item><c>cross-shard-existing</c>: no new Patient; entries homed on one shard reference a patient on the other.</item>
    /// <item><c>subject-change</c>: PUT of an existing Observation with its subject moved to a patient on the other shard.</item>
    /// <item><c>fail-412</c> / <c>fail-404</c>: creates on one shard, then a PUT with a wrong <c>ifMatch</c> (412) or on a
    /// missing id (404) homed on the other shard; nothing may persist.</item>
    /// </list>
    /// </summary>
    internal sealed class PostloadPlanner
    {
        public const string ExpectedFileName = "expected.json";

        private static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        private static readonly JsonSerializerOptions IndentedOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };

        private readonly IFileStore _data;
        private readonly IReadOnlyList<IFileStore> _previous;
        private readonly IFileStore _output;
        private readonly PostloadPlanOptions _options;
        private readonly TextWriter _log;
        private readonly ResourcePlacer _placer = new();
        private readonly Random _rng;

        private readonly HashSet<string> _deleted = new(StringComparer.Ordinal);
        private readonly HashSet<string> _previousPatients = new(StringComparer.Ordinal);
        private readonly HashSet<(string System, string Value)> _previousConditionals = [];
        private readonly HashSet<string> _previousKeys = new(StringComparer.Ordinal);
        private readonly HashSet<string> _previousMarkers = new(StringComparer.Ordinal);
        private readonly List<string> _patients = [];
        private readonly Dictionary<string, (string System, string Value)> _firstIdentifier = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string System, string Value)> _uniqueIdentifier = new(StringComparer.Ordinal);
        private readonly List<Candidate> _candidates = [];
        private readonly HashSet<string> _planned = new(StringComparer.Ordinal);
        private readonly HashSet<string> _transactionPatients = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, int> _counts = new(StringComparer.Ordinal);
        private List<string>[] _byShard;
        private int _nextCandidate;

        public PostloadPlanner(IFileStore data, IReadOnlyList<IFileStore> previous, IFileStore output, PostloadPlanOptions options, TextWriter log)
        {
            _data = data ?? throw new ArgumentNullException(nameof(data));
            _previous = previous ?? [data];
            _output = output ?? throw new ArgumentNullException(nameof(output));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _log = log ?? TextWriter.Null;
            ArgumentOutOfRangeException.ThrowIfLessThan(options.ShardCount, 2);
            ArgumentException.ThrowIfNullOrWhiteSpace(options.Prefix);
            if (options.Failing + options.SubjectChanges + options.CrossShardExisting > options.Transactions)
            {
                throw new ArgumentException("--failing + --subject-changes + --cross-shard must not exceed --transactions.");
            }

            _rng = new Random(options.Seed);
        }

        /// <summary>Gets the plan (the content of <c>expected.json</c>), available after <see cref="RunAsync"/>.</summary>
        public JsonObject Expected { get; private set; }

        /// <summary>Gets the per-case counts, available after <see cref="RunAsync"/>.</summary>
        public IReadOnlyDictionary<string, int> Counts => _counts;

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            foreach (IFileStore previous in _previous)
            {
                await ReadPreviousAsync(previous, cancellationToken);
            }

            await ScanAsync(cancellationToken);
            _previousPatients.UnionWith(_firstIdentifier.Where(p => _previousConditionals.Contains(p.Value)).Select(p => p.Key));

            _byShard = Enumerable.Range(0, _options.ShardCount).Select(_ => new List<string>()).ToArray();
            foreach (string patient in _patients.Where(p => !_deleted.Contains(p)))
            {
                _byShard[ShardOf(patient)].Add(patient);
            }

            _log.WriteLine($"Earlier batches: {_previousKeys.Count:N0} resources written, {_deleted.Count:N0} patients deleted, {_previousPatients.Count:N0} patients referenced.");
            _log.WriteLine($"Data: {_patients.Count:N0} patients ({string.Join(", ", _byShard.Select((s, i) => $"shard {i}: {s.Count:N0}"))} not deleted), "
                + $"{_uniqueIdentifier.Count:N0} with a unique identifier, {_candidates.Count:N0} Observation candidates sampled.");

            var updates = PlanUpdates();
            var bundles = PlanBundles();
            List<string> deletes = PlanDeletes();

            foreach (string marker in bundles.SelectMany(b => b.Expected["entries"]!.AsArray()).Select(e => e!["marker"]?["value"]?.GetValue<string>()).Where(m => m != null))
            {
                if (_previousMarkers.Contains(marker))
                {
                    throw new InvalidOperationException($"Identifier '{marker}' was already used by an earlier batch; choose another --prefix.");
                }
            }

            await WriteNdjsonAsync("updates.ndjson", updates.Select(u => u.Body), cancellationToken);
            await WriteNdjsonAsync("deletes.ndjson", deletes.Select(p => new JsonObject { ["resourceType"] = "Patient", ["id"] = p }), cancellationToken);
            foreach ((string file, JsonObject bundle, JsonObject _) in bundles)
            {
                await WriteJsonAsync(FileStore.Combine(CrossPatientEnricher.PostloadFolder, "transactions", file), bundle, WriteOptions, cancellationToken);
            }

            Expected = new JsonObject
            {
                ["prefix"] = _options.Prefix,
                ["shardCount"] = _options.ShardCount,
                ["seed"] = _options.Seed,
                ["counts"] = new JsonObject(_counts.Select(c => KeyValuePair.Create(c.Key, (JsonNode)c.Value))),
                ["updates"] = new JsonArray(updates.Select(u => (JsonNode)u.Expected).ToArray()),
                ["deletes"] = new JsonArray(deletes.Select(p => (JsonNode)new JsonObject { ["patientId"] = p, ["shard"] = ShardOf(p) }).ToArray()),
                ["transactions"] = new JsonObject(bundles.Select(b => KeyValuePair.Create(b.File, (JsonNode)b.Expected))),
            };
            await WriteJsonAsync(FileStore.Combine(CrossPatientEnricher.PostloadFolder, ExpectedFileName), Expected, IndentedOptions, cancellationToken);

            foreach ((string name, int count) in _counts)
            {
                _log.WriteLine($"  {name,-50} {count,6:N0}");
            }
        }

        private static JsonObject Ref(string reference) => new() { ["reference"] = reference };

        private static JsonObject Identifier(string value) => new() { ["system"] = CrossPatientEnricher.TransactionIdentifierSystem, ["value"] = value };

        private static string ObservationKey(JsonElement resource) => "Observation/" + resource.GetProperty("id").GetString();

        private short ShardOf(string patientId) => PlacementHash.ShardForBucket(PlacementHash.BucketForPatient(patientId), _options.ShardCount);

        private int OtherShard(int shard) => (shard + 1 + _rng.Next(_options.ShardCount - 1)) % _options.ShardCount;

        private void Count(string name, int value = 1) => _counts[name] = _counts.GetValueOrDefault(name) + value;

        private string NewUrn()
        {
            Span<byte> bytes = stackalloc byte[16];
            _rng.NextBytes(bytes);
            return "urn:uuid:" + new Guid(bytes).ToString("D");
        }

        private async Task ReadPreviousAsync(IFileStore store, CancellationToken cancellationToken)
        {
            string folder = CrossPatientEnricher.PostloadFolder;
            await foreach (StoredFile file in store.ListAsync(folder + "/", cancellationToken))
            {
                string name = file.Name;
                bool ndjson = name.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase);
                bool bundle = name.StartsWith(folder + "/transactions/", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
                if (!ndjson && !bundle)
                {
                    continue;
                }

                await using Stream stream = await store.OpenReadAsync(name, cancellationToken);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string text = await reader.ReadToEndAsync(cancellationToken);
                if (bundle)
                {
                    using JsonDocument document = JsonDocument.Parse(text);
                    foreach (JsonElement entry in document.RootElement.GetProperty("entry").EnumerateArray())
                    {
                        if (entry.TryGetProperty("request", out JsonElement request) && request.GetProperty("method").GetString() is "PUT" or "PATCH" or "DELETE")
                        {
                            _previousKeys.Add(request.GetProperty("url").GetString().Split('?')[0]);
                        }

                        NotePrevious(entry.GetProperty("resource"));
                    }

                    continue;
                }

                bool deletes = name.EndsWith("/deletes.ndjson", StringComparison.Ordinal);
                foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    using JsonDocument document = JsonDocument.Parse(line);
                    JsonElement resource = document.RootElement;
                    string key = string.Concat(resource.GetProperty("resourceType").GetString(), "/", resource.GetProperty("id").GetString());
                    _previousKeys.Add(key);
                    if (deletes)
                    {
                        _deleted.Add(resource.GetProperty("id").GetString());
                    }
                    else
                    {
                        NotePrevious(resource);
                    }
                }
            }
        }

        private void NotePrevious(JsonElement resource)
        {
            foreach ((string _, string reference) in JsonReferences.Walk(resource))
            {
                if (ResourcePlacer.TryGetLocalPatientId(reference, out string patientId))
                {
                    _previousPatients.Add(patientId);
                }
                else if (reference.StartsWith("Patient?identifier=", StringComparison.Ordinal))
                {
                    _previousConditionals.Add(JsonReferences.ParseConditional(reference));
                }
            }

            if (resource.TryGetProperty("identifier", out JsonElement identifiers) && identifiers.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement identifier in identifiers.EnumerateArray())
                {
                    if (identifier.TryGetProperty("system", out JsonElement system) && system.GetString() == CrossPatientEnricher.TransactionIdentifierSystem
                        && identifier.TryGetProperty("value", out JsonElement value))
                    {
                        _previousMarkers.Add(value.GetString());
                    }
                }
            }
        }

        /// <summary>Reads Patients (ids and identifiers) and reservoir-samples Observations that are simple to move between patients.</summary>
        private async Task ScanAsync(CancellationToken cancellationToken)
        {
            var files = new List<StoredFile>();
            await foreach (StoredFile file in _data.ListAsync(string.Empty, cancellationToken))
            {
                if (file.Name.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase)
                    && !file.Name.Split('/').Any(p => p.StartsWith('_', StringComparison.Ordinal))
                    && CrossPatientEnricher.TypeFromFileName(file.Name) is "Patient" or "Observation")
                {
                    files.Add(file);
                }
            }

            files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            if (files.Count == 0)
            {
                throw new InvalidOperationException("No Patient or Observation .ndjson files found in --data.");
            }

            var sampler = new Random(_options.Seed + 1);
            int reservoir = _options.Updates + _options.SubjectChanges + (2 * _options.Failing) + 256;
            long eligible = 0;
            var identifierCounts = new Dictionary<(string, string), int>();
            foreach (StoredFile file in files)
            {
                await using Stream stream = await _data.OpenReadAsync(file.Name, cancellationToken);
                var reader = new NdjsonLineReader(stream);
                for (ReadOnlyMemory<byte> line = await reader.ReadLineAsync(cancellationToken); !line.IsEmpty; line = await reader.ReadLineAsync(cancellationToken))
                {
                    if (!JsonStringRewriter.TryGetTypeAndId(line.Span, out string type, out string id))
                    {
                        continue;
                    }

                    if (type == "Patient")
                    {
                        _patients.Add(id);
                        using JsonDocument document = JsonDocument.Parse(line);
                        if (document.RootElement.TryGetProperty("identifier", out JsonElement identifiers) && identifiers.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement identifier in identifiers.EnumerateArray())
                            {
                                if (identifier.TryGetProperty("system", out JsonElement system) && identifier.TryGetProperty("value", out JsonElement value))
                                {
                                    (string, string) pair = (system.GetString(), value.GetString());
                                    identifierCounts[pair] = identifierCounts.GetValueOrDefault(pair) + 1;
                                    _firstIdentifier.TryAdd(id, pair);
                                }
                            }
                        }
                    }
                    else if (type == "Observation" && !_previousKeys.Contains("Observation/" + id))
                    {
                        using JsonDocument document = JsonDocument.Parse(line);
                        ResourcePlacement placement = _placer.Place(document.RootElement);
                        if (placement.Reason != PlacementReason.PrimaryPatient || !placement.NeedsLocator || placement.CompartmentPatientIds.Count != 1
                            || placement.ExternalPatientIds.Count != 0 || placement.Unresolved != UnresolvedPatientReferences.None
                            || _deleted.Contains(placement.PrimaryPatientId)
                            || JsonReferences.ValueAt(document.RootElement, "subject/reference") != "Patient/" + placement.PrimaryPatientId)
                        {
                            continue;
                        }

                        var candidate = new Candidate(id, Encoding.UTF8.GetString(line.Span), placement.PrimaryPatientId, placement.HomeBucket);
                        eligible++;
                        if (_candidates.Count < reservoir)
                        {
                            _candidates.Add(candidate);
                        }
                        else if (sampler.NextInt64(eligible) is long slot && slot < reservoir)
                        {
                            _candidates[(int)slot] = candidate;
                        }
                    }
                }
            }

            foreach ((string patient, (string System, string Value) pair) in _firstIdentifier)
            {
                if (identifierCounts[pair] == 1 && pair.System != null && pair.Value != null)
                {
                    _uniqueIdentifier[patient] = pair;
                }
            }

            _patients.Sort(StringComparer.Ordinal);
            _candidates.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            for (int i = _candidates.Count - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (_candidates[i], _candidates[j]) = (_candidates[j], _candidates[i]);
            }
        }

        /// <summary>Takes the next sampled Observation (homed on <paramref name="shard"/> when given) whose patient is free for this role.</summary>
        private Candidate TakeObservation(int? shard, bool forTransaction)
        {
            for (int i = _nextCandidate; i < _candidates.Count; i++)
            {
                Candidate candidate = _candidates[i];
                if ((shard == null || PlacementHash.ShardForBucket(candidate.HomeBucket, _options.ShardCount) == shard)
                    && (!forTransaction || !_transactionPatients.Contains(candidate.PatientId)))
                {
                    (_candidates[i], _candidates[_nextCandidate]) = (_candidates[_nextCandidate], _candidates[i]);
                    _nextCandidate++;
                    _planned.Add(candidate.PatientId);
                    if (forTransaction)
                    {
                        _transactionPatients.Add(candidate.PatientId);
                    }

                    return candidate;
                }
            }

            throw new InvalidOperationException($"Not enough sampled Observations{(shard == null ? string.Empty : $" homed on shard {shard}")}.");
        }

        /// <summary>Picks a non-deleted patient on <paramref name="shard"/>; transaction roles get distinct patients so bundles don't contend.</summary>
        private string PickPatient(int shard, bool conditional, bool forTransaction)
        {
            List<string> pool = _byShard[shard];
            for (int attempt = 0; attempt < 100_000 && pool.Count > 0; attempt++)
            {
                string patient = pool[_rng.Next(pool.Count)];
                if ((conditional && !_uniqueIdentifier.ContainsKey(patient)) || (forTransaction && _transactionPatients.Contains(patient)))
                {
                    continue;
                }

                _planned.Add(patient);
                if (forTransaction)
                {
                    _transactionPatients.Add(patient);
                }

                return patient;
            }

            throw new InvalidOperationException($"Not enough patients on shard {shard}{(conditional ? " with a unique identifier" : string.Empty)}.");
        }

        private string ConditionalFor(string patient)
        {
            (string system, string value) = _uniqueIdentifier[patient];
            return JsonReferences.Conditional(system, value);
        }

        /// <summary>Moves the Observation's subject to a patient on another shard; it keeps its home bucket and gains a pointer.</summary>
        private (JsonObject Body, JsonObject Expected) SubjectChange(Candidate candidate, string newSubject, string marker)
        {
            JsonObject body = JsonNode.Parse(candidate.Line)!.AsObject();
            body["subject"] = Ref("Patient/" + newSubject);
            if (marker != null)
            {
                if (body["identifier"] is not JsonArray identifiers)
                {
                    body["identifier"] = identifiers = [];
                }

                identifiers.Add(Identifier(marker));
            }

            short newBucket = PlacementHash.BucketForPatient(newSubject);
            var expected = new JsonObject
            {
                ["key"] = "Observation/" + candidate.Id,
                ["oldSubject"] = candidate.PatientId,
                ["newSubject"] = newSubject,
                ["homeBucket"] = candidate.HomeBucket,
                ["homeShard"] = PlacementHash.ShardForBucket(candidate.HomeBucket, _options.ShardCount),
                ["pointer"] = newBucket == candidate.HomeBucket ? null : new JsonObject
                {
                    ["patientId"] = newSubject,
                    ["shard"] = PlacementHash.ShardForBucket(newBucket, _options.ShardCount),
                    ["homeBucket"] = candidate.HomeBucket,
                },
            };
            return (body, expected);
        }

        private List<(JsonObject Body, JsonObject Expected)> PlanUpdates()
        {
            var updates = new List<(JsonObject, JsonObject)>();
            for (int i = 0; i < _options.Updates; i++)
            {
                Candidate candidate = TakeObservation(null, forTransaction: false);
                int home = PlacementHash.ShardForBucket(candidate.HomeBucket, _options.ShardCount);
                updates.Add(SubjectChange(candidate, PickPatient(OtherShard(home), conditional: false, forTransaction: false), null));
                Count("updates.subjectToOtherShard");
            }

            return updates;
        }

        private List<string> PlanDeletes()
        {
            List<string> free = _patients.Where(p => !_deleted.Contains(p) && !_previousPatients.Contains(p) && !_planned.Contains(p)).ToList();
            for (int i = free.Count - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (free[i], free[j]) = (free[j], free[i]);
            }

            if (free.Count < _options.Deletes)
            {
                throw new InvalidOperationException($"Only {free.Count} patients are untouched; cannot plan {_options.Deletes} deletes.");
            }

            List<string> deletes = free.Take(_options.Deletes).ToList();
            Count("deletes.patients", deletes.Count);
            return deletes;
        }

        private List<(string File, JsonObject Bundle, JsonObject Expected)> PlanBundles()
        {
            var kinds = new List<string>();
            kinds.AddRange(Enumerable.Repeat("fail", _options.Failing));
            kinds.AddRange(Enumerable.Repeat("subject-change", _options.SubjectChanges));
            kinds.AddRange(Enumerable.Repeat("cross-shard-existing", _options.CrossShardExisting));
            kinds.AddRange(Enumerable.Repeat("standard", _options.Transactions - kinds.Count));
            for (int i = kinds.Count - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (kinds[i], kinds[j]) = (kinds[j], kinds[i]);
            }

            var bundles = new List<(string, JsonObject, JsonObject)>();
            int failing = 0;
            for (int i = 0; i < kinds.Count; i++)
            {
                var builder = new BundleBuilder(this, i);
                switch (kinds[i])
                {
                    case "standard":
                        BuildStandard(builder, i);
                        break;
                    case "cross-shard-existing":
                        BuildCrossShardExisting(builder, i);
                        break;
                    case "subject-change":
                        BuildSubjectChange(builder, i);
                        break;
                    default:
                        BuildFailing(builder, failing++);
                        break;
                }

                Count("transactions." + builder.Kind);
                bundles.Add((builder.File, builder.Bundle(), builder.Expected));
            }

            return bundles;
        }

        private void BuildStandard(BundleBuilder b, int index)
        {
            int conditionalShard = index % _options.ShardCount;
            string conditionalTarget = PickPatient(conditionalShard, conditional: true, forTransaction: true);
            string other = PickPatient(OtherShard(conditionalShard), conditional: false, forTransaction: true);
            string conditional = ConditionalFor(conditionalTarget);
            string value = string.Create(CultureInfo.InvariantCulture, $"{_options.Prefix}-txn-{_options.ShardCount}-{index}");

            b.Kind = "standard";
            b.Description = $"New Patient {value} (conditional create) with urn:uuid Encounter and Observation; conditional references to {conditionalTarget} (shard {conditionalShard}); an Observation on {other} (shard {ShardOf(other)}) performed by the new Patient.";
            string patientUrn = b.Add(BundleBuilder.NewPatient(value), note: "new Patient, server-assigned id (shard unknown in advance)");
            string encounterUrn = b.Add(b.Encounter(Ref(patientUrn)), note: "subject = new Patient (urn)");
            b.Add(b.Observation(Ref(patientUrn), encounterUrn, conditional), note: "subject = new Patient (urn), performer = conditional");
            b.Add(b.Observation(Ref(conditional), null, null), note: $"subject = conditional -> Patient/{conditionalTarget}", homeShard: conditionalShard);
            b.Add(b.Observation(Ref("Patient/" + other), null, patientUrn), note: "subject = existing patient on the other shard, performer = new Patient (urn)", homeShard: ShardOf(other));
            b.Conditionals[conditional] = conditionalTarget;
            b.Shards.UnionWith([conditionalShard, ShardOf(other)]);
            b.HasNewPatient = true;
            Count("references.conditional", 2);
            Count("references.urn", 4);
        }

        private void BuildCrossShardExisting(BundleBuilder b, int index)
        {
            int shardA = index % _options.ShardCount;
            int shardB = OtherShard(shardA);
            string x = PickPatient(shardA, conditional: false, forTransaction: true);
            string y = PickPatient(shardB, conditional: false, forTransaction: true);
            string z = PickPatient(shardB, conditional: true, forTransaction: true);
            string conditional = ConditionalFor(z);

            b.Kind = "cross-shard-existing";
            b.Description = $"No new Patient: Encounter and Observation on {x} (shard {shardA}) performed by {y} (shard {shardB}); an Observation on conditional -> {z} (shard {shardB}) performed by {x}.";
            string encounterUrn = b.Add(b.Encounter(Ref("Patient/" + x)), note: "subject = existing patient, shard A", homeShard: shardA);
            b.Add(b.Observation(Ref("Patient/" + x), encounterUrn, "Patient/" + y), note: "subject shard A, performer shard B (pointer on B)", homeShard: shardA);
            b.Add(b.Observation(Ref(conditional), null, "Patient/" + x), note: $"subject = conditional -> Patient/{z} on shard B, performer shard A (pointer on A)", homeShard: shardB);
            b.Conditionals[conditional] = z;
            b.Shards.UnionWith([shardA, shardB]);
            Count("references.conditional");
            Count("references.urn");
        }

        private void BuildSubjectChange(BundleBuilder b, int index)
        {
            Candidate target = TakeObservation(index % _options.ShardCount, forTransaction: true);
            int home = PlacementHash.ShardForBucket(target.HomeBucket, _options.ShardCount);
            int otherShard = OtherShard(home);
            string newSubject = PickPatient(otherShard, conditional: true, forTransaction: true);
            string conditional = ConditionalFor(newSubject);
            (JsonObject body, JsonObject change) = SubjectChange(target, newSubject, b.NextMarker());

            b.Kind = "subject-change";
            b.Description = $"PUT Observation/{target.Id} (home shard {home}) with subject {target.PatientId} -> {newSubject} (shard {otherShard}); a new Observation on conditional -> {newSubject}.";
            b.AddPut(body, null, note: "subject moved to the other shard: keeps its home bucket, gains a pointer", homeShard: home, markerAlreadySet: true);
            b.Add(b.Observation(Ref(conditional), null, null), note: $"subject = conditional -> Patient/{newSubject}", homeShard: otherShard);
            b.Conditionals[conditional] = newSubject;
            b.SubjectChanges.Add(change);
            b.Shards.UnionWith([home, otherShard]);
            Count("references.conditional");
        }

        private void BuildFailing(BundleBuilder b, int failIndex)
        {
            bool preconditionFailed = failIndex % 5 is not (1 or 3);
            int shardB = failIndex % _options.ShardCount;
            int shardA = OtherShard(shardB);
            string a = PickPatient(shardA, conditional: false, forTransaction: true);
            string performer = PickPatient(shardB, conditional: false, forTransaction: true);
            string value = string.Create(CultureInfo.InvariantCulture, $"{_options.Prefix}-fail-{failIndex}");

            b.Kind = preconditionFailed ? "fail-412" : "fail-404";
            b.ExpectedStatus = preconditionFailed ? 412 : 404;
            b.HasNewPatient = true;
            string patientUrn = b.Add(BundleBuilder.NewPatient(value), note: "new Patient (conditional create); must not persist");
            string encounterUrn = b.Add(b.Encounter(Ref("Patient/" + a)), note: "subject shard A; must not persist", homeShard: shardA);
            b.Add(b.Observation(Ref("Patient/" + a), encounterUrn, "Patient/" + performer), note: "subject shard A, performer shard B; neither row nor pointer may persist", homeShard: shardA);
            b.Add(b.Observation(Ref("Patient/" + performer), null, patientUrn), note: "subject shard B, performer = new Patient (urn); must not persist", homeShard: shardB);
            if (failIndex % 2 == 0)
            {
                Candidate moved = TakeObservation(shardA, forTransaction: true);
                string to = PickPatient(shardB, conditional: false, forTransaction: true);
                (JsonObject body, JsonObject change) = SubjectChange(moved, to, b.NextMarker());
                b.AddPut(body, null, note: "valid subject change A -> B; must be rolled back", homeShard: shardA, markerAlreadySet: true);
                change["mustNotPersist"] = true;
                b.SubjectChanges.Add(change);
            }

            JsonObject failing;
            string targetId;
            if (preconditionFailed)
            {
                Candidate target = TakeObservation(shardB, forTransaction: true);
                targetId = target.Id;
                JsonObject body = JsonNode.Parse(target.Line)!.AsObject();
                failing = b.AddPut(body, "W/\"999\"", note: "existing Observation on shard B with a wrong version: 412", homeShard: shardB);
            }
            else
            {
                string subject = PickPatient(shardB, conditional: false, forTransaction: true);
                targetId = string.Create(CultureInfo.InvariantCulture, $"{_options.Prefix}-missing-{failIndex}");
                JsonObject body = b.Observation(Ref("Patient/" + subject), null, null);
                body["id"] = targetId;
                failing = b.AddPut(body, "W/\"1\"", note: "missing Observation whose subject is on shard B, with ifMatch: 404", homeShard: shardB);
            }

            failing["expectedStatus"] = b.ExpectedStatus;
            failing["targetId"] = targetId;
            failing["targetExists"] = preconditionFailed;
            b.Expected["failingEntry"] = failing.DeepClone();
            b.Description = $"Creates on {a} (shard {shardA}) with a pointer to {performer} (shard {shardB}), {(failIndex % 2 == 0 ? "a valid subject change, " : string.Empty)}then PUT Observation/{targetId} on shard {shardB} "
                + (preconditionFailed ? "with ifMatch W/\"999\" (412)." : "that does not exist, with ifMatch W/\"1\" (404).") + " Nothing may persist.";
            b.Shards.UnionWith([shardA, shardB]);
        }

        private async Task WriteNdjsonAsync(string name, IEnumerable<JsonObject> lines, CancellationToken cancellationToken)
        {
            await using Stream stream = await _output.OpenWriteAsync(FileStore.Combine(CrossPatientEnricher.PostloadFolder, name), cancellationToken);
            foreach (JsonObject line in lines)
            {
                await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(line, WriteOptions), cancellationToken);
                stream.WriteByte((byte)'\n');
            }
        }

        private async Task WriteJsonAsync(string name, JsonNode node, JsonSerializerOptions options, CancellationToken cancellationToken)
        {
            await using Stream stream = await _output.OpenWriteAsync(name, cancellationToken);
            await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(node, options), cancellationToken);
        }

        private sealed record Candidate(string Id, string Line, string PatientId, short HomeBucket);

        /// <summary>Builds one transaction bundle and its expectations; every written resource carries a unique marker identifier.</summary>
        private sealed class BundleBuilder
        {
            private readonly PostloadPlanner _planner;
            private readonly int _index;
            private readonly JsonArray _entries = [];
            private readonly JsonArray _expectedEntries = [];
            private int _marker;

            public BundleBuilder(PostloadPlanner planner, int index)
            {
                _planner = planner;
                _index = index;
                File = string.Create(CultureInfo.InvariantCulture, $"{planner._options.Prefix}-txn-{index:D4}.json");
            }

            public string File { get; }

            public string Kind { get; set; }

            public string Description { get; set; }

            public int ExpectedStatus { get; set; } = 200;

            public bool HasNewPatient { get; set; }

            public SortedSet<int> Shards { get; } = [];

            public Dictionary<string, string> Conditionals { get; } = new(StringComparer.Ordinal);

            public List<JsonObject> SubjectChanges { get; } = [];

            public JsonObject Expected { get; } = [];

            public string NextMarker() => string.Create(CultureInfo.InvariantCulture, $"{_planner._options.Prefix}-{_index:D4}-{_marker++}");

            public static JsonObject NewPatient(string value) => new()
            {
                ["resourceType"] = "Patient",
                ["identifier"] = new JsonArray(Identifier(value)),
                ["name"] = new JsonArray(new JsonObject { ["family"] = "Transaction", ["given"] = new JsonArray(value) }),
            };

            public JsonObject Encounter(JsonObject subject) => new()
            {
                ["resourceType"] = "Encounter",
                ["identifier"] = new JsonArray(Identifier(NextMarker())),
                ["status"] = "finished",
                ["class"] = new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/v3-ActCode", ["code"] = "AMB" },
                ["subject"] = subject,
            };

            public JsonObject Observation(JsonObject subject, string encounter, string performer)
            {
                var observation = new JsonObject
                {
                    ["resourceType"] = "Observation",
                    ["identifier"] = new JsonArray(Identifier(NextMarker())),
                    ["status"] = "final",
                    ["code"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://loinc.org", ["code"] = "8302-2" }) },
                    ["subject"] = subject,
                };
                if (encounter != null)
                {
                    observation["encounter"] = Ref(encounter);
                }

                if (performer != null)
                {
                    observation["performer"] = new JsonArray(Ref(performer));
                }

                observation["valueQuantity"] = new JsonObject { ["value"] = 170, ["unit"] = "cm", ["system"] = "http://unitsofmeasure.org", ["code"] = "cm" };
                return observation;
            }

            /// <summary>Adds a POST (a conditional create for Patients) and returns its urn:uuid fullUrl.</summary>
            public string Add(JsonObject resource, string note, int? homeShard = null)
            {
                string urn = _planner.NewUrn();
                string type = resource["resourceType"]!.GetValue<string>();
                var request = new JsonObject { ["method"] = "POST", ["url"] = type };
                JsonObject marker = MarkerOf(resource);
                if (type == "Patient")
                {
                    request["ifNoneExist"] = string.Concat("identifier=", marker["system"]!.GetValue<string>(), "|", marker["value"]!.GetValue<string>());
                }

                _entries.Add(new JsonObject { ["fullUrl"] = urn, ["resource"] = resource, ["request"] = request });
                _expectedEntries.Add(Describe("POST", type, marker, note, homeShard));
                return urn;
            }

            /// <summary>Adds a PUT of <c>{type}/{id}</c> (optionally with <c>ifMatch</c>), marking the body, and returns its expectation.</summary>
            public JsonObject AddPut(JsonObject resource, string ifMatch, string note, int homeShard, bool markerAlreadySet = false)
            {
                if (!markerAlreadySet)
                {
                    if (resource["identifier"] is not JsonArray identifiers)
                    {
                        resource["identifier"] = identifiers = [];
                    }

                    identifiers.Add(Identifier(NextMarker()));
                }

                string url = string.Concat(resource["resourceType"]!.GetValue<string>(), "/", resource["id"]!.GetValue<string>());
                var request = new JsonObject { ["method"] = "PUT", ["url"] = url };
                if (ifMatch != null)
                {
                    request["ifMatch"] = ifMatch;
                }

                _entries.Add(new JsonObject { ["fullUrl"] = url, ["resource"] = resource, ["request"] = request });
                JsonObject expected = Describe("PUT", url, MarkerOf(resource), note, homeShard);
                if (ifMatch != null)
                {
                    expected["ifMatch"] = ifMatch;
                }

                _expectedEntries.Add(expected);
                return expected;
            }

            public JsonObject Bundle()
            {
                Expected["kind"] = Kind;
                Expected["expectedStatus"] = ExpectedStatus;
                Expected["shards"] = new JsonArray(Shards.Select(s => (JsonNode)s).ToArray());
                Expected["newPatient"] = HasNewPatient;
                Expected["description"] = Description;
                Expected["entries"] = _expectedEntries;
                Expected["conditionalTargets"] = new JsonObject(Conditionals.Select(c => KeyValuePair.Create(c.Key, (JsonNode)c.Value)));
                if (SubjectChanges.Count > 0)
                {
                    Expected["subjectChanges"] = new JsonArray(SubjectChanges.Select(c => (JsonNode)c).ToArray());
                }

                return new JsonObject { ["resourceType"] = "Bundle", ["type"] = "transaction", ["entry"] = _entries };
            }

            private static JsonObject MarkerOf(JsonObject resource)
            {
                JsonObject identifier = resource["identifier"]!.AsArray().Select(i => i!.AsObject())
                    .Last(i => i["system"]?.GetValue<string>() == CrossPatientEnricher.TransactionIdentifierSystem);
                return new JsonObject
                {
                    ["resourceType"] = resource["resourceType"]!.GetValue<string>(),
                    ["system"] = identifier["system"]!.GetValue<string>(),
                    ["value"] = identifier["value"]!.GetValue<string>(),
                };
            }

            private static JsonObject Describe(string method, string url, JsonObject marker, string note, int? homeShard)
            {
                var expected = new JsonObject { ["method"] = method, ["url"] = url, ["marker"] = marker, ["note"] = note };
                if (homeShard != null)
                {
                    expected["homeShard"] = homeShard;
                }

                return expected;
            }
        }
    }
}
