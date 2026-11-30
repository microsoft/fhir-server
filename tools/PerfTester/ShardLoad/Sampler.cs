// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;

#pragma warning disable CA1303 // Console output is not localized.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Builds a <see cref="SampleSet"/> by querying a loaded FHIR server: patients (with identifiers) spread
    /// over the _lastUpdated range, and for each, some Observations with their code and date.
    /// </summary>
    internal static class Sampler
    {
        private const string InstantFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

        public static async Task<SampleSet> RunAsync(SamplerOptions options, TextWriter log, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(log);
            using var client = FhirHttp.CreateClient(options.Auth, options.Endpoint);
            var http = new SamplerHttp(client, options.Endpoint, TimeSpan.FromSeconds(options.RequestTimeoutSeconds));

            var patients = await SamplePatientsAsync(http, options, log, cancellationToken);
            log.WriteLine($"Sampled {patients.Count} patients; reading up to {options.ObservationsPerPatient} Observations each.");

            int done = 0;
            await Parallel.ForEachAsync(
                patients,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Parallel), CancellationToken = cancellationToken },
                async (patient, ct) =>
                {
                    using var bundle = await http.GetJsonAsync($"Observation?subject=Patient/{Uri.EscapeDataString(patient.Id)}&_count={options.ObservationsPerPatient}&_elements=id,code,effective,issued", ct);
                    patient.Observations.AddRange(Resources(bundle).Select(ParseObservation).Where(o => o != null).Take(options.ObservationsPerPatient));
                    int n = Interlocked.Increment(ref done);
                    if (n % 500 == 0)
                    {
                        log.WriteLine($"  observations read for {n}/{patients.Count} patients");
                    }
                });

            var samples = new SampleSet { GeneratedUtc = DateTimeOffset.UtcNow, Patients = patients };
            await SampleStore.SaveAsync(samples, options.Output, cancellationToken);
            WriteStats(samples, options.ShardCount, log);
            log.WriteLine($"Wrote {options.Output}");
            return samples;
        }

        internal static SamplePatient ParsePatient(JsonElement resource)
        {
            if (!resource.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var patient = new SamplePatient { Id = id.GetString() };
            if (resource.TryGetProperty("identifier", out var identifiers) && identifiers.ValueKind == JsonValueKind.Array)
            {
                foreach (var identifier in identifiers.EnumerateArray())
                {
                    var value = GetString(identifier, "value");
                    if (!string.IsNullOrEmpty(value))
                    {
                        var system = GetString(identifier, "system");
                        patient.Identifiers.Add(string.IsNullOrEmpty(system) ? value : system + "|" + value);
                    }
                }
            }

            return patient;
        }

        internal static SampleObservation ParseObservation(JsonElement resource)
        {
            var id = GetString(resource, "id");
            if (string.IsNullOrEmpty(id))
            {
                return null;
            }

            string code = null;
            if (resource.TryGetProperty("code", out var concept) && concept.TryGetProperty("coding", out var codings) && codings.ValueKind == JsonValueKind.Array)
            {
                foreach (var coding in codings.EnumerateArray())
                {
                    var value = GetString(coding, "code");
                    if (!string.IsNullOrEmpty(value))
                    {
                        var system = GetString(coding, "system");
                        code = string.IsNullOrEmpty(system) ? value : system + "|" + value;
                        break;
                    }
                }
            }

            string date = GetString(resource, "effectiveDateTime") ?? GetString(resource, "effectiveInstant") ?? GetString(resource, "issued");
            if (date == null && resource.TryGetProperty("effectivePeriod", out var period))
            {
                date = GetString(period, "start") ?? GetString(period, "end");
            }

            return new SampleObservation { Id = id, Code = code, Date = ParseFhirDate(date) };
        }

        internal static DateTimeOffset? ParseFhirDate(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return null;
            }

            // FHIR dateTime may be partial (yyyy, yyyy-MM, yyyy-MM-dd); a value without an offset is treated as UTC.
            string[] formats = { "yyyy", "yyyy-MM", "yyyy-MM-dd" };
            if (DateTimeOffset.TryParseExact(value, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var partial))
            {
                return partial;
            }

            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : null;
        }

        private static async Task<List<SamplePatient>> SamplePatientsAsync(SamplerHttp http, SamplerOptions options, TextWriter log, CancellationToken cancellationToken)
        {
            var found = new ConcurrentDictionary<string, SamplePatient>(StringComparer.Ordinal);
            var first = await FirstLastUpdatedAsync(http, "_lastUpdated", cancellationToken);
            var last = await FirstLastUpdatedAsync(http, "-_lastUpdated", cancellationToken);
            if (first.HasValue && last.HasValue && last > first && options.Slices > 1)
            {
                int perSlice = Math.Max(1, (int)Math.Ceiling(options.Patients / (double)options.Slices));
                var span = last.Value - first.Value;
                log.WriteLine($"Patients were last updated between {first:u} and {last:u}; sampling {options.Slices} slices of {perSlice}.");
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, options.Slices),
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Parallel), CancellationToken = cancellationToken },
                    async (slice, ct) =>
                    {
                        var from = first.Value + (span * slice / options.Slices);
                        var query = $"Patient?_lastUpdated=ge{Uri.EscapeDataString(from.UtcDateTime.ToString(InstantFormat, CultureInfo.InvariantCulture))}&_sort=_lastUpdated&_count={perSlice}&_elements=id,identifier";
                        using var page = await http.GetJsonAsync(query, ct);
                        foreach (var patient in Resources(page).Select(ParsePatient).Where(p => p != null))
                        {
                            found.TryAdd(patient.Id, patient);
                        }
                    });
            }
            else
            {
                log.WriteLine("Could not find a _lastUpdated range; paging through Patient instead.");
            }

            // Top up (for example when patients share _lastUpdated values, or sorting is unsupported) by paging.
            string next = $"Patient?_count={Math.Min(1000, Math.Max(10, options.Patients))}&_elements=id,identifier";
            while (found.Count < options.Patients && next != null)
            {
                using var page = await http.GetJsonAsync(next, cancellationToken);
                int before = found.Count;
                foreach (var patient in Resources(page).Select(ParsePatient).Where(p => p != null))
                {
                    found.TryAdd(patient.Id, patient);
                }

                next = NextLink(page);
                if (found.Count == before && next == null)
                {
                    break;
                }
            }

            if (found.IsEmpty)
            {
                throw new InvalidOperationException($"No patients found at {options.Endpoint}.");
            }

            return found.Values.OrderBy(p => p.Id, StringComparer.Ordinal).Take(options.Patients).ToList();
        }

        private static async Task<DateTimeOffset?> FirstLastUpdatedAsync(SamplerHttp http, string sort, CancellationToken cancellationToken)
        {
            try
            {
                using var bundle = await http.GetJsonAsync($"Patient?_sort={sort}&_count=1&_elements=id", cancellationToken);
                var resource = Resources(bundle).FirstOrDefault();
                if (resource.ValueKind == JsonValueKind.Object && resource.TryGetProperty("meta", out var meta))
                {
                    return ParseFhirDate(GetString(meta, "lastUpdated"));
                }
            }
            catch (HttpRequestException)
            {
                // Sorting may be unsupported; fall back to paging.
            }

            return null;
        }

        private static IEnumerable<JsonElement> Resources(JsonDocument bundle)
        {
            if (bundle.RootElement.TryGetProperty("entry", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                {
                    if (entry.TryGetProperty("resource", out var resource)
                        && (!entry.TryGetProperty("search", out var search) || GetString(search, "mode") is null or "match"))
                    {
                        yield return resource;
                    }
                }
            }
        }

        private static string NextLink(JsonDocument bundle)
        {
            if (bundle.RootElement.TryGetProperty("link", out var links) && links.ValueKind == JsonValueKind.Array)
            {
                foreach (var link in links.EnumerateArray())
                {
                    if (GetString(link, "relation") == "next")
                    {
                        return GetString(link, "url");
                    }
                }
            }

            return null;
        }

        private static string GetString(JsonElement element, string property)
        {
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        private static void WriteStats(SampleSet samples, int shardCount, TextWriter log)
        {
            var observations = samples.Patients.SelectMany(p => p.Observations).ToList();
            log.WriteLine($"Patients: {samples.Patients.Count}, with identifiers: {samples.Patients.Count(p => p.Identifiers.Count > 0)}, with Observations: {samples.Patients.Count(p => p.Observations.Count > 0)}");
            log.WriteLine($"Observations: {observations.Count}, with code: {observations.Count(o => o.Code != null)}, with date: {observations.Count(o => o.Date != null)}, distinct codes: {observations.Select(o => o.Code).Where(c => c != null).Distinct(StringComparer.Ordinal).Count()}");
            var byShard = samples.Patients.GroupBy(p => ShardPlacement.GetShard(p.Id, shardCount)).ToDictionary(g => g.Key, g => g.Count());
            log.WriteLine($"Patients per shard (N={shardCount}): " + string.Join(", ", Enumerable.Range(0, shardCount).Select(s => string.Create(CultureInfo.InvariantCulture, $"{s}:{byShard.GetValueOrDefault(s)}"))));
        }

        private sealed class SamplerHttp
        {
            private readonly HttpClient _client;
            private readonly string _endpoint;
            private readonly TimeSpan _timeout;

            public SamplerHttp(HttpClient client, string endpoint, TimeSpan timeout)
            {
                _client = client;
                _endpoint = endpoint;
                _timeout = timeout;
            }

            public async Task<JsonDocument> GetJsonAsync(string relativeOrAbsoluteUrl, CancellationToken cancellationToken)
            {
                var uri = Uri.TryCreate(relativeOrAbsoluteUrl, UriKind.Absolute, out var absolute) ? absolute : FhirHttp.BuildUri(_endpoint, relativeOrAbsoluteUrl);
                for (int attempt = 1; ; attempt++)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(_timeout);
                    using var response = await _client.GetAsync(uri, timeout.Token);
                    if ((response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.ServiceUnavailable) && attempt < 5)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        var body = await response.Content.ReadAsStringAsync(timeout.Token);
                        throw new HttpRequestException($"GET {uri} returned {(int)response.StatusCode}: {body[..Math.Min(body.Length, 500)]}", null, response.StatusCode);
                    }

                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                    return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
                }
            }
        }
    }
}
