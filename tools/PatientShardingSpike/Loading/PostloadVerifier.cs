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
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Enrichment;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Partitioning;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading
{
    /// <summary>
    /// Verifies the databases after <c>postload</c>. The expected routing is the partitioner's (pre-postload) routing adjusted
    /// for what postload changed: an updated located resource keeps its locator bucket and gets pointers for every patient it
    /// now references outside that bucket; a deleted Patient loses its <c>Patient.link</c> pointers; transaction-created
    /// resources (read back from the server) are placed by the contract. It also checks that <c>urn:uuid</c> and conditional
    /// references resolved, that failed transactions left nothing behind, and that no locator or pointer is orphaned.
    /// </summary>
    internal sealed class PostloadVerifier : IDisposable
    {
        private const int SampleRows = 20;

        private readonly IFileStore _routing;
        private readonly IFileStore _postloadData;
        private readonly PostloadResults _sharded;
        private readonly PostloadResults _baseline;
        private readonly TextWriter _log;
        private readonly ResourcePlacer _placer = new();
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(2) };

        public PostloadVerifier(IFileStore routing, IFileStore postloadData, PostloadResults sharded, PostloadResults baseline, TextWriter log)
        {
            _routing = routing ?? throw new ArgumentNullException(nameof(routing));
            _postloadData = postloadData ?? throw new ArgumentNullException(nameof(postloadData));
            _sharded = sharded ?? throw new ArgumentNullException(nameof(sharded));
            _baseline = baseline;
            _log = log ?? TextWriter.Null;
        }

        public void Dispose() => _http.Dispose();

        public async Task<int> RunAsync(string shardTemplate, string baselineConnection, CancellationToken cancellationToken)
        {
            var verifier = new ShardVerifier(_routing, _log);
            IReadOnlyList<PartitionManifest> manifests = await verifier.ReadManifestsAsync(cancellationToken);
            int shardCount = manifests[0].ShardCount;
            int problems = 0;

            Dictionary<string, JsonElement> updates = await ReadUpdatesAsync(cancellationToken);
            var updated = _sharded.Requests.Where(r => r.Step == "update" && r.Succeeded).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
            var deleted = _sharded.Requests.Where(r => r.Step == "delete" && r.Succeeded).Select(r => IdOf(r.Key)).ToHashSet(StringComparer.Ordinal);
            Dictionary<string, short> oldHomes = await ReadLocatorBucketsAsync(shardCount, updated, cancellationToken);

            // Expected routing changes, per shard.
            var removeKeys = new List<(string Type, string Id)>();
            var addLocators = new List<(int Shard, string Type, string Id, short Bucket)>();
            var addPointers = new List<(int Shard, string PatientId, string Type, string Id, short HomeBucket)>();
            var countDelta = new Dictionary<(int Shard, string Type), long>();

            foreach (string key in updated)
            {
                removeKeys.Add((TypeOf(key), IdOf(key)));
                if (!oldHomes.TryGetValue(key, out short home))
                {
                    problems++;
                    _log.WriteLine($"  {key}: updated, but the routing has no locator for it.");
                    continue;
                }

                ResourcePlacement placement = _placer.Place(updates[key]);
                foreach (string patientId in placement.CompartmentPatientIds.Concat(placement.ExternalPatientIds).Distinct(StringComparer.Ordinal))
                {
                    short bucket = PlacementHash.BucketForPatient(patientId);
                    if (bucket != home)
                    {
                        addPointers.Add((PlacementHash.ShardForBucket(bucket, shardCount), patientId, placement.ResourceType, placement.ResourceId, home));
                    }
                }
            }

            foreach (string patientId in deleted)
            {
                removeKeys.Add(("Patient", patientId));
                Add(countDelta, (PlacementHash.ShardForBucket(PlacementHash.BucketForPatient(patientId), shardCount), "Patient"), -1);
            }

            // Transactions: resolution checks and the placement of what they created.
            _log.WriteLine("Transactions (sharded):");
            List<CreatedResource> created = [];
            var checks = new SortedDictionary<string, (int Ok, int Failed)>(StringComparer.Ordinal);
            var headerAgreement = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (PostloadRequestResult transaction in _sharded.Requests.Where(r => r.Step == "transaction"))
            {
                JsonElement bundle = await ReadBundleAsync(transaction.Key, cancellationToken);
                if (!transaction.Succeeded)
                {
                    problems += await CheckFailedTransactionAsync(bundle, transaction, cancellationToken);
                    continue;
                }

                List<CreatedResource> resources = await CheckTransactionAsync(bundle, transaction, checks, cancellationToken);
                created.AddRange(resources);
                var written = new HashSet<int>();
                foreach (CreatedResource resource in resources)
                {
                    ResourcePlacement placement = resource.Placement;
                    int home = PlacementHash.ShardForBucket(placement.HomeBucket, shardCount);
                    written.Add(home);
                    Add(countDelta, (home, placement.ResourceType), 1);
                    if (placement.NeedsLocator)
                    {
                        int locatorShard = PlacementHash.ShardForBucket(PlacementHash.BucketForResource(placement.ResourceType, placement.ResourceId), shardCount);
                        written.Add(locatorShard);
                        addLocators.Add((locatorShard, placement.ResourceType, placement.ResourceId, placement.HomeBucket));
                    }

                    foreach (string patientId in placement.PointerPatientIds())
                    {
                        short bucket = PlacementHash.BucketForPatient(patientId);
                        if (bucket != placement.HomeBucket)
                        {
                            int pointerShard = PlacementHash.ShardForBucket(bucket, shardCount);
                            written.Add(pointerShard);
                            addPointers.Add((pointerShard, patientId, placement.ResourceType, placement.ResourceId, placement.HomeBucket));
                        }
                    }
                }

                string header = transaction.TransactionShards ?? "(absent)";
                int homes = resources.Select(r => PlacementHash.ShardForBucket(r.Placement.HomeBucket, shardCount)).Distinct().Count();
                string agreement = $"header {header}; predicted {homes} shard(s) with resources, {written.Count} with any row (resource, locator or pointer)";
                headerAgreement[agreement] = headerAgreement.GetValueOrDefault(agreement) + 1;
            }

            foreach ((string check, (int ok, int failed)) in checks)
            {
                _log.WriteLine($"  {check,-60} ok {ok,4}, failed {failed,4}");
                problems += failed > 0 ? 1 : 0;
            }

            foreach ((string agreement, int count) in headerAgreement)
            {
                _log.WriteLine($"  x-ms-sharding-transaction-shards: {agreement}: {count} transaction(s)");
            }

            var createdKeys = created.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
            _log.WriteLine($"Expected changes: {updated.Count} updates (pointers re-derived), {deleted.Count} Patient deletes, {created.Count} created resources, {addLocators.Count} locators and {addPointers.Count} pointers added.");

            if (shardTemplate != null)
            {
                for (int shard = 0; shard < shardCount; shard++)
                {
                    string connectionString = RoutingBackfill.ShardConnectionString(shardTemplate, shard);
                    VerifyResult result = await VerifyShardAsync(
                        connectionString,
                        shard,
                        manifests,
                        removeKeys,
                        addLocators.Where(l => l.Shard == shard).Select(l => (l.Type, l.Id, l.Bucket)).ToList(),
                        addPointers.Where(p => p.Shard == shard).Select(p => (p.PatientId, p.Type, p.Id, p.HomeBucket)).ToList(),
                        countDelta.Where(c => c.Key.Shard == shard).ToDictionary(c => c.Key.Type, c => c.Value, StringComparer.Ordinal),
                        created.Where(c => PlacementHash.ShardForBucket(c.Placement.HomeBucket, shardCount) == shard).ToList(),
                        cancellationToken);
                    verifier.Print(result);
                    problems += result.Problems;
                }

                problems += await CheckOrphansAsync(shardTemplate, shardCount, updated, createdKeys, cancellationToken);
            }

            if (baselineConnection != null)
            {
                var baselineDelta = new Dictionary<string, long>(StringComparer.Ordinal);
                PostloadResults source = _baseline ?? _sharded;
                foreach (PostloadRequestResult request in source.Requests.Where(r => r.Succeeded))
                {
                    if (request.Step == "delete")
                    {
                        baselineDelta["Patient"] = baselineDelta.GetValueOrDefault("Patient") - 1;
                    }
                    else if (request.Step == "transaction")
                    {
                        foreach (PostloadEntryResult entry in request.Entries)
                        {
                            string type = ParseLocation(entry.Location).Type;
                            baselineDelta[type] = baselineDelta.GetValueOrDefault(type) + 1;
                        }
                    }
                }

                VerifyResult result = await VerifyBaselineAsync(baselineConnection, manifests, baselineDelta, cancellationToken);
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

        private static string Reference(JsonElement resource, string property)
        {
            if (!resource.TryGetProperty(property, out JsonElement value))
            {
                return null;
            }

            if (value.ValueKind == JsonValueKind.Array)
            {
                value = value.EnumerateArray().FirstOrDefault();
            }

            return value.ValueKind == JsonValueKind.Object && value.TryGetProperty("reference", out JsonElement reference) ? reference.GetString() : null;
        }

        private static (string System, string Value) ParseConditional(string reference)
        {
            // Patient?identifier=<escaped system>|<escaped value>
            string query = reference[(reference.IndexOf("identifier=", StringComparison.Ordinal) + "identifier=".Length)..];
            int bar = query.IndexOf('|', StringComparison.Ordinal);
            return (Uri.UnescapeDataString(query[..bar]), Uri.UnescapeDataString(query[(bar + 1)..]));
        }

        private static bool HasIdentifier(JsonElement patient, string system, string value) =>
            patient.TryGetProperty("identifier", out JsonElement identifiers)
            && identifiers.EnumerateArray().Any(i =>
                i.TryGetProperty("system", out JsonElement s) && string.Equals(s.GetString(), system, StringComparison.Ordinal)
                && i.TryGetProperty("value", out JsonElement v) && string.Equals(v.GetString(), value, StringComparison.Ordinal));

        private async Task<Dictionary<string, JsonElement>> ReadUpdatesAsync(CancellationToken cancellationToken)
        {
            var updates = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            string name = FileStore.Combine(CrossPatientEnricher.PostloadFolder, "updates.ndjson");
            await using Stream stream = await _postloadData.OpenReadAsync(name, cancellationToken);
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

        private async Task<JsonElement> ReadBundleAsync(string fileName, CancellationToken cancellationToken)
        {
            await using Stream stream = await _postloadData.OpenReadAsync(FileStore.Combine(CrossPatientEnricher.PostloadFolder, "transactions", fileName), cancellationToken);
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

        private async Task<JsonElement?> GetAsync(Uri server, string type, string id, CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await _http.GetAsync(new Uri(server, string.Concat(type, "/", Uri.EscapeDataString(id))), cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return JsonElement.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        }

        private async Task<int> SearchCountAsync(Uri server, string query, CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await _http.GetAsync(new Uri(server, query + "&_summary=count"), cancellationToken);
            using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return response.IsSuccessStatusCode && document.RootElement.TryGetProperty("total", out JsonElement total) ? total.GetInt32() : -1;
        }

        /// <summary>Checks that a failed transaction left nothing behind: its new Patient (found by its unique identifier) must not exist.</summary>
        private async Task<int> CheckFailedTransactionAsync(JsonElement bundle, PostloadRequestResult transaction, CancellationToken cancellationToken)
        {
            JsonElement patient = bundle.GetProperty("entry")[0].GetProperty("resource");
            JsonElement identifier = patient.GetProperty("identifier")[0];
            string query = string.Concat("Patient?identifier=", Uri.EscapeDataString(identifier.GetProperty("system").GetString()), "|", Uri.EscapeDataString(identifier.GetProperty("value").GetString()));
            int count = await SearchCountAsync(new Uri(_sharded.Server), query, cancellationToken);
            _log.WriteLine($"  {transaction.Key}: failed with {transaction.Status}; {query} finds {count} on the sharded server (0 = nothing committed).");
            return 1 + (count == 0 ? 0 : 1);
        }

        private async Task<List<CreatedResource>> CheckTransactionAsync(JsonElement bundle, PostloadRequestResult transaction, SortedDictionary<string, (int Ok, int Failed)> checks, CancellationToken cancellationToken)
        {
            var server = new Uri(_sharded.Server);
            JsonElement[] requested = bundle.GetProperty("entry").EnumerateArray().Select(e => e.GetProperty("resource")).ToArray();
            Check(checks, "every entry 201 with a location", transaction.Entries.Count == requested.Length && transaction.Entries.All(e => e.Status?.StartsWith("201", StringComparison.Ordinal) == true && e.Location != null));

            var resources = new List<CreatedResource>();
            var read = new List<JsonElement>();
            foreach (PostloadEntryResult entry in transaction.Entries)
            {
                (string type, string id) = ParseLocation(entry.Location);
                JsonElement? resource = await GetAsync(server, type, id, cancellationToken);
                Check(checks, "created resource readable by id", resource != null);
                if (resource is JsonElement value)
                {
                    read.Add(value);
                    resources.Add(new CreatedResource(string.Concat(type, "/", id), _placer.Place(value)));
                }
            }

            if (read.Count != requested.Length)
            {
                return resources;
            }

            string patient = "Patient/" + read[0].GetProperty("id").GetString();
            string encounter = "Encounter/" + read[1].GetProperty("id").GetString();
            Check(checks, "urn:uuid Encounter.subject -> new Patient", string.Equals(Reference(read[1], "subject"), patient, StringComparison.Ordinal));
            Check(checks, "urn:uuid Observation.subject -> new Patient", string.Equals(Reference(read[2], "subject"), patient, StringComparison.Ordinal));
            Check(checks, "urn:uuid Observation.encounter -> new Encounter", string.Equals(Reference(read[2], "encounter"), encounter, StringComparison.Ordinal));
            Check(checks, "new Patient placed in hash(own id)", resources[0].Placement.HomeBucket == PlacementHash.BucketForPatient(read[0].GetProperty("id").GetString()));
            Check(checks, "Encounter/Observation placed in new Patient's bucket", resources[1].Placement.HomeBucket == resources[0].Placement.HomeBucket && resources[2].Placement.HomeBucket == resources[0].Placement.HomeBucket);

            string conditional = Reference(requested[2], "performer");
            if (conditional != null && read.Count == 4)
            {
                string performer = Reference(read[2], "performer");
                string subject = Reference(read[3], "subject");
                Check(checks, "conditional references resolved to Patient/{id}", ResourcePlacer.TryGetLocalPatientId(performer, out string performerId) && string.Equals(performer, subject, StringComparison.Ordinal));
                if (performerId != null)
                {
                    (string system, string value) = ParseConditional(conditional);
                    JsonElement? target = await GetAsync(server, "Patient", performerId, cancellationToken);
                    Check(checks, "conditional target has the queried identifier", target is JsonElement t && HasIdentifier(t, system, value));
                    Check(checks, "conditional-subject Observation placed in target's bucket", resources[3].Placement.HomeBucket == PlacementHash.BucketForPatient(performerId));

                    PostloadRequestResult twin = _baseline?.Requests.FirstOrDefault(r => r.Step == "transaction" && string.Equals(r.Key, transaction.Key, StringComparison.Ordinal) && r.Succeeded);
                    if (twin?.Entries.Count == 4)
                    {
                        (string type, string id) = ParseLocation(twin.Entries[3].Location);
                        JsonElement? baselineResource = await GetAsync(new Uri(_baseline.Server), type, id, cancellationToken);
                        Check(checks, "conditional resolves to the same Patient as the baseline", baselineResource is JsonElement b && string.Equals(Reference(b, "subject"), subject, StringComparison.Ordinal));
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
            List<CreatedResource> createdHere,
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

            // Created resources: the row's BucketId must be the contract's home bucket.
            if (createdHere.Count > 0)
            {
                await RoutingBackfill.ExecuteAsync(connection, RoutingBackfill.CreateStageSql("#Created", isLocator: true), cancellationToken);
                await BulkAsync(connection, "#Created", ["ResourceType", "ResourceId", "Bucket"], createdHere.Select(c => new object[] { c.Placement.ResourceType, c.Placement.ResourceId, c.Placement.HomeBucket }), cancellationToken);
                const string wrongSql = """
                    SELECT COUNT_BIG(*) FROM #Created c
                    WHERE NOT EXISTS (SELECT 1 FROM dbo.Resource r JOIN dbo.ResourceType rt ON rt.ResourceTypeId = r.ResourceTypeId
                                      WHERE rt.Name = c.ResourceType AND r.ResourceId = c.ResourceId AND r.IsHistory = 0 AND r.BucketId = c.Bucket)
                    """;
                long wrong = await ScalarAsync(connection, wrongSql, cancellationToken);
                lines.Add($"Transaction-created resources homed here: {createdHere.Count}, {wrong} without a current row in the contract's bucket.");
                problems += wrong > 0 ? 1 : 0;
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
                "SELECT rt.Name AS ResourceType, l.ResourceId, CAST(l.Bucket AS varchar(8)) AS Bucket FROM dbo.ResourceLocator l JOIN dbo.ResourceType rt ON rt.ResourceTypeId = l.ResourceTypeId",
                lines,
                cancellationToken);
            problems += await DiffAsync(
                connection,
                "CompartmentPointer",
                "SELECT PatientId, ResourceType, ResourceId, CAST(HomeBucket AS varchar(8)) AS HomeBucket FROM #ExpectedPointer",
                "SELECT p.PatientId, rt.Name AS ResourceType, p.ResourceId, CAST(p.HomeBucket AS varchar(8)) AS HomeBucket FROM dbo.CompartmentPointer p JOIN dbo.ResourceType rt ON rt.ResourceTypeId = p.ResourceTypeId",
                lines,
                cancellationToken);

            return new VerifyResult(target + " (after postload)", problems, lines);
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
        private async Task<int> CheckOrphansAsync(string shardTemplate, int shardCount, HashSet<string> updated, HashSet<string> created, CancellationToken cancellationToken)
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
            _log.WriteLine("Orphan check (every locator and pointer must reach its resource):");
            foreach (IGrouping<string, (string Table, int RowShard, string Type, string Id, short Bucket, string PatientId)> table in references.GroupBy(r => r.Table))
            {
                var orphans = new List<string>();
                var elsewhere = new List<string>();
                long deletedTargets = 0;
                foreach ((string _, int rowShard, string type, string id, short bucket, string patientId) in table)
                {
                    int home = PlacementHash.ShardForBucket(bucket, shardCount);
                    List<(int Shard, bool Deleted)> found = holders.GetValueOrDefault((type, id)) ?? [];
                    string origin = updated.Contains(type + "/" + id) ? "postload update" : created.Contains(type + "/" + id) ? "postload transaction" : "not a recorded postload write: a server-assigned id from a failed transaction, or a pre-postload row";
                    string text = $"{type}/{id} bucket {bucket} (row on shard {rowShard}{(patientId == null ? string.Empty : ", patient " + patientId)}; {origin})";
                    if (found.Count == 0)
                    {
                        orphans.Add(text);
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

                _log.WriteLine($"  {table.Key}: {table.Count():N0} rows, {orphans.Count} orphaned (resource on no shard), {elsewhere.Count} pointing at the wrong shard, {deletedTargets:N0} whose resource's current version is deleted.");
                foreach (string line in orphans.Concat(elsewhere))
                {
                    _log.WriteLine("    " + line);
                }

                problems += (orphans.Count > 0 ? 1 : 0) + (elsewhere.Count > 0 ? 1 : 0);
            }

            return problems;
        }

        private static async Task<int> DiffAsync(SqlConnection connection, string name, string expectedSql, string actualSql, List<string> lines, CancellationToken cancellationToken)
        {
            int problems = 0;
            foreach ((string label, string left, string right) in new[] { ("missing", expectedSql, actualSql), ("unexpected", actualSql, expectedSql) })
            {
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

        private sealed record CreatedResource(string Key, ResourcePlacement Placement);
    }
}
