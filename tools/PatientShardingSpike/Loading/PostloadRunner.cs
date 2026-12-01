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
        private readonly IFileStore _data;
        private readonly Uri _server;
        private readonly string _audience;
        private readonly int _parallelism;
        private readonly TextWriter _log;
        private readonly ConcurrentDictionary<string, int> _outcomes = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _failures = new();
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

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            string folder = CrossPatientEnricher.PostloadFolder;

            // Updates first (they move resources between patients), then deletes, then transactions that create new patients.
            List<string> updates = await ReadLinesAsync(FileStore.Combine(folder, "updates.ndjson"), cancellationToken);
            await SendAllAsync(http, "update", updates, line => ToRequest(HttpMethod.Put, line, withBody: true), cancellationToken);

            List<string> deletes = await ReadLinesAsync(FileStore.Combine(folder, "deletes.ndjson"), cancellationToken);
            await SendAllAsync(http, "delete", deletes, line => ToRequest(HttpMethod.Delete, line, withBody: false), cancellationToken);

            var bundles = new List<string>();
            await foreach (StoredFile file in _data.ListAsync(FileStore.Combine(folder, "transactions"), cancellationToken))
            {
                if (file.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    await using Stream stream = await _data.OpenReadAsync(file.Name, cancellationToken);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    bundles.Add(await reader.ReadToEndAsync(cancellationToken));
                }
            }

            await SendAllAsync(http, "transaction", bundles, body => (HttpMethod.Post, string.Empty, body), cancellationToken);

            foreach (KeyValuePair<string, int> outcome in _outcomes.OrderBy(o => o.Key, StringComparer.Ordinal))
            {
                _log.WriteLine($"  {outcome.Key,-20} {outcome.Value,8:N0}");
            }

            foreach (string failure in _failures.Take(10))
            {
                _log.WriteLine("  " + failure);
            }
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

        private async Task SendAllAsync(HttpClient http, string step, List<string> items, Func<string, (HttpMethod Method, string Path, string Body)> build, CancellationToken cancellationToken)
        {
            if (items.Count == 0)
            {
                return;
            }

            _log.WriteLine($"{step}: {items.Count:N0} requests to {_server}");
            await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = _parallelism, CancellationToken = cancellationToken }, async (item, ct) =>
            {
                (HttpMethod method, string path, string body) = build(item);
                using var request = new HttpRequestMessage(method, new Uri(_server, path));
                if (body != null)
                {
                    request.Content = new StringContent(body, Encoding.UTF8, "application/fhir+json");
                }

                await AuthorizeAsync(request, ct);
                using HttpResponseMessage response = await http.SendAsync(request, ct);
                int status = (int)response.StatusCode;
                _outcomes.AddOrUpdate($"{step} {status}", 1, (_, n) => n + 1);
                if (status is < 200 or >= 300)
                {
                    string detail = await response.Content.ReadAsStringAsync(ct);
                    _failures.Enqueue($"{step} {method} {path} -> {status}: {detail[..Math.Min(300, detail.Length)]}");
                }
            });
        }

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
}
