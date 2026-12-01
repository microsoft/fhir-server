// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Identity;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Enrichment;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading
{
    /// <summary>
    /// Applies the enricher's <c>_postload</c> changes over REST after <c>$import</c>: subject-changing updates (PUT),
    /// Patient deletes (DELETE) and transaction bundles with <c>urn:uuid</c> and conditional references (POST). These
    /// cannot go through an InitialLoad import. Run the same postload against the sharded server and the baseline.
    /// </summary>
    internal sealed class PostloadRunner
    {
        /// <summary>Response header with the number of whole-transaction retries (sharded server only).</summary>
        public const string RetriesHeader = "x-ms-sharding-transaction-retries";

        /// <summary>Response header with the number of databases a transaction wrote (sharded server only).</summary>
        public const string ShardsHeader = "x-ms-sharding-transaction-shards";

        private readonly IFileStore _data;
        private readonly Uri _server;
        private readonly string _audience;
        private readonly int _parallelism;
        private readonly TextWriter _log;
        private readonly ConcurrentDictionary<string, int> _outcomes = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _failures = new();
        private readonly ConcurrentQueue<PostloadRequestResult> _results = new();
        private readonly object _tokenGate = new();
        private DefaultAzureCredential _credential;
        private Task<AccessToken> _token;

        public PostloadRunner(IFileStore data, Uri server, string audience, int parallelism, TextWriter log)
        {
            _data = data;
            _server = server.AbsoluteUri.EndsWith('/', StringComparison.Ordinal) ? server : new Uri(server.AbsoluteUri + "/");
            _audience = audience;
            _parallelism = Math.Max(1, parallelism);
            _log = log;
        }

        /// <summary>Gets the number of requests per <c>{step} {status}</c>.</summary>
        public IReadOnlyDictionary<string, int> Outcomes => _outcomes;

        /// <summary>Gets the number of requests that did not return a 2xx status.</summary>
        public int Failed => _failures.Count;

        /// <summary>Gets every request's outcome, including transaction headers and entry locations.</summary>
        public IReadOnlyList<PostloadRequestResult> Results => _results.OrderBy(r => r.Step, StringComparer.Ordinal).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            string folder = CrossPatientEnricher.PostloadFolder;

            // Updates first (they move resources between patients), then deletes, then transactions that create new patients.
            List<(string Key, string Item)> updates = (await ReadLinesAsync(FileStore.Combine(folder, "updates.ndjson"), cancellationToken)).Select(l => (KeyOf(l), l)).ToList();
            await SendAllAsync(http, "update", updates, line => ToRequest(HttpMethod.Put, line, withBody: true), cancellationToken);

            List<(string Key, string Item)> deletes = (await ReadLinesAsync(FileStore.Combine(folder, "deletes.ndjson"), cancellationToken)).Select(l => (KeyOf(l), l)).ToList();
            await SendAllAsync(http, "delete", deletes, line => ToRequest(HttpMethod.Delete, line, withBody: false), cancellationToken);

            var bundles = new List<(string Key, string Item)>();
            await foreach (StoredFile file in _data.ListAsync(FileStore.Combine(folder, "transactions"), cancellationToken))
            {
                if (file.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    await using Stream stream = await _data.OpenReadAsync(file.Name, cancellationToken);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    bundles.Add((file.Name[(file.Name.LastIndexOf('/', StringComparison.Ordinal) + 1)..], await reader.ReadToEndAsync(cancellationToken)));
                }
            }

            await SendAllAsync(http, "transaction", bundles, body => (HttpMethod.Post, string.Empty, body), cancellationToken);

            foreach (KeyValuePair<string, int> outcome in _outcomes.OrderBy(o => o.Key, StringComparer.Ordinal))
            {
                _log.WriteLine($"  {outcome.Key,-20} {outcome.Value,8:N0}");
            }

            List<PostloadRequestResult> transactions = _results.Where(r => r.Step == "transaction").ToList();
            if (transactions.Count > 0)
            {
                _log.WriteLine($"  {ShardsHeader}: {Distribution(transactions.Select(t => t.TransactionShards))}");
                _log.WriteLine($"  {RetriesHeader}: {Distribution(transactions.Select(t => t.TransactionRetries))}");
                _log.WriteLine($"  latency ms (transaction): p50 {Percentile(transactions, 0.5)}, p95 {Percentile(transactions, 0.95)}, max {transactions.Max(t => t.ElapsedMs)}");
            }

            foreach (string failure in _failures)
            {
                _log.WriteLine("  " + failure);
            }
        }

        /// <summary>Writes every request's outcome as JSON (input for <c>verify --after-postload</c>).</summary>
        public async Task WriteResultsAsync(string path, CancellationToken cancellationToken)
        {
            var document = new PostloadResults(_server.AbsoluteUri, Results);
            await using FileStream stream = File.Create(path);
            await JsonSerializer.SerializeAsync(stream, document, PostloadResults.SerializerOptions, cancellationToken);
        }

        private static string Distribution(IEnumerable<string> values) =>
            string.Join(", ", values.GroupBy(v => v ?? "(absent)", StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}: {g.Count()}"));

        private static long Percentile(List<PostloadRequestResult> results, double p)
        {
            List<long> sorted = results.Select(r => r.ElapsedMs).Order().ToList();
            return sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)];
        }

        private static string KeyOf(string line)
        {
            using JsonDocument document = JsonDocument.Parse(line);
            return string.Concat(document.RootElement.GetProperty("resourceType").GetString(), "/", document.RootElement.GetProperty("id").GetString());
        }

        private static List<PostloadEntryResult> ReadEntries(string body)
        {
            var entries = new List<PostloadEntryResult>();
            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("entry", out JsonElement array) && array.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement entry in array.EnumerateArray())
                    {
                        if (entry.TryGetProperty("response", out JsonElement response))
                        {
                            entries.Add(new PostloadEntryResult(
                                response.TryGetProperty("status", out JsonElement status) ? status.GetString() : null,
                                response.TryGetProperty("location", out JsonElement location) ? location.GetString() : null));
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Not a bundle; the status and body are recorded as a failure.
            }

            return entries;
        }

        private static (HttpMethod Method, string Path, string Body) ToRequest(HttpMethod method, string line, bool withBody)
        {
            using JsonDocument document = JsonDocument.Parse(line);
            string type = document.RootElement.GetProperty("resourceType").GetString();
            string id = document.RootElement.GetProperty("id").GetString();
            return (method, string.Concat(type, "/", Uri.EscapeDataString(id)), withBody ? line : null);
        }

        private async Task<List<string>> ReadLinesAsync(string name, CancellationToken cancellationToken)
        {
            var lines = new List<string>();
            await foreach (StoredFile file in _data.ListAsync(name, cancellationToken))
            {
                if (!string.Equals(file.Name, name, StringComparison.Ordinal))
                {
                    continue;
                }

                await using Stream stream = await _data.OpenReadAsync(file.Name, cancellationToken);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                for (string line = await reader.ReadLineAsync(cancellationToken); line != null; line = await reader.ReadLineAsync(cancellationToken))
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        lines.Add(line);
                    }
                }
            }

            return lines;
        }

        private async Task SendAllAsync(HttpClient http, string step, List<(string Key, string Item)> items, Func<string, (HttpMethod Method, string Path, string Body)> build, CancellationToken cancellationToken)
        {
            if (items.Count == 0)
            {
                return;
            }

            _log.WriteLine($"{step}: {items.Count:N0} requests to {_server}");
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = _parallelism, CancellationToken = cancellationToken }, async (item, ct) =>
            {
                (HttpMethod method, string path, string body) = build(item.Item);
                using var request = new HttpRequestMessage(method, new Uri(_server, path));
                if (body != null)
                {
                    request.Content = new StringContent(body, Encoding.UTF8, "application/fhir+json");
                }

                await AuthorizeAsync(request, ct);
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                using HttpResponseMessage response = await http.SendAsync(request, ct);
                string detail = await response.Content.ReadAsStringAsync(ct);
                long elapsedMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                int status = (int)response.StatusCode;
                bool ok = status is >= 200 and < 300;
                _outcomes.AddOrUpdate($"{step} {status}", 1, (_, n) => n + 1);
                if (!ok)
                {
                    _failures.Enqueue($"{step} {method} {item.Key} -> {status}: {detail}");
                }

                _results.Enqueue(new PostloadRequestResult(
                    step,
                    item.Key,
                    status,
                    elapsedMs,
                    Header(response, ShardsHeader),
                    Header(response, RetriesHeader),
                    step == "transaction" && ok ? ReadEntries(detail) : [],
                    ok ? null : detail));
            });

            _log.WriteLine($"{step}: done in {stopwatch.Elapsed.TotalSeconds:F1} s");
        }

        private static string Header(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out IEnumerable<string> values) ? string.Join(",", values) : null;

        private async Task AuthorizeAsync(HttpRequestMessage message, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(_audience))
            {
                return;
            }

            Task<AccessToken> token;
            lock (_tokenGate)
            {
                if (_token == null || _token.IsFaulted || _token.IsCanceled || (_token.IsCompletedSuccessfully && _token.Result.ExpiresOn < DateTimeOffset.UtcNow.AddMinutes(5)))
                {
                    _credential ??= new DefaultAzureCredential();
                    _token = _credential.GetTokenAsync(new TokenRequestContext([_audience.TrimEnd('/') + "/.default"]), CancellationToken.None).AsTask();
                }

                token = _token;
            }

            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", (await token.WaitAsync(cancellationToken)).Token);
        }
    }

    /// <summary>One transaction response entry.</summary>
    internal sealed record PostloadEntryResult(string Status, string Location);

    /// <summary>The outcome of one postload request.</summary>
    /// <param name="Step"><c>update</c>, <c>delete</c> or <c>transaction</c>.</param>
    /// <param name="Key"><c>Type/id</c> for updates and deletes; the bundle file name for transactions.</param>
    /// <param name="Status">HTTP status.</param>
    /// <param name="ElapsedMs">Request latency.</param>
    /// <param name="TransactionShards">The <c>x-ms-sharding-transaction-shards</c> header, when present.</param>
    /// <param name="TransactionRetries">The <c>x-ms-sharding-transaction-retries</c> header, when present.</param>
    /// <param name="Entries">Transaction response entries, in request order.</param>
    /// <param name="Error">The full response body of a failed request.</param>
    internal sealed record PostloadRequestResult(
        string Step,
        string Key,
        int Status,
        long ElapsedMs,
        string TransactionShards,
        string TransactionRetries,
        IReadOnlyList<PostloadEntryResult> Entries,
        string Error)
    {
        public bool Succeeded => Status is >= 200 and < 300;
    }

    /// <summary>What <c>postload --results</c> writes.</summary>
    internal sealed record PostloadResults(string Server, IReadOnlyList<PostloadRequestResult> Requests)
    {
        public static readonly JsonSerializerOptions SerializerOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };

        public static async Task<PostloadResults> ReadAsync(string path, CancellationToken cancellationToken)
        {
            await using FileStream stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<PostloadResults>(stream, SerializerOptions, cancellationToken);
        }
    }
}
