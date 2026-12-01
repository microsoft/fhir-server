// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Enrichment;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Partitioning;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading
{
    /// <summary>One applied postload batch: its <c>_postload</c> data and the recorded results on each server.</summary>
    /// <param name="Label">Name used in the log, such as <c>postload1</c>.</param>
    /// <param name="Data">Location whose <c>_postload</c> folder was applied (enrich or postload-plan output).</param>
    /// <param name="Sharded">Results recorded against the sharded server.</param>
    /// <param name="Baseline">Results recorded against the baseline, or null.</param>
    internal sealed record PostloadStage(string Label, IFileStore Data, PostloadResults Sharded, PostloadResults Baseline);

    /// <summary>
    /// Verifies the databases after one or more <c>postload</c> batches, applied in order. The expected routing is the
    /// partitioner's (pre-postload) routing adjusted for what each batch changed: an updated located resource (REST PUT or a
    /// transaction PUT) keeps its home bucket and gets pointers for every patient it now references outside it; a deleted
    /// Patient loses its pointers; transaction-created resources (read back from the server) are placed by the contract.
    /// It also checks that every <c>urn:uuid</c>, conditional and literal reference in a bundle resolved as intended, that
    /// failed transactions (expected ones from <c>_postload/expected.json</c>, and unexpected ones) left nothing behind,
    /// and that no locator or pointer is orphaned. Known orphans from earlier, already-diagnosed failures can be excluded.
    /// </summary>
    internal sealed class PostloadVerifier : IDisposable
    {
        private const int SampleRows = 20;

        private readonly IFileStore _routing;
        private readonly IReadOnlyList<PostloadStage> _stages;
        private readonly List<(string Type, string Id)> _knownOrphans;
        private readonly TextWriter _log;
        private readonly ResourcePlacer _placer = new();
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(2) };

        public PostloadVerifier(IFileStore routing, IReadOnlyList<PostloadStage> stages, IReadOnlyCollection<string> knownOrphans, TextWriter log)
        {
            _routing = routing ?? throw new ArgumentNullException(nameof(routing));
            _stages = stages is { Count: > 0 } ? stages : throw new ArgumentException("At least one postload stage is required.", nameof(stages));
            _knownOrphans = (knownOrphans ?? []).Select(k => (TypeOf(k), IdOf(k))).ToList();
            _log = log ?? TextWriter.Null;
        }

        /// <summary>
        /// Gets the orphan cleanup watchdog's grace period. Pointer adds are written before the resource and outside the
        /// transaction (ADR 2611 §1), so a spare pointer younger than this is allowed; an older one should have been removed.
        /// </summary>
        public TimeSpan PointerGrace { get; init; } = TimeSpan.FromHours(1);

        public void Dispose() => _http.Dispose();

        public async Task<int> RunAsync(string shardTemplate, string baselineConnection, CancellationToken cancellationToken)
        {
            var verifier = new ShardVerifier(_routing, _log);
            IReadOnlyList<PartitionManifest> manifests = await verifier.ReadManifestsAsync(cancellationToken);
            var state = new ExpectedState(manifests[0].ShardCount);
            int problems = 0;

            // Home buckets of pre-existing resources that any batch updates (REST PUT or transaction PUT).
            var candidates = new HashSet<string>(StringComparer.Ordinal);
            foreach (PostloadStage stage in _stages)
            {
                candidates.UnionWith(stage.Sharded.Requests.Where(r => r.Step == "update").Select(r => r.Key));
                foreach (PostloadRequestResult transaction in stage.Sharded.Requests.Where(r => r.Step == "transaction"))
                {
                    JsonElement bundle = await ReadBundleAsync(stage.Data, transaction.Key, cancellationToken);
                    candidates.UnionWith(bundle.GetProperty("entry").EnumerateArray()
                        .Select(e => e.GetProperty("request"))
                        .Where(r => r.GetProperty("method").GetString() == "PUT")
                        .Select(r => r.GetProperty("url").GetString().Split('?')[0]));
                }
            }

            foreach ((string key, short bucket) in await ReadLocatorBucketsAsync(state.ShardCount, candidates, cancellationToken))
            {
                state.Homes[key] = bucket;
            }

            foreach (PostloadStage stage in _stages)
            {
                problems += await ApplyStageAsync(stage, state, cancellationToken);
            }

            _log.WriteLine($"Expected changes over {_stages.Count} batch(es): {state.Removed.Count} keys with re-derived pointers, {state.Locators.Count} locators and {state.Pointers.Count} pointers added, {state.Homed.Count} written resources whose bucket is checked.");

            if (shardTemplate != null)
            {
                for (int shard = 0; shard < state.ShardCount; shard++)
                {
                    string connectionString = RoutingBackfill.ShardConnectionString(shardTemplate, shard);
                    int s = shard;
                    VerifyResult result = await VerifyShardAsync(
                        connectionString,
                        shard,
                        manifests,
                        state.Removed.Select(k => (TypeOf(k), IdOf(k))).ToList(),
                        state.Locators.Where(l => l.Shard == s).Select(l => (l.Type, l.Id, l.Bucket)).ToList(),
                        state.Pointers.Where(p => p.Shard == s).Select(p => (p.PatientId, p.Type, p.Id, p.HomeBucket)).ToList(),
                        state.CountDelta.Where(c => c.Key.Shard == s).ToDictionary(c => c.Key.Type, c => c.Value, StringComparer.Ordinal),
                        state.Homed.Where(h => PlacementHash.ShardForBucket(h.Value, state.ShardCount) == s).Select(h => (TypeOf(h.Key), IdOf(h.Key), h.Value)).ToList(),
                        cancellationToken);
                    verifier.Print(result);
                    problems += result.Problems;
                }

                problems += await CheckOrphansAsync(shardTemplate, state.ShardCount, state.Origins, cancellationToken);
            }

            if (baselineConnection != null)
            {
                VerifyResult result = await VerifyBaselineAsync(baselineConnection, manifests, state.BaselineDelta, cancellationToken);
                verifier.Print(result);
                problems += result.Problems;
            }

            _log.WriteLine(problems == 0 ? "After-postload verify: OK" : $"After-postload verify: {problems} problem(s)");
            return problems;
        }

        internal static (string Type, string Id) ParseLocation(string location)
        {
            string path = Uri.TryCreate(location, UriKind.Absolute, out Uri uri) ? uri.AbsolutePath : location;
            string[] segments = path.Trim('/').Split('/');
            int history = Array.IndexOf(segments, "_history");
            int end = history >= 0 ? history : segments.Length;
            if (end < 2)
            {
                throw new FormatException($"Unexpected location '{location}'.");
            }

            return (segments[end - 2], segments[end - 1]);
        }

        private static string TypeOf(string key) => key[..key.IndexOf('/', StringComparison.Ordinal)];

        private static string IdOf(string key) => key[(key.IndexOf('/', StringComparison.Ordinal) + 1)..];

        private static void Add<TKey>(Dictionary<TKey, long> counts, TKey key, long value) => counts[key] = counts.GetValueOrDefault(key) + value;

        private static void Check(SortedDictionary<string, (int Ok, int Failed)> checks, string name, bool ok)
        {
            (int o, int f) = checks.GetValueOrDefault(name);
            checks[name] = ok ? (o + 1, f) : (o, f + 1);
        }

        private static bool HasIdentifier(JsonElement resource, string system, string value) =>
            resource.TryGetProperty("identifier", out JsonElement identifiers)
            && identifiers.EnumerateArray().Any(i =>
                i.TryGetProperty("system", out JsonElement s) && string.Equals(s.GetString(), system, StringComparison.Ordinal)
                && i.TryGetProperty("value", out JsonElement v) && string.Equals(v.GetString(), value, StringComparison.Ordinal));

        /// <summary>Every marker identifier (<see cref="CrossPatientEnricher.TransactionIdentifierSystem"/>) a bundle writes, as (type, system, value).</summary>
        private static List<(string Type, string System, string Value)> Markers(JsonElement bundle) =>
            bundle.GetProperty("entry").EnumerateArray()
                .Select(e => e.GetProperty("resource"))
                .SelectMany(r => r.TryGetProperty("identifier", out JsonElement ids) && ids.ValueKind == JsonValueKind.Array
                    ? ids.EnumerateArray()
                        .Where(i => i.TryGetProperty("system", out JsonElement s) && s.GetString() == CrossPatientEnricher.TransactionIdentifierSystem)
                        .Select(i => (r.GetProperty("resourceType").GetString(), CrossPatientEnricher.TransactionIdentifierSystem, i.GetProperty("value").GetString()))
                    : [])
                .ToList();

        private static string IdentifierQuery(string type, string system, string value) =>
            string.Concat(type, "?identifier=", Uri.EscapeDataString(system), "|", Uri.EscapeDataString(value));

        private static async Task<bool> ExistsAsync(IFileStore store, string name, CancellationToken cancellationToken)
        {
            await foreach (StoredFile file in store.ListAsync(name, cancellationToken))
            {
                if (file.Name == name)
                {
                    return true;
                }
            }

            return false;
        }

        private static async Task<Dictionary<string, JsonElement>> ReadUpdatesAsync(IFileStore store, CancellationToken cancellationToken)
        {
            var updates = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            string name = FileStore.Combine(CrossPatientEnricher.PostloadFolder, "updates.ndjson");
            if (!await ExistsAsync(store, name, cancellationToken))
            {
                return updates;
            }

            await using Stream stream = await store.OpenReadAsync(name, cancellationToken);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            for (string line = await reader.ReadLineAsync(cancellationToken); line != null; line = await reader.ReadLineAsync(cancellationToken))
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    JsonElement resource = JsonElement.Parse(line);
                    updates[string.Concat(resource.GetProperty("resourceType").GetString(), "/", resource.GetProperty("id").GetString())] = resource;
                }
            }

            return updates;
        }

        private static async Task<JsonObject> ReadExpectedAsync(IFileStore store, CancellationToken cancellationToken)
        {
            string name = FileStore.Combine(CrossPatientEnricher.PostloadFolder, PostloadPlanner.ExpectedFileName);
            if (!await ExistsAsync(store, name, cancellationToken))
            {
                return null;
            }

            await using Stream stream = await store.OpenReadAsync(name, cancellationToken);
            return (await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken))?.AsObject();
        }

        private static async Task<JsonElement> ReadBundleAsync(IFileStore store, string fileName, CancellationToken cancellationToken)
        {
            await using Stream stream = await store.OpenReadAsync(FileStore.Combine(CrossPatientEnricher.PostloadFolder, "transactions", fileName), cancellationToken);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            return document.RootElement.Clone();
        }

        /// <summary>Reads the routing's locator bucket for each key (the home bucket an update must keep).</summary>
        private async Task<Dictionary<string, short>> ReadLocatorBucketsAsync(int shardCount, HashSet<string> keys, CancellationToken cancellationToken)
        {
            var buckets = new Dictionary<string, short>(StringComparer.Ordinal);
            for (int shard = 0; shard < shardCount; shard++)
            {
                await foreach (StoredFile file in _routing.ListAsync(FileStore.Combine(Partitioner.ShardFolder(shard), Partitioner.RoutingFolder), cancellationToken))
                {
                    if (!file.Name[(file.Name.LastIndexOf('/', StringComparison.Ordinal) + 1)..].StartsWith(Partitioner.LocatorTable + "-", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    await using Stream stream = await _routing.OpenReadAsync(file.Name, cancellationToken);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    for (string line = await reader.ReadLineAsync(cancellationToken); line != null; line = await reader.ReadLineAsync(cancellationToken))
                    {
                        string[] parts = line.Split('\t');
                        if (parts.Length == 3 && keys.Contains(string.Concat(parts[0], "/", parts[1])))
                        {
                            buckets[string.Concat(parts[0], "/", parts[1])] = short.Parse(parts[2], CultureInfo.InvariantCulture);
                        }
                    }
                }
            }

            return buckets;
        }

        /// <summary>Applies one batch's recorded results to the expected state and checks its transactions.</summary>
        private async Task<int> ApplyStageAsync(PostloadStage stage, ExpectedState state, CancellationToken cancellationToken)
        {
            int problems = 0;
            JsonObject plan = await ReadExpectedAsync(stage.Data, cancellationToken);
            Dictionary<string, JsonElement> updates = await ReadUpdatesAsync(stage.Data, cancellationToken);
            _log.WriteLine($"Batch {stage.Label}{(plan == null ? string.Empty : $" (plan {plan["prefix"]})")}:");

            foreach (PostloadRequestResult failed in stage.Sharded.Requests.Where(r => r.Step != "transaction" && !r.Succeeded)
                .Concat(stage.Baseline?.Requests.Where(r => r.Step != "transaction" && !r.Succeeded) ?? []))
            {
                problems++;
                _log.WriteLine($"  {failed.Step} {failed.Key} failed with {failed.Status}: {failed.Error}");
            }

            int updated = 0;
            foreach (PostloadRequestResult update in stage.Sharded.Requests.Where(r => r.Step == "update" && r.Succeeded))
            {
                problems += ApplyUpdate(state, update.Key, updates[update.Key], $"{stage.Label} update") ? 0 : 1;
                updated++;
            }

            int deleted = 0;
            foreach (PostloadRequestResult delete in stage.Sharded.Requests.Where(r => r.Step == "delete" && r.Succeeded))
            {
                string patientId = IdOf(delete.Key);
                state.ReplacePointers(delete.Key, []);
                state.Homed.Remove(delete.Key);
                Add(state.CountDelta, (PlacementHash.ShardForBucket(PlacementHash.BucketForPatient(patientId), state.ShardCount), "Patient"), -1);
                deleted++;
            }

            var checks = new SortedDictionary<string, (int Ok, int Failed)>(StringComparer.Ordinal);
            var headerAgreement = new SortedDictionary<string, int>(StringComparer.Ordinal);
            int created = 0, transactionUpdates = 0, expectedFailures = 0;
            foreach (PostloadRequestResult transaction in stage.Sharded.Requests.Where(r => r.Step == "transaction"))
            {
                JsonElement bundle = await ReadBundleAsync(stage.Data, transaction.Key, cancellationToken);
                JsonObject expectation = plan?["transactions"]?[transaction.Key]?.AsObject();
                int expectedStatus = expectation?["expectedStatus"]?.GetValue<int>() ?? 200;
                PostloadRequestResult twin = stage.Baseline?.Requests.FirstOrDefault(r => r.Step == "transaction" && string.Equals(r.Key, transaction.Key, StringComparison.Ordinal));
                if (expectedStatus is < 200 or >= 300)
                {
                    expectedFailures++;
                    problems += await CheckExpectedFailureAsync(stage, bundle, expectation, transaction, twin, cancellationToken);
                    if (!transaction.Succeeded)
                    {
                        continue;
                    }
                }
                else
                {
                    if (twin is { Succeeded: false })
                    {
                        problems++;
                        _log.WriteLine($"  {transaction.Key}: failed on the baseline with {twin.Status}: {twin.Error}");
                    }

                    if (!transaction.Succeeded)
                    {
                        problems += await CheckFailedTransactionAsync(stage, bundle, transaction, cancellationToken);
                        continue;
                    }
                }

                List<WrittenResource> resources = await CheckTransactionAsync(stage, bundle, expectation, transaction, twin, checks, cancellationToken);
                var written = new HashSet<int>();
                var homes = new HashSet<int>();
                foreach (WrittenResource resource in resources)
                {
                    ResourcePlacement placement = resource.Placement;
                    string origin = $"{stage.Label} {transaction.Key}";
                    if (!resource.Created)
                    {
                        problems += ApplyUpdate(state, resource.Key, resource.Resource, origin) ? 0 : 1;
                        if (state.Homes.TryGetValue(resource.Key, out short updatedHome))
                        {
                            homes.Add(PlacementHash.ShardForBucket(updatedHome, state.ShardCount));
                        }

                        written.UnionWith(homes);
                        written.UnionWith(state.Pointers.Where(p => p.Type == placement.ResourceType && p.Id == placement.ResourceId).Select(p => p.Shard));
                        transactionUpdates++;
                        continue;
                    }

                    int home = PlacementHash.ShardForBucket(placement.HomeBucket, state.ShardCount);
                    homes.Add(home);
                    written.Add(home);
                    Add(state.CountDelta, (home, placement.ResourceType), 1);
                    state.Homes[resource.Key] = placement.HomeBucket;
                    state.Homed[resource.Key] = placement.HomeBucket;
                    state.Origins[resource.Key] = origin;
                    if (placement.NeedsLocator)
                    {
                        int locatorShard = PlacementHash.ShardForBucket(PlacementHash.BucketForResource(placement.ResourceType, placement.ResourceId), state.ShardCount);
                        written.Add(locatorShard);
                        state.Locators.Add((locatorShard, placement.ResourceType, placement.ResourceId, placement.HomeBucket));
                    }

                    foreach (string patientId in placement.PointerPatientIds())
                    {
                        short bucket = PlacementHash.BucketForPatient(patientId);
                        if (bucket != placement.HomeBucket)
                        {
                            int pointerShard = PlacementHash.ShardForBucket(bucket, state.ShardCount);
                            written.Add(pointerShard);
                            state.Pointers.Add((pointerShard, patientId, placement.ResourceType, placement.ResourceId, placement.HomeBucket));
                        }
                    }

                    created++;
                }

                string header = transaction.TransactionShards ?? "(absent)";
                string agreement = $"header {header}; predicted {homes.Count} shard(s) with resources, {written.Count} with any row (resource, locator or pointer)";
                headerAgreement[agreement] = headerAgreement.GetValueOrDefault(agreement) + 1;
            }

            foreach ((string check, (int ok, int failed)) in checks)
            {
                _log.WriteLine($"  {check,-64} ok {ok,4}, failed {failed,4}");
                problems += failed > 0 ? 1 : 0;
            }

            foreach ((string agreement, int count) in headerAgreement)
            {
                _log.WriteLine($"  x-ms-sharding-transaction-shards: {agreement}: {count} transaction(s)");
            }

            // Baseline counts: what each recorded request actually created or deleted there.
            foreach (PostloadRequestResult request in (stage.Baseline ?? stage.Sharded).Requests.Where(r => r.Succeeded))
            {
                if (request.Step == "delete")
                {
                    Add(state.BaselineDelta, "Patient", -1);
                }
                else if (request.Step == "transaction")
                {
                    foreach (PostloadEntryResult entry in request.Entries.Where(e => e.Status?.StartsWith("201", StringComparison.Ordinal) == true))
                    {
                        Add(state.BaselineDelta, ParseLocation(entry.Location).Type, 1);
                    }
                }
            }

            _log.WriteLine($"  {updated} updates, {deleted} Patient deletes, {created} transaction creates, {transactionUpdates} transaction updates, {expectedFailures} expected failures.");
            return problems;
        }

        /// <summary>An update keeps the resource's home bucket; its pointers are re-derived from the new content.</summary>
        private bool ApplyUpdate(ExpectedState state, string key, JsonElement resource, string origin)
        {
            if (!state.Homes.TryGetValue(key, out short home))
            {
                _log.WriteLine($"  {key}: updated, but neither the routing nor an earlier batch has a home bucket for it.");
                return false;
            }

            ResourcePlacement placement = _placer.Place(resource);
            state.ReplacePointers(
                key,
                placement.CompartmentPatientIds.Concat(placement.ExternalPatientIds).Distinct(StringComparer.Ordinal)
                    .Select(p => (Patient: p, Bucket: PlacementHash.BucketForPatient(p)))
                    .Where(p => p.Bucket != home)
                    .Select(p => ((int)PlacementHash.ShardForBucket(p.Bucket, state.ShardCount), p.Patient, placement.ResourceType, placement.ResourceId, home)));
            state.Homed[key] = home;
            state.Origins[key] = origin;
            return true;
        }

        private async Task<(HttpStatusCode Status, JsonElement? Resource)> GetAsync(Uri server, string type, string id, CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await _http.GetAsync(new Uri(server, string.Concat(type, "/", Uri.EscapeDataString(id))), cancellationToken);
            return (response.StatusCode, response.IsSuccessStatusCode ? JsonElement.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) : null);
        }

        private async Task<int> SearchCountAsync(Uri server, string query, CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await _http.GetAsync(new Uri(server, query + "&_summary=count"), cancellationToken);
            using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return response.IsSuccessStatusCode && document.RootElement.TryGetProperty("total", out JsonElement total) ? total.GetInt32() : -1;
        }

        /// <summary>No marker identifier the bundle writes may be found on <paramref name="server"/>.</summary>
        private async Task<(int Found, List<string> Details)> FindMarkersAsync(Uri server, JsonElement bundle, CancellationToken cancellationToken)
        {
            var details = new List<string>();
            int found = 0;
            foreach ((string type, string system, string value) in Markers(bundle))
            {
                int count = await SearchCountAsync(server, IdentifierQuery(type, system, value), cancellationToken);
                if (count != 0)
                {
                    found++;
                    details.Add($"{type}?identifier=…|{value} finds {count}");
                }
            }

            return (found, details);
        }

        /// <summary>An unplanned failure: every marker identifier the bundle writes must be absent (nothing committed).</summary>
        private async Task<int> CheckFailedTransactionAsync(PostloadStage stage, JsonElement bundle, PostloadRequestResult transaction, CancellationToken cancellationToken)
        {
            (int found, List<string> details) = await FindMarkersAsync(new Uri(stage.Sharded.Server), bundle, cancellationToken);
            _log.WriteLine($"  {transaction.Key}: failed with {transaction.Status} ({transaction.ElapsedMs} ms, retries {transaction.TransactionRetries ?? "-"}): {transaction.Error}");
            _log.WriteLine($"    {Markers(bundle).Count} marker identifiers searched on the sharded server, {found} found{(found == 0 ? " (nothing committed)" : ": " + string.Join("; ", details))}.");
            return 1 + (found == 0 ? 0 : 1);
        }

        /// <summary>
        /// A planned failure: both servers must return the planned status, no marker identifier may be found, rolled-back
        /// subject changes must keep their old subject, and a missing PUT target must still be missing.
        /// </summary>
        private async Task<int> CheckExpectedFailureAsync(PostloadStage stage, JsonElement bundle, JsonObject expectation, PostloadRequestResult transaction, PostloadRequestResult twin, CancellationToken cancellationToken)
        {
            int problems = 0;
            int expectedStatus = expectation["expectedStatus"]!.GetValue<int>();
            JsonObject failing = expectation["failingEntry"]?.AsObject();
            foreach ((string label, PostloadRequestResult result, string server) in new[] { ("sharded", transaction, stage.Sharded.Server), ("baseline", twin, stage.Baseline?.Server) })
            {
                if (result == null)
                {
                    continue;
                }

                var uri = new Uri(server);
                var notes = new List<string>();
                bool statusOk = result.Status == expectedStatus;
                problems += statusOk ? 0 : 1;
                notes.Add($"status {result.Status} (expected {expectedStatus}){(statusOk ? string.Empty : " MISMATCH")}");
                if (!result.Succeeded)
                {
                    (int found, List<string> details) = await FindMarkersAsync(uri, bundle, cancellationToken);
                    problems += found == 0 ? 0 : 1;
                    notes.Add($"{Markers(bundle).Count} markers, {found} found{(found == 0 ? string.Empty : ": " + string.Join("; ", details))}");

                    foreach (JsonNode change in expectation["subjectChanges"]?.AsArray() ?? [])
                    {
                        string key = change!["key"]!.GetValue<string>();
                        (HttpStatusCode status, JsonElement? current) = await GetAsync(uri, TypeOf(key), IdOf(key), cancellationToken);
                        string subject = current is JsonElement c ? JsonReferences.ValueAt(c, "subject/reference") : null;
                        bool kept = subject == "Patient/" + change["oldSubject"]!.GetValue<string>();
                        problems += kept ? 0 : 1;
                        notes.Add($"{key} subject {subject ?? ((int)status).ToString(CultureInfo.InvariantCulture)}{(kept ? " (rolled back)" : " NOT ROLLED BACK")}");
                    }

                    if (failing != null)
                    {
                        string url = failing["url"]!.GetValue<string>();
                        (HttpStatusCode status, JsonElement? _) = await GetAsync(uri, TypeOf(url), IdOf(url), cancellationToken);
                        bool exists = failing["targetExists"]!.GetValue<bool>();
                        bool ok = exists ? status == HttpStatusCode.OK : status == HttpStatusCode.NotFound;
                        problems += ok ? 0 : 1;
                        notes.Add($"GET {url} -> {(int)status}{(ok ? string.Empty : $" (expected {(exists ? 200 : 404)})")}");
                    }
                }
                else
                {
                    notes.Add("UNEXPECTED SUCCESS; checked as a successful transaction");
                }

                _log.WriteLine($"  {transaction.Key} [{expectation["kind"]}] {label}: {string.Join("; ", notes)}");
            }

            return problems;
        }

        /// <summary>
        /// Reads back every entry of a successful transaction and checks each <c>reference</c> in the request: urn:uuid ones
        /// must point at the entry they name, conditional ones at the (planned) Patient with the identifier (and the same
        /// Patient as on the baseline), and literal ones must be unchanged.
        /// </summary>
        private async Task<List<WrittenResource>> CheckTransactionAsync(
            PostloadStage stage,
            JsonElement bundle,
            JsonObject expectation,
            PostloadRequestResult transaction,
            PostloadRequestResult twin,
            SortedDictionary<string, (int Ok, int Failed)> checks,
            CancellationToken cancellationToken)
        {
            var server = new Uri(stage.Sharded.Server);
            JsonElement[] entries = bundle.GetProperty("entry").EnumerateArray().ToArray();

            // Both servers omit response.location on a 200 update, so only creates must carry one.
            Check(
                checks,
                "every entry 2xx, creates with a location",
                transaction.Entries.Count == entries.Length && transaction.Entries.All(e => e.Status?.StartsWith('2', StringComparison.Ordinal) == true && (e.Location != null || !e.Status.StartsWith("201", StringComparison.Ordinal))));

            var resources = new List<WrittenResource>();
            var read = new JsonElement?[entries.Length];
            var locations = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < Math.Min(entries.Length, transaction.Entries.Count); i++)
            {
                PostloadEntryResult result = transaction.Entries[i];
                JsonElement request = entries[i].GetProperty("request");
                string method = request.GetProperty("method").GetString();
                string location = result.Location ?? (method == "PUT" ? request.GetProperty("url").GetString().Split('?')[0] : null);
                if (location == null)
                {
                    continue;
                }

                (string type, string id) = ParseLocation(location);
                string key = string.Concat(type, "/", id);
                bool created = result.Status?.StartsWith("201", StringComparison.Ordinal) == true;
                if (entries[i].TryGetProperty("fullUrl", out JsonElement fullUrl))
                {
                    locations[fullUrl.GetString()] = key;
                }

                if (method == "PUT")
                {
                    Check(checks, "PUT entry location is its request URL", key == request.GetProperty("url").GetString().Split('?')[0]);
                    Check(checks, "PUT of an existing resource returns 200", !created);
                }
                else if (method == "POST")
                {
                    Check(checks, "POST entry creates (201)", created);
                }

                (HttpStatusCode _, JsonElement? resource) = await GetAsync(server, type, id, cancellationToken);
                Check(checks, "written resource readable by id", resource != null);
                if (resource is JsonElement value)
                {
                    read[i] = value;
                    resources.Add(new WrittenResource(key, _placer.Place(value), created, value));
                }
            }

            var conditionalTargets = new Dictionary<string, bool>(StringComparer.Ordinal);
            for (int i = 0; i < entries.Length; i++)
            {
                if (read[i] is not JsonElement actual)
                {
                    continue;
                }

                foreach ((string path, string reference) in JsonReferences.Walk(entries[i].GetProperty("resource")))
                {
                    string value = JsonReferences.ValueAt(actual, path);
                    if (reference.StartsWith("urn:uuid:", StringComparison.Ordinal))
                    {
                        Check(checks, "urn:uuid references resolved to the named entry", locations.TryGetValue(reference, out string target) && value == target);
                    }
                    else if (reference.StartsWith("Patient?", StringComparison.Ordinal))
                    {
                        bool resolved = ResourcePlacer.TryGetLocalPatientId(value, out string patientId) && value == "Patient/" + patientId;
                        Check(checks, "conditional references resolved to Patient/{id}", resolved);
                        if (!resolved)
                        {
                            continue;
                        }

                        if (expectation?["conditionalTargets"]?[reference]?.GetValue<string>() is string planned)
                        {
                            Check(checks, "conditional resolved to the planned Patient", planned == patientId);
                        }

                        if (!conditionalTargets.TryGetValue(patientId, out bool hasIdentifier))
                        {
                            (string system, string identifier) = JsonReferences.ParseConditional(reference);
                            (HttpStatusCode _, JsonElement? patient) = await GetAsync(server, "Patient", patientId, cancellationToken);
                            conditionalTargets[patientId] = hasIdentifier = patient is JsonElement p && HasIdentifier(p, system, identifier);
                        }

                        Check(checks, "conditional target has the queried identifier", hasIdentifier);
                        if (twin is { Succeeded: true } && i < twin.Entries.Count && twin.Entries[i].Location != null)
                        {
                            (string type, string id) = ParseLocation(twin.Entries[i].Location);
                            (HttpStatusCode _, JsonElement? baseline) = await GetAsync(new Uri(stage.Baseline.Server), type, id, cancellationToken);
                            Check(checks, "conditional resolves to the same Patient as the baseline", baseline is JsonElement b && JsonReferences.ValueAt(b, path) == value);
                        }
                    }
                    else
                    {
                        Check(checks, "literal references unchanged", value == reference);
                    }
                }
            }

            return resources;
        }

        private async Task<VerifyResult> VerifyShardAsync(
            string connectionString,
            int shard,
            IReadOnlyList<PartitionManifest> manifests,
            List<(string Type, string Id)> removeKeys,
            List<(string Type, string Id, short Bucket)> addLocators,
            List<(string PatientId, string Type, string Id, short HomeBucket)> addPointers,
            Dictionary<string, long> countDelta,
            List<(string Type, string Id, short Bucket)> homedHere,
            CancellationToken cancellationToken)
        {
            int shardCount = manifests[0].ShardCount;
            string target = Partitioner.ShardFolder(shard);
            var lines = new List<string>();
            int problems = 0;

            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            Dictionary<string, long> expected = ShardVerifier.ExpectedTypes(manifests, target);
            foreach ((string type, long delta) in countDelta)
            {
                expected[type] = expected.GetValueOrDefault(type) + delta;
            }

            List<(string Type, int Shard, long Count)> actual = await ShardVerifier.ReadCountsAsync(connection, shardCount, cancellationToken);
            problems += ShardVerifier.CompareCounts(expected, actual, lines);
            long nullBucket = actual.Where(a => a.Shard < 0).Sum(a => a.Count);
            long misplaced = actual.Where(a => a.Shard >= 0 && a.Shard != shard && !PlacementRules.ReplicatedTypes.Contains(a.Type)).Sum(a => a.Count);
            lines.Add($"Resource.BucketId: {nullBucket:N0} null, {misplaced:N0} non-replicated rows whose bucket maps to another shard.");
            problems += (nullBucket > 0 ? 1 : 0) + (misplaced > 0 ? 1 : 0);

            // Resources postload created or updated: the current row's BucketId must be the contract's (or the kept) home bucket.
            if (homedHere.Count > 0)
            {
                await RoutingBackfill.ExecuteAsync(connection, RoutingBackfill.CreateStageSql("#Homed", isLocator: true), cancellationToken);
                await BulkAsync(connection, "#Homed", ["ResourceType", "ResourceId", "Bucket"], homedHere.Select(h => new object[] { h.Type, h.Id, h.Bucket }), cancellationToken);
                const string wrongSql = """
                    SELECT COUNT_BIG(*) FROM #Homed c
                    WHERE NOT EXISTS (SELECT 1 FROM dbo.Resource r JOIN dbo.ResourceType rt ON rt.ResourceTypeId = r.ResourceTypeId
                                      WHERE rt.Name = c.ResourceType AND r.ResourceId = c.ResourceId AND r.IsHistory = 0 AND r.BucketId = c.Bucket)
                    """;
                long wrong = await ScalarAsync(connection, wrongSql, cancellationToken);
                lines.Add($"Resources created or updated by postload, homed here: {homedHere.Count}, {wrong} without a current row in the expected bucket.");
                problems += wrong > 0 ? 1 : 0;
            }

            // Known orphans (already-diagnosed rows from an earlier failure) are left out of the actual side of the diffs.
            await RoutingBackfill.ExecuteAsync(connection, "DROP TABLE IF EXISTS #KnownOrphans; CREATE TABLE #KnownOrphans (ResourceType varchar(64) COLLATE Latin1_General_100_CS_AS NOT NULL, ResourceId varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL)", cancellationToken);
            await BulkAsync(connection, "#KnownOrphans", ["ResourceType", "ResourceId"], _knownOrphans.Select(k => new object[] { k.Type, k.Id }), cancellationToken);
            if (_knownOrphans.Count > 0)
            {
                const string knownSql = """
                    SELECT (SELECT COUNT_BIG(*) FROM dbo.ResourceLocator l JOIN dbo.ResourceType rt ON rt.ResourceTypeId = l.ResourceTypeId
                            JOIN #KnownOrphans k ON k.ResourceType = rt.Name AND k.ResourceId = l.ResourceId)
                         + (SELECT COUNT_BIG(*) FROM dbo.CompartmentPointer p JOIN dbo.ResourceType rt ON rt.ResourceTypeId = p.ResourceTypeId
                            JOIN #KnownOrphans k ON k.ResourceType = rt.Name AND k.ResourceId = p.ResourceId)
                    """;
                lines.Add($"Known orphans excluded: {await ScalarAsync(connection, knownSql, cancellationToken)} locator/pointer row(s) still present here for the {_knownOrphans.Count} listed key(s).");
            }

            // Expected routing = partitioner routing, minus the pointers of updated/deleted resources, plus the re-derived ones.
            var stager = new RoutingBackfill(_routing, TextWriter.Null);
            await RoutingBackfill.ExecuteAsync(connection, RoutingBackfill.CreateStageSql("#ExpectedLocator", isLocator: true), cancellationToken);
            await RoutingBackfill.ExecuteAsync(connection, RoutingBackfill.CreateStageSql("#ExpectedPointer", isLocator: false), cancellationToken);
            await foreach (StoredFile file in _routing.ListAsync(FileStore.Combine(target, Partitioner.RoutingFolder), cancellationToken))
            {
                string name = file.Name[(file.Name.LastIndexOf('/', StringComparison.Ordinal) + 1)..];
                if (name.StartsWith(Partitioner.LocatorTable + "-", StringComparison.Ordinal))
                {
                    await stager.StageAsync(connection, file.Name, isLocator: true, "#ExpectedLocator", cancellationToken);
                }
                else if (name.StartsWith(Partitioner.PointerTable + "-", StringComparison.Ordinal))
                {
                    await stager.StageAsync(connection, file.Name, isLocator: false, "#ExpectedPointer", cancellationToken);
                }
            }

            await RoutingBackfill.ExecuteAsync(connection, "DROP TABLE IF EXISTS #Touched; CREATE TABLE #Touched (ResourceType varchar(64) COLLATE Latin1_General_100_CS_AS NOT NULL, ResourceId varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL)", cancellationToken);
            await BulkAsync(connection, "#Touched", ["ResourceType", "ResourceId"], removeKeys.Select(k => new object[] { k.Type, k.Id }), cancellationToken);
            long removed = await RoutingBackfill.ExecuteAsync(connection, "DELETE e FROM #ExpectedPointer e JOIN #Touched t ON t.ResourceType = e.ResourceType AND t.ResourceId = e.ResourceId", cancellationToken);
            await BulkAsync(connection, "#ExpectedLocator", ["ResourceType", "ResourceId", "Bucket"], addLocators.Select(l => new object[] { l.Type, l.Id, l.Bucket }), cancellationToken);
            await BulkAsync(connection, "#ExpectedPointer", ["PatientId", "ResourceType", "ResourceId", "HomeBucket"], addPointers.Select(p => new object[] { p.PatientId, p.Type, p.Id, p.HomeBucket }), cancellationToken);
            lines.Add($"Expected routing adjusted: {removed:N0} pre-postload pointers of updated/deleted resources removed, {addLocators.Count:N0} locators and {addPointers.Count:N0} pointers added.");

            problems += await DiffAsync(
                connection,
                "ResourceLocator",
                "SELECT ResourceType, ResourceId, CAST(Bucket AS varchar(8)) AS Bucket FROM #ExpectedLocator",
                "SELECT rt.Name AS ResourceType, l.ResourceId, CAST(l.Bucket AS varchar(8)) AS Bucket FROM dbo.ResourceLocator l JOIN dbo.ResourceType rt ON rt.ResourceTypeId = l.ResourceTypeId WHERE NOT EXISTS (SELECT 1 FROM #KnownOrphans k WHERE k.ResourceType = rt.Name AND k.ResourceId = l.ResourceId)",
                lines,
                cancellationToken);
            problems += await DiffPointersAsync(connection, lines, cancellationToken);

            return new VerifyResult(target + " (after postload)", problems, lines);
        }

        /// <summary>
        /// Pointers ⊇ memberships: a missing pointer is a failure, a spare one is allowed. Spare rows younger than
        /// <see cref="PointerGrace"/> are expected (e.g. left by a rolled-back write); older ones are listed, since the
        /// watchdog should have removed them, but are not counted as failures. Known orphans are excluded as before.
        /// </summary>
        private async Task<int> DiffPointersAsync(SqlConnection connection, List<string> lines, CancellationToken cancellationToken)
        {
            const string expectedSql = "SELECT PatientId, ResourceType, ResourceId, CAST(HomeBucket AS varchar(8)) AS HomeBucket FROM #ExpectedPointer";
            const string actualSql = "SELECT p.PatientId, rt.Name AS ResourceType, p.ResourceId, CAST(p.HomeBucket AS varchar(8)) AS HomeBucket FROM dbo.CompartmentPointer p JOIN dbo.ResourceType rt ON rt.ResourceTypeId = p.ResourceTypeId WHERE NOT EXISTS (SELECT 1 FROM #KnownOrphans k WHERE k.ResourceType = rt.Name AND k.ResourceId = p.ResourceId)";
            int problems = await DiffAsync(connection, "CompartmentPointer", expectedSql, actualSql, lines, cancellationToken, missingOnly: true);

            bool hasLastWrite = await ScalarAsync(connection, "SELECT CAST(CASE WHEN col_length('dbo.CompartmentPointer','LastWriteDate') IS NULL THEN 0 ELSE 1 END AS bigint)", cancellationToken) == 1;
            string lastWrite = hasLastWrite ? "p.LastWriteDate" : "CAST(NULL AS datetime)";
            string sql = $"""
                SELECT p.PatientId, rt.Name, p.ResourceId, p.HomeBucket, {lastWrite}, getUTCdate()
                FROM dbo.CompartmentPointer p JOIN dbo.ResourceType rt ON rt.ResourceTypeId = p.ResourceTypeId
                WHERE NOT EXISTS (SELECT 1 FROM #KnownOrphans k WHERE k.ResourceType = rt.Name AND k.ResourceId = p.ResourceId)
                  AND NOT EXISTS (SELECT 1 FROM #ExpectedPointer e
                                  WHERE e.PatientId = p.PatientId AND e.ResourceType = rt.Name AND e.ResourceId = p.ResourceId AND e.HomeBucket = p.HomeBucket)
                """;
            var young = new List<string>();
            var old = new List<string>();
            await foreach (object[] row in QueryAsync(connection, sql, cancellationToken))
            {
                DateTime? written = row[4] as DateTime?;
                TimeSpan? age = written is DateTime w ? (DateTime)row[5] - w : null;
                string text = $"{row[0]} {row[1]} {row[2]} {row[3]} written {(written is DateTime t ? t.ToString("u", CultureInfo.InvariantCulture) : "(no LastWriteDate)")}{(age is TimeSpan a ? $", age {a.TotalMinutes:F0} min" : string.Empty)}";
                (age is TimeSpan g && g < PointerGrace ? young : old).Add(text);
            }

            lines.Add($"CompartmentPointer spare (allowed, younger than the {PointerGrace.TotalMinutes:F0} min grace): {young.Count:N0}");
            lines.AddRange(young.Take(SampleRows).Select(r => "    " + r));
            lines.Add($"CompartmentPointer spare past the grace (the watchdog should have removed them; not a failure): {old.Count:N0}");
            lines.AddRange(old.Take(SampleRows).Select(r => "    " + r));
            return problems;
        }

        private static async Task<VerifyResult> VerifyBaselineAsync(string connectionString, IReadOnlyList<PartitionManifest> manifests, Dictionary<string, long> delta, CancellationToken cancellationToken)
        {
            var lines = new List<string>();
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            Dictionary<string, long> expected = ShardVerifier.ExpectedTypes(manifests, ImportRunner.Baseline);
            foreach ((string type, long value) in delta)
            {
                expected[type] = expected.GetValueOrDefault(type) + value;
            }

            int problems = ShardVerifier.CompareCounts(expected, await ShardVerifier.ReadCountsAsync(connection, manifests[0].ShardCount, cancellationToken), lines);
            return new VerifyResult(ImportRunner.Baseline + " (after postload)", problems, lines);
        }

        /// <summary>
        /// Every locator must point at a resource on the shard its bucket maps to, and every pointer at a resource in its home
        /// bucket. A row whose resource is on no shard at all is an orphan.
        /// </summary>
        private async Task<int> CheckOrphansAsync(string shardTemplate, int shardCount, Dictionary<string, string> origins, CancellationToken cancellationToken)
        {
            var references = new List<(string Table, int RowShard, string Type, string Id, short Bucket, string PatientId)>();
            for (int shard = 0; shard < shardCount; shard++)
            {
                await using var connection = new SqlConnection(RoutingBackfill.ShardConnectionString(shardTemplate, shard));
                await connection.OpenAsync(cancellationToken);
                await foreach (object[] row in QueryAsync(connection, "SELECT rt.Name AS ResourceType, l.ResourceId, l.Bucket FROM dbo.ResourceLocator l JOIN dbo.ResourceType rt ON rt.ResourceTypeId = l.ResourceTypeId", cancellationToken))
                {
                    references.Add(("ResourceLocator", shard, (string)row[0], (string)row[1], (short)row[2], null));
                }

                await foreach (object[] row in QueryAsync(connection, "SELECT rt.Name, p.ResourceId, p.HomeBucket, p.PatientId FROM dbo.CompartmentPointer p JOIN dbo.ResourceType rt ON rt.ResourceTypeId = p.ResourceTypeId", cancellationToken))
                {
                    references.Add(("CompartmentPointer", shard, (string)row[0], (string)row[1], (short)row[2], (string)row[3]));
                }
            }

            // Which shards hold which (type, id)?  Only the referenced keys are checked.
            var keys = references.Select(r => (r.Type, r.Id)).Distinct().ToList();
            var holders = new Dictionary<(string Type, string Id), List<(int Shard, bool Deleted)>>();
            for (int shard = 0; shard < shardCount; shard++)
            {
                await using var connection = new SqlConnection(RoutingBackfill.ShardConnectionString(shardTemplate, shard));
                await connection.OpenAsync(cancellationToken);
                await RoutingBackfill.ExecuteAsync(connection, "DROP TABLE IF EXISTS #Keys; CREATE TABLE #Keys (ResourceType varchar(64) COLLATE Latin1_General_100_CS_AS NOT NULL, ResourceId varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL)", cancellationToken);
                await BulkAsync(connection, "#Keys", ["ResourceType", "ResourceId"], keys.Select(k => new object[] { k.Type, k.Id }), cancellationToken);
                const string sql = """
                    SELECT k.ResourceType, k.ResourceId, CAST(MAX(CASE WHEN r.IsHistory = 0 AND r.IsDeleted = 1 THEN 1 ELSE 0 END) AS int)
                    FROM #Keys k JOIN dbo.ResourceType rt ON rt.Name = k.ResourceType
                    JOIN dbo.Resource r ON r.ResourceTypeId = rt.ResourceTypeId AND r.ResourceId = k.ResourceId
                    GROUP BY k.ResourceType, k.ResourceId
                    """;
                await foreach (object[] row in QueryAsync(connection, sql, cancellationToken))
                {
                    var key = ((string)row[0], (string)row[1]);
                    if (!holders.TryGetValue(key, out List<(int, bool)> list))
                    {
                        holders[key] = list = [];
                    }

                    list.Add((shard, (int)row[2] == 1));
                }
            }

            int problems = 0;
            var known = _knownOrphans.ToHashSet();
            _log.WriteLine("Orphan check (every locator and pointer must reach its resource):");
            foreach (IGrouping<string, (string Table, int RowShard, string Type, string Id, short Bucket, string PatientId)> table in references.GroupBy(r => r.Table))
            {
                var orphans = new List<string>();
                var knownOrphans = new List<string>();
                var elsewhere = new List<string>();
                long deletedTargets = 0;
                foreach ((string _, int rowShard, string type, string id, short bucket, string patientId) in table)
                {
                    int home = PlacementHash.ShardForBucket(bucket, shardCount);
                    List<(int Shard, bool Deleted)> found = holders.GetValueOrDefault((type, id)) ?? [];
                    string origin = origins.TryGetValue(type + "/" + id, out string written) ? written : known.Contains((type, id)) ? "known orphan" : "not a recorded postload write: a server-assigned id from a failed transaction, or a pre-postload row";
                    string text = $"{type}/{id} bucket {bucket} (row on shard {rowShard}{(patientId == null ? string.Empty : ", patient " + patientId)}; {origin})";
                    if (found.Count == 0)
                    {
                        (known.Contains((type, id)) ? knownOrphans : orphans).Add(text);
                    }
                    else if (!found.Any(f => f.Shard == home))
                    {
                        elsewhere.Add($"{text}: found on shard(s) {string.Join(",", found.Select(f => f.Shard))}, expected {home}");
                    }
                    else if (found.First(f => f.Shard == home).Deleted)
                    {
                        deletedTargets++;
                    }
                }

                _log.WriteLine($"  {table.Key}: {table.Count():N0} rows, {orphans.Count} orphaned (resource on no shard), {knownOrphans.Count} known orphans (excluded), {elsewhere.Count} pointing at the wrong shard, {deletedTargets:N0} whose resource's current version is deleted.");
                foreach (string line in orphans.Concat(knownOrphans).Concat(elsewhere))
                {
                    _log.WriteLine("    " + line);
                }

                problems += (orphans.Count > 0 ? 1 : 0) + (elsewhere.Count > 0 ? 1 : 0);
            }

            if (_knownOrphans.Count > 0)
            {
                _log.WriteLine("  Known orphans, one by one:");
                foreach ((string type, string id) in _knownOrphans)
                {
                    var rows = references.Where(r => r.Type == type && r.Id == id).Select(r => r.PatientId == null ? $"locator on shard {r.RowShard}" : $"pointer on shard {r.RowShard} (patient {r.PatientId})").ToList();
                    string resource = holders.TryGetValue((type, id), out List<(int Shard, bool Deleted)> found) && found.Count > 0
                        ? "resource on shard(s) " + string.Join(",", found.Select(f => f.Shard))
                        : "no resource";
                    _log.WriteLine($"    {type}/{id}: {(rows.Count == 0 ? "absent (no locator or pointer row)" : "present: " + string.Join("; ", rows) + "; " + resource)}");
                }
            }

            return problems;
        }

        private static async Task<int> DiffAsync(SqlConnection connection, string name, string expectedSql, string actualSql, List<string> lines, CancellationToken cancellationToken, bool missingOnly = false)
        {
            int problems = 0;
            foreach ((string label, string left, string right) in new[] { ("missing", expectedSql, actualSql), ("unexpected", actualSql, expectedSql) })
            {
                if (missingOnly && label == "unexpected")
                {
                    continue;
                }

                string sql = $"SELECT COUNT_BIG(*) FROM ({left} EXCEPT {right}) d; SELECT TOP ({SampleRows}) * FROM ({left} EXCEPT {right}) d";
                var rows = new List<string>();
                long count = 0;
                using SqlCommand command = connection.CreateCommand();
#pragma warning disable CA2100 // Composed from constants of this class.
                command.CommandText = sql;
#pragma warning restore CA2100
                command.CommandTimeout = 0;
                await using (SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken))
                {
                    await reader.ReadAsync(cancellationToken);
                    count = reader.GetInt64(0);
                    await reader.NextResultAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        rows.Add(string.Join(" ", Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue)));
                    }
                }

                lines.Add($"{name} {label}: {count:N0}");
                lines.AddRange(rows.Select(r => "    " + r));
                problems += count > 0 ? 1 : 0;
            }

            return problems;
        }

        private static async Task BulkAsync(SqlConnection connection, string table, string[] columns, IEnumerable<object[]> rows, CancellationToken cancellationToken)
        {
            using var data = new DataTable { Locale = CultureInfo.InvariantCulture };
            foreach (string column in columns)
            {
                data.Columns.Add(column, column is "Bucket" or "HomeBucket" ? typeof(short) : typeof(string));
            }

            foreach (object[] row in rows)
            {
                data.Rows.Add(row);
            }

            if (data.Rows.Count == 0)
            {
                return;
            }

            using var bulk = new SqlBulkCopy(connection) { DestinationTableName = table, BulkCopyTimeout = 0 };
            foreach (string column in columns)
            {
                bulk.ColumnMappings.Add(column, column);
            }

            await bulk.WriteToServerAsync(data, cancellationToken);
        }

        private static async Task<long> ScalarAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
        {
            using SqlCommand command = connection.CreateCommand();
#pragma warning disable CA2100 // Constant SQL.
            command.CommandText = sql;
#pragma warning restore CA2100
            command.CommandTimeout = 0;
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }

        private static async IAsyncEnumerable<object[]> QueryAsync(SqlConnection connection, string sql, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            using SqlCommand command = connection.CreateCommand();
#pragma warning disable CA2100 // Constant SQL.
            command.CommandText = sql;
#pragma warning restore CA2100
            command.CommandTimeout = 0;
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                object[] values = new object[reader.FieldCount];
                reader.GetValues(values);
                yield return values;
            }
        }

        private sealed record WrittenResource(string Key, ResourcePlacement Placement, bool Created, JsonElement Resource);

        /// <summary>The expected routing changes accumulated over the batches, in order.</summary>
        private sealed class ExpectedState
        {
            public ExpectedState(int shardCount) => ShardCount = shardCount;

            public int ShardCount { get; }

            /// <summary>Gets the home bucket of every located resource a batch may update (from the routing, or from its creation).</summary>
            public Dictionary<string, short> Homes { get; } = new(StringComparer.Ordinal);

            /// <summary>Gets the expected current BucketId of every resource postload created or updated (deleted ones removed).</summary>
            public Dictionary<string, short> Homed { get; } = new(StringComparer.Ordinal);

            /// <summary>Gets the batch and request that last wrote each key, for the orphan report.</summary>
            public Dictionary<string, string> Origins { get; } = new(StringComparer.Ordinal);

            /// <summary>Gets the keys whose partitioner pointers are replaced by <see cref="Pointers"/>.</summary>
            public HashSet<string> Removed { get; } = new(StringComparer.Ordinal);

            public List<(int Shard, string Type, string Id, short Bucket)> Locators { get; } = [];

            public List<(int Shard, string PatientId, string Type, string Id, short HomeBucket)> Pointers { get; } = [];

            public Dictionary<(int Shard, string Type), long> CountDelta { get; } = [];

            public Dictionary<string, long> BaselineDelta { get; } = new(StringComparer.Ordinal);

            public void ReplacePointers(string key, IEnumerable<(int Shard, string PatientId, string Type, string Id, short HomeBucket)> pointers)
            {
                Removed.Add(key);
                string type = TypeOf(key), id = IdOf(key);
                Pointers.RemoveAll(p => p.Type == type && p.Id == id);
                Pointers.AddRange(pointers);
            }
        }
    }
}
