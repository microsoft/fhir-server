// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Identity;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Partitioning;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading
{
    /// <summary>One NDJSON file to import.</summary>
    internal sealed record ImportInput(string ResourceType, Uri Url, long Length);

    /// <summary>Builds and runs <c>$import</c> requests for one shard or for the single-database baseline.</summary>
    internal static class ImportRunner
    {
        public const string Baseline = "baseline";

        /// <summary>Target that imports every root-level NDJSON file of an ungrouped (non-partitioned) data set.</summary>
        public const string All = "all";

        /// <summary>
        /// Returns true for targets that select root-level ungrouped files: <c>all</c>, or a file-name prefix such as
        /// <c>mixed-</c> or <c>late-patients-</c>.
        /// </summary>
        public static bool IsUngroupedTarget(string target) =>
            string.Equals(target, All, StringComparison.OrdinalIgnoreCase)
            || (target.EndsWith('-', StringComparison.Ordinal) && !target.StartsWith("shard-", StringComparison.Ordinal));

        /// <summary>
        /// Gets the resource type of an ungrouped file such as <c>Observation.ndjson</c> or <c>Group-xpat.ndjson</c>, or null for
        /// mixed files (<c>mixed-*</c>, <c>late-patients-*</c>), whose <c>$import</c> input then omits the type.
        /// </summary>
        public static string TypeFromUngroupedName(string file)
        {
            int end = file.IndexOfAny(['-', '.']);
            string type = end < 0 ? file : file[..end];
            return type.Length > 0 && char.IsUpper(type[0]) ? type : null;
        }

        /// <summary>Gets the resource type from a partitioner file name such as <c>shard-00/Observation-c0-3-0001.ndjson</c>.</summary>
        public static string TypeFromPartitionedName(string name)
        {
            string file = name[(name.LastIndexOf('/', StringComparison.Ordinal) + 1)..];
            return file[..file.IndexOf('-', StringComparison.Ordinal)];
        }

        /// <summary>
        /// Lists the inputs for a target: <c>shard-NN</c> plus <c>shared</c> for a shard, or every <c>shard-*</c> plus <c>shared</c>
        /// for the baseline. Routing files and manifests are skipped.
        /// </summary>
        public static async Task<IReadOnlyList<ImportInput>> ListInputsAsync(IFileStore store, string target, CancellationToken cancellationToken)
        {
            var inputs = new List<ImportInput>();
            await foreach (StoredFile file in store.ListAsync(string.Empty, cancellationToken))
            {
                string[] parts = file.Name.Split('/');
                if (!parts[^1].EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase) || file.Length == 0 || parts.Any(p => p.StartsWith('_', StringComparison.Ordinal)))
                {
                    continue;
                }

                if (IsUngroupedTarget(target))
                {
                    // Ungrouped input (shuffle output or one file per type): every root-level file, or those matching the prefix.
                    if (parts.Length == 1 && (string.Equals(target, All, StringComparison.OrdinalIgnoreCase) || parts[0].StartsWith(target, StringComparison.Ordinal)))
                    {
                        inputs.Add(new ImportInput(TypeFromUngroupedName(parts[0]), store.GetUri(file.Name), file.Length));
                    }

                    continue;
                }

                if (parts.Length != 2)
                {
                    continue;
                }

                bool include = string.Equals(parts[0], Partitioner.SharedFolder, StringComparison.Ordinal)
                    || (string.Equals(target, Baseline, StringComparison.OrdinalIgnoreCase)
                        ? parts[0].StartsWith("shard-", StringComparison.Ordinal)
                        : string.Equals(parts[0], target, StringComparison.Ordinal));
                if (include)
                {
                    inputs.Add(new ImportInput(TypeFromPartitionedName(file.Name), store.GetUri(file.Name), file.Length));
                }
            }

            // Shared reference types first, then by type (mixed files last); within a type, larger files first.
            return inputs
                .OrderBy(i => i.Url.AbsolutePath.Contains("/" + Partitioner.SharedFolder + "/", StringComparison.Ordinal) ? 0 : 1)
                .ThenBy(i => i.ResourceType ?? "~", StringComparer.Ordinal)
                .ThenByDescending(i => i.Length)
                .ToList();
        }

        /// <summary>Builds the <c>$import</c> Parameters resource.</summary>
        /// <param name="inputs">The files to import.</param>
        /// <param name="mode">InitialLoad or IncrementalLoad.</param>
        /// <param name="inputSource">Optional inputSource URI. It is part of the job definition the server deduplicates on, so a new value re-runs a failed range.</param>
        public static JsonObject BuildRequest(IEnumerable<ImportInput> inputs, string mode, string inputSource = null)
        {
            var parameters = new JsonArray
            {
                new JsonObject { ["name"] = "inputFormat", ["valueString"] = "application/fhir+ndjson" },
                new JsonObject { ["name"] = "mode", ["valueString"] = mode },
            };

            if (!string.IsNullOrEmpty(inputSource))
            {
                parameters.Add(new JsonObject { ["name"] = "inputSource", ["valueUri"] = inputSource });
            }

            foreach (ImportInput input in inputs)
            {
                parameters.Add(new JsonObject
                {
                    ["name"] = "input",
                    ["part"] = input.ResourceType == null
                        ? new JsonArray { new JsonObject { ["name"] = "url", ["valueUri"] = input.Url.ToString() } }
                        : new JsonArray
                        {
                            new JsonObject { ["name"] = "type", ["valueString"] = input.ResourceType },
                            new JsonObject { ["name"] = "url", ["valueUri"] = input.Url.ToString() },
                        },
                });
            }

            return new JsonObject { ["resourceType"] = "Parameters", ["parameter"] = parameters };
        }

        /// <summary>Submits the request and, when <paramref name="wait"/> is set, polls until the import completes.</summary>
        public static async Task<TimeSpan> RunAsync(Uri server, JsonObject request, string audience, bool wait, TextWriter log, CancellationToken cancellationToken)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            DefaultAzureCredential credential = string.IsNullOrEmpty(audience) ? null : new DefaultAzureCredential();

            async Task AuthorizeAsync(HttpRequestMessage message)
            {
                if (credential != null)
                {
                    AccessToken token = await credential.GetTokenAsync(new TokenRequestContext([audience.TrimEnd('/') + "/.default"]), cancellationToken);
                    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
                }
            }

            var stopwatch = Stopwatch.StartNew();
            using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(server, "$import"));
            post.Headers.Add("Prefer", "respond-async");
            post.Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/fhir+json");
            await AuthorizeAsync(post);
            using HttpResponseMessage accepted = await http.SendAsync(post, cancellationToken);
            if (accepted.StatusCode != HttpStatusCode.Accepted)
            {
                throw new InvalidOperationException($"$import returned {(int)accepted.StatusCode}: {await accepted.Content.ReadAsStringAsync(cancellationToken)}");
            }

            Uri status = accepted.Content.Headers.ContentLocation ?? accepted.Headers.Location;
            log.WriteLine($"Import accepted: {status}");
            if (!wait)
            {
                return stopwatch.Elapsed;
            }

            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
                using var get = new HttpRequestMessage(HttpMethod.Get, status);
                await AuthorizeAsync(get);
                using HttpResponseMessage response = await http.SendAsync(get, cancellationToken);
                string body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.StatusCode == HttpStatusCode.Accepted)
                {
                    log.WriteLine($"[{stopwatch.Elapsed:hh\\:mm\\:ss}] import running");
                    continue;
                }

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    throw new InvalidOperationException($"Import failed with {(int)response.StatusCode}: {body}");
                }

                using JsonDocument result = JsonDocument.Parse(body);
                long imported = 0;
                long errors = 0;
                foreach (JsonElement output in result.RootElement.GetProperty("output").EnumerateArray())
                {
                    imported += output.GetProperty("count").GetInt64();
                }

                if (result.RootElement.TryGetProperty("error", out JsonElement errorArray))
                {
                    foreach (JsonElement error in errorArray.EnumerateArray())
                    {
                        errors += error.GetProperty("count").GetInt64();
                    }
                }

                log.WriteLine($"Import completed in {stopwatch.Elapsed}: {imported:N0} resources, {errors:N0} errors.");
                return stopwatch.Elapsed;
            }
        }
    }
}
