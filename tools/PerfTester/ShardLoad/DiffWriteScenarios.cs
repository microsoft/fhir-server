// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Write scenarios whose outcome must not depend on sharding: conditional create, update and delete, and transaction bundles with
    /// urn:uuid and conditional references. Each scenario records facts (statuses, counts, versions, whether references resolved) that
    /// are compared across servers; ids and timestamps are never facts. Every resource written is tagged shard-diff so reads exclude it.
    /// </summary>
    internal sealed class DiffWriteScenarios
    {
        public const string IdentifierSystem = "https://github.com/microsoft/fhir-server/tools/PerfTester/shard-diff";

        private readonly FhirJsonClient _client;
        private readonly string _runId;
        private readonly string[] _patients;

        /// <summary>
        /// Initializes a new instance of the <see cref="DiffWriteScenarios"/> class.
        /// </summary>
        /// <param name="client">The server to write to.</param>
        /// <param name="runId">Unique per run and server, so reruns (or the same server used as both sides) never see earlier writes.</param>
        /// <param name="patients">Three existing patient ids, on distinct shards when the dataset allows.</param>
        public DiffWriteScenarios(FhirJsonClient client, string runId, IReadOnlyList<string> patients)
        {
            ArgumentNullException.ThrowIfNull(client);
            ArgumentException.ThrowIfNullOrEmpty(runId);
            ArgumentNullException.ThrowIfNull(patients);
            if (patients.Count < 3)
            {
                throw new ArgumentException("Write scenarios need three sampled patients.", nameof(patients));
            }

            _client = client;
            _runId = runId;
            _patients = patients.Take(3).ToArray();
        }

        public static IReadOnlyList<(string Name, string Description)> Scenarios { get; } = new[]
        {
            ("ConditionalCreate", "If-None-Exist create twice; the second must match the first"),
            ("ConditionalUpdate", "conditional update that moves an Observation's subject to a patient on another shard"),
            ("ConditionalDelete", "conditional delete of one match, then of matches spread across shards with and without _count"),
            ("TransactionUrnUuid", "transaction linking a new Patient, Observation and Coverage (subscriber on another shard) by urn:uuid, read back"),
            ("TransactionConditional", "transaction with ifNoneExist and a conditional reference, run twice"),
            ("TransactionAtomicity", "cross-shard transaction with a failing If-Match entry; nothing may persist"),
        };

        /// <summary>
        /// Picks three patients, on distinct shards when the dataset spans that many, deterministically.
        /// </summary>
        public static List<string> PickPatients(IEnumerable<string> patientIds, int shardCount)
        {
            ArgumentNullException.ThrowIfNull(patientIds);
            var ids = patientIds.Where(id => id != null).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
            var picked = ids.GroupBy(id => ShardPlacement.GetShard(id, Math.Max(1, shardCount))).Select(g => g.First()).Take(3).ToList();
            picked.AddRange(ids.Where(id => !picked.Contains(id)).Take(3 - picked.Count));
            return picked;
        }

        /// <summary>
        /// Returns the id in a location such as "Patient/123/_history/1" or its absolute form, if it names the given type.
        /// </summary>
        public static string IdFromLocation(string location, string type)
        {
            if (string.IsNullOrEmpty(location))
            {
                return null;
            }

            var segments = location.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = segments.Length - 2; i >= 0; i--)
            {
                if (segments[i] == type && segments[i + 1] != "_history")
                {
                    return segments[i + 1];
                }
            }

            return null;
        }

        public async Task<List<DiffScenarioResult>> RunAsync(CancellationToken cancellationToken)
        {
            var results = new List<DiffScenarioResult>();
            foreach (var (name, description) in Scenarios)
            {
                var result = new DiffScenarioResult { Name = name, Description = description };
                try
                {
                    Func<List<string>, CancellationToken, Task> scenario = name switch
                    {
                        "ConditionalCreate" => ConditionalCreateAsync,
                        "ConditionalUpdate" => ConditionalUpdateAsync,
                        "ConditionalDelete" => ConditionalDeleteAsync,
                        "TransactionUrnUuid" => TransactionUrnUuidAsync,
                        "TransactionConditional" => TransactionConditionalAsync,
                        _ => TransactionAtomicityAsync,
                    };
                    await scenario(result.Facts, cancellationToken);
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    result.Error = ex.Message;
                }

                results.Add(result);
            }

            return results;
        }

        private static JsonObject Meta() => new()
        {
            ["tag"] = new JsonArray(new JsonObject { ["system"] = ObservationFactory.TagSystem, ["code"] = DiffCollector.DiffTagCode }),
        };

        private static JsonObject Entry(string fullUrl, JsonObject resource, string method, string url, string ifNoneExist = null, string ifMatch = null)
        {
            var request = new JsonObject { ["method"] = method, ["url"] = url };
            if (ifNoneExist != null)
            {
                request["ifNoneExist"] = ifNoneExist;
            }

            if (ifMatch != null)
            {
                request["ifMatch"] = ifMatch;
            }

            var entry = new JsonObject();
            if (fullUrl != null)
            {
                entry["fullUrl"] = fullUrl;
            }

            entry["resource"] = resource;
            entry["request"] = request;
            return entry;
        }

        private static JsonObject Bundle(params JsonObject[] entries) => new()
        {
            ["resourceType"] = "Bundle",
            ["type"] = "transaction",
            ["entry"] = new JsonArray(entries.Cast<JsonNode>().ToArray()),
        };

        private static string Reference(JsonElement resource, string property) =>
            resource.TryGetProperty(property, out var reference) ? FhirBundle.GetString(reference, "reference") : null;

        private static string Esc(string value) => Uri.EscapeDataString(value);

        private async Task ConditionalCreateAsync(List<string> facts, CancellationToken ct)
        {
            var identifier = Identifier("cc");
            var headers = new Dictionary<string, string> { ["If-None-Exist"] = "identifier=" + identifier };
            facts.Add("first create: " + await StatusAsync(HttpMethod.Post, "Observation", Observation(_patients[0], "cc"), headers, ct));
            facts.Add("second create: " + await StatusAsync(HttpMethod.Post, "Observation", Observation(_patients[0], "cc"), headers, ct));
            facts.Add("count by identifier: " + await CountAsync($"Observation?identifier={Esc(identifier)}", ct));
            facts.Add("count in compartment: " + await CountAsync($"Patient/{_patients[0]}/Observation?identifier={Esc(identifier)}", ct));
        }

        private async Task ConditionalUpdateAsync(List<string> facts, CancellationToken ct)
        {
            var identifier = Identifier("cu");
            var url = $"Observation?identifier={Esc(identifier)}";
            facts.Add("update-as-create: " + await StatusAsync(HttpMethod.Put, url, Observation(_patients[0], "cu"), null, ct));
            facts.Add("update moving subject: " + await StatusAsync(HttpMethod.Put, url, Observation(_patients[1], "cu"), null, ct));
            facts.Add("count by old subject: " + await CountAsync($"Observation?subject=Patient/{_patients[0]}&identifier={Esc(identifier)}", ct));
            facts.Add("count by new subject: " + await CountAsync($"Observation?subject=Patient/{_patients[1]}&identifier={Esc(identifier)}", ct));
            facts.Add("count in old compartment: " + await CountAsync($"Patient/{_patients[0]}/Observation?identifier={Esc(identifier)}", ct));
            facts.Add("count in new compartment: " + await CountAsync($"Patient/{_patients[1]}/Observation?identifier={Esc(identifier)}", ct));
            using var search = await _client.SendAsync(HttpMethod.Get, url, null, null, ct);
            var match = search.IsSuccess ? FhirBundle.Matches(search.Json).FirstOrDefault() : default;
            facts.Add("version after move: " + (match.ValueKind == JsonValueKind.Object && match.TryGetProperty("meta", out var meta) ? FhirBundle.GetString(meta, "versionId") : "none"));
            facts.Add("subject after move: " + (match.ValueKind == JsonValueKind.Object ? Reference(match, "subject") == $"Patient/{_patients[1]}" : "none"));
        }

        private async Task ConditionalDeleteAsync(List<string> facts, CancellationToken ct)
        {
            var single = Identifier("cd1");
            await StatusAsync(HttpMethod.Post, "Observation", Observation(_patients[0], "cd1"), null, ct);
            facts.Add("delete single match: " + await StatusAsync(HttpMethod.Delete, $"Observation?identifier={Esc(single)}", null, null, ct));
            facts.Add("count after single delete: " + await CountAsync($"Observation?identifier={Esc(single)}", ct));

            var multiple = Identifier("cd3");
            foreach (var patient in _patients)
            {
                facts.Add("create for multi delete: " + await StatusAsync(HttpMethod.Post, "Observation", Observation(patient, "cd3"), null, ct));
            }

            facts.Add("delete multiple without _count: " + await StatusAsync(HttpMethod.Delete, $"Observation?identifier={Esc(multiple)}", null, null, ct));
            facts.Add("count after refused delete: " + await CountAsync($"Observation?identifier={Esc(multiple)}", ct));
            facts.Add("delete multiple with _count: " + await StatusAsync(HttpMethod.Delete, $"Observation?identifier={Esc(multiple)}&_count=10", null, null, ct));
            facts.Add("count after delete: " + await CountAsync($"Observation?identifier={Esc(multiple)}", ct));
            foreach (var patient in _patients)
            {
                facts.Add("count in compartment after delete: " + await CountAsync($"Patient/{patient}/Observation?identifier={Esc(multiple)}", ct));
            }
        }

        private async Task TransactionUrnUuidAsync(List<string> facts, CancellationToken ct)
        {
            var patientUrn = "urn:uuid:" + Guid.NewGuid();
            var observation = Observation(patientUrn, "tu");
            observation["performer"] = new JsonArray(new JsonObject { ["reference"] = $"Patient/{_patients[2]}" });
            var bundle = Bundle(
                Entry(patientUrn, Patient("tu"), "POST", "Patient"),
                Entry(null, observation, "POST", "Observation"),
                Entry(null, Coverage(patientUrn, $"Patient/{_patients[1]}", "tu"), "POST", "Coverage"));

            var patientId = await PostBundleAsync(bundle, facts, "transaction", ct);
            if (patientId == null)
            {
                facts.Add("read-back skipped: no Patient location");
                return;
            }

            var observationIdentifier = Esc(Identifier("tu"));
            facts.Add("Observation by new subject: " + await CountAsync($"Observation?subject=Patient/{patientId}&identifier={observationIdentifier}", ct));
            facts.Add("new patient compartment: " + await CountAsync($"Patient/{patientId}/*", ct));
            facts.Add("Observation by performer on another shard: " + await CountAsync($"Observation?performer=Patient/{_patients[2]}&identifier={observationIdentifier}", ct));
            facts.Add("Coverage by beneficiary: " + await CountAsync($"Coverage?beneficiary=Patient/{patientId}", ct));
            facts.Add("Coverage by subscriber on another shard: " + await CountAsync($"Coverage?subscriber=Patient/{_patients[1]}&identifier={observationIdentifier}", ct));
            facts.Add("subscriber compartment holds Coverage: " + await CountAsync($"Patient/{_patients[1]}/Coverage?identifier={observationIdentifier}", ct));

            using var search = await _client.SendAsync(HttpMethod.Get, $"Observation?identifier={observationIdentifier}", null, null, ct);
            var match = search.IsSuccess ? FhirBundle.Matches(search.Json).FirstOrDefault() : default;
            facts.Add("urn:uuid resolved to the new Patient: " + (match.ValueKind == JsonValueKind.Object ? Reference(match, "subject") == $"Patient/{patientId}" : "none"));
        }

        private async Task TransactionConditionalAsync(List<string> facts, CancellationToken ct)
        {
            var identifier = Identifier("tc");
            for (int run = 1; run <= 2; run++)
            {
                var patientUrn = "urn:uuid:" + Guid.NewGuid();
                var entries = new List<JsonObject>
                {
                    Entry(patientUrn, Patient("tc"), "POST", "Patient", ifNoneExist: "identifier=" + identifier),
                    Entry(null, Observation(patientUrn, "tc"), "POST", "Observation"),
                };

                if (run == 2)
                {
                    entries.Add(Entry(null, Observation("Patient?identifier=" + identifier, "tc"), "POST", "Observation"));
                }

                await PostBundleAsync(Bundle(entries.ToArray()), facts, $"run {run}", ct);
            }

            facts.Add("patients with identifier: " + await CountAsync($"Patient?identifier={Esc(identifier)}", ct));
            using var search = await _client.SendAsync(HttpMethod.Get, $"Patient?identifier={Esc(identifier)}", null, null, ct);
            var patient = search.IsSuccess ? FhirBundle.Matches(search.Json).FirstOrDefault() : default;
            var patientId = patient.ValueKind == JsonValueKind.Object ? FhirBundle.GetString(patient, "id") : null;
            facts.Add("Observations resolved to that patient: " + (patientId == null ? "none" : await CountAsync($"Observation?subject=Patient/{patientId}&identifier={Esc(identifier)}", ct)));
        }

        private async Task TransactionAtomicityAsync(List<string> facts, CancellationToken ct)
        {
            var target = Identifier("ta-target");
            using (var created = await _client.SendAsync(HttpMethod.Post, "Observation", Observation(_patients[2], "ta-target").ToJsonString(), null, ct))
            {
                facts.Add("create update target: " + created.Status);
                var targetId = created.Json != null ? FhirBundle.GetString(created.Json.RootElement, "id") : null;
                if (targetId == null)
                {
                    return;
                }

                var patientUrn = "urn:uuid:" + Guid.NewGuid();
                var bad = Observation(_patients[2], "ta-target");
                bad["id"] = targetId;
                var bundle = Bundle(
                    Entry(patientUrn, Patient("ta"), "POST", "Patient"),
                    Entry(null, Observation(patientUrn, "ta"), "POST", "Observation"),
                    Entry(null, Observation(_patients[0], "ta"), "POST", "Observation"),
                    Entry(null, Observation(_patients[1], "ta"), "POST", "Observation"),
                    Entry(null, bad, "PUT", $"Observation/{targetId}", ifMatch: "W/\"999\""));
                await PostBundleAsync(bundle, facts, "transaction", ct);
            }

            var identifier = Esc(Identifier("ta"));
            facts.Add("patients persisted: " + await CountAsync($"Patient?identifier={identifier}", ct));
            facts.Add("Observations persisted: " + await CountAsync($"Observation?identifier={identifier}", ct));
            foreach (var patient in _patients.Take(2))
            {
                facts.Add("Observations persisted in compartment: " + await CountAsync($"Patient/{patient}/Observation?identifier={identifier}", ct));
            }

            facts.Add("update target versions: " + await CountAsync($"Observation?identifier={Esc(target)}", ct));
        }

        /// <summary>
        /// Posts a transaction and records its status and entry statuses; returns the id of the first Patient it created or matched.
        /// </summary>
        private async Task<string> PostBundleAsync(JsonObject bundle, List<string> facts, string label, CancellationToken ct)
        {
            using var response = await _client.SendAsync(HttpMethod.Post, string.Empty, bundle.ToJsonString(), null, ct);
            facts.Add($"{label} status: {response.Status}");
            if (!response.IsSuccess || response.Json == null)
            {
                return null;
            }

            string patientId = null;
            var statuses = new List<string>();
            if (response.Json.RootElement.TryGetProperty("entry", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                {
                    if (!entry.TryGetProperty("response", out var entryResponse))
                    {
                        continue;
                    }

                    var status = FhirBundle.GetString(entryResponse, "status") ?? string.Empty;
                    statuses.Add(status.Split(' ')[0]);
                    patientId ??= IdFromLocation(FhirBundle.GetString(entryResponse, "location"), "Patient");
                }
            }

            facts.Add($"{label} entry statuses: {string.Join(",", statuses)}");
            return patientId;
        }

        private async Task<string> StatusAsync(HttpMethod method, string url, JsonObject body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            using var response = await _client.SendAsync(method, url, body?.ToJsonString(), headers, ct);
            return response.Status.ToString(CultureInfo.InvariantCulture);
        }

        private async Task<string> CountAsync(string url, CancellationToken ct)
        {
            using var response = await _client.SendAsync(HttpMethod.Get, url + (url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "_summary=count", null, null, ct);
            return response.IsSuccess && response.Json != null
                ? FhirBundle.Total(response.Json.RootElement)?.ToString(CultureInfo.InvariantCulture) ?? "none"
                : "status " + response.Status.ToString(CultureInfo.InvariantCulture);
        }

        private string Identifier(string scenario) => $"{IdentifierSystem}|{_runId}-{scenario}";

        private JsonArray IdentifierArray(string scenario) => new(new JsonObject { ["system"] = IdentifierSystem, ["value"] = $"{_runId}-{scenario}" });

        private JsonObject Observation(string subject, string scenario)
        {
            var reference = subject.StartsWith("urn:", StringComparison.Ordinal) || subject.Contains('?', StringComparison.Ordinal) || subject.Contains('/', StringComparison.Ordinal)
                ? subject
                : "Patient/" + subject;
            return new JsonObject
            {
                ["resourceType"] = "Observation",
                ["meta"] = Meta(),
                ["identifier"] = IdentifierArray(scenario),
                ["status"] = "final",
                ["code"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://loinc.org", ["code"] = "8867-4" }) },
                ["subject"] = new JsonObject { ["reference"] = reference },
                ["effectiveDateTime"] = "2020-01-01T00:00:00Z",
                ["valueQuantity"] = new JsonObject { ["value"] = 72, ["unit"] = "/min" },
            };
        }

        private JsonObject Patient(string scenario) => new()
        {
            ["resourceType"] = "Patient",
            ["meta"] = Meta(),
            ["identifier"] = IdentifierArray(scenario),
            ["name"] = new JsonArray(new JsonObject { ["family"] = "ShardDiff" }),
        };

        private JsonObject Coverage(string beneficiary, string subscriber, string scenario) => new()
        {
            ["resourceType"] = "Coverage",
            ["meta"] = Meta(),
            ["identifier"] = IdentifierArray(scenario),
            ["status"] = "active",
            ["subscriber"] = new JsonObject { ["reference"] = subscriber },
            ["beneficiary"] = new JsonObject { ["reference"] = beneficiary },
            ["payor"] = new JsonArray(new JsonObject { ["reference"] = subscriber }),
        };
    }
}
