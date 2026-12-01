// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Runs a diff query against one server and reduces the response to keys, versions and content hashes.
    /// </summary>
    internal static class DiffCollector
    {
        public const string DiffTagCode = "shard-diff";

        public static async Task<DiffResultSet> CollectAsync(FhirJsonClient client, DiffQuery query, int maxPages, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(client);
            ArgumentNullException.ThrowIfNull(query);
            var set = new DiffResultSet();
            string next = query.Query;
            try
            {
                while (next != null)
                {
                    using var response = await client.SendAsync(HttpMethod.Get, next, null, null, cancellationToken);
                    set.Status = response.Status;
                    if (!response.IsSuccess || response.Json == null)
                    {
                        set.Error = Truncate(response.Text);
                        return set;
                    }

                    set.Pages++;
                    if (query.Kind == DiffKind.Read)
                    {
                        AddResource(set, response.Json.RootElement, query, false);
                        return set;
                    }

                    AddPage(set, response.Json.RootElement, query);
                    var includes = FhirBundle.IncludesLink(response.Json.RootElement);
                    if (includes != null && !await AddIncludesAsync(client, set, includes, query, maxPages, cancellationToken))
                    {
                        return set;
                    }

                    next = query.Kind == DiffKind.Count ? null : FhirBundle.NextLink(response.Json.RootElement);
                    if (next != null && set.Pages >= maxPages)
                    {
                        set.Truncated = true;
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                set.Status = 0;
                set.Error = ex.Message;
            }

            return set;
        }

        /// <summary>
        /// Adds one bundle page: matches in order, includes by key, and the first total seen. OperationOutcome entries are skipped.
        /// </summary>
        public static void AddPage(DiffResultSet set, JsonElement bundle, DiffQuery query)
        {
            ArgumentNullException.ThrowIfNull(set);
            ArgumentNullException.ThrowIfNull(query);
            set.Total ??= FhirBundle.Total(bundle);
            foreach (var (resource, mode) in FhirBundle.Entries(bundle))
            {
                if (mode == "outcome" || FhirBundle.GetString(resource, "resourceType") == "OperationOutcome")
                {
                    continue;
                }

                AddResource(set, resource, query, mode == "include");
            }
        }

        /// <summary>
        /// Adds one $includes page: every resource is an include, whatever its search mode. OperationOutcome entries are skipped.
        /// </summary>
        public static void AddIncludesPage(DiffResultSet set, JsonElement bundle, DiffQuery query)
        {
            ArgumentNullException.ThrowIfNull(set);
            ArgumentNullException.ThrowIfNull(query);
            foreach (var (resource, mode) in FhirBundle.Entries(bundle))
            {
                if (mode == "outcome" || FhirBundle.GetString(resource, "resourceType") == "OperationOutcome")
                {
                    continue;
                }

                AddResource(set, resource, query, true);
            }
        }

        public static void AddResource(DiffResultSet set, JsonElement resource, DiffQuery query, bool include)
        {
            ArgumentNullException.ThrowIfNull(set);
            ArgumentNullException.ThrowIfNull(query);
            var key = FhirBundle.Key(resource);
            if (key == null)
            {
                return;
            }

            if (IsHarnessResource(resource))
            {
                set.Excluded++;
                set.ExcludedKeys.Add(key);
                return;
            }

            var version = resource.TryGetProperty("meta", out var meta) ? FhirBundle.GetString(meta, "versionId") : null;
            if (query.Kind == DiffKind.History)
            {
                key += "/_history/" + version;
            }

            var entry = new DiffEntry(key, version, query.IdsOnly ? null : Hash(resource), SortValue(resource, query.Sort));
            if (include)
            {
                set.Includes[key] = entry;
            }
            else
            {
                set.Matches.Add(entry);
            }
        }

        /// <summary>
        /// Returns whether the resource was written by the load harness or a diff write scenario (tagged shard-load or shard-diff).
        /// </summary>
        public static bool IsHarnessResource(JsonElement resource)
        {
            if (!resource.TryGetProperty("meta", out var meta) || !meta.TryGetProperty("tag", out var tags) || tags.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            return tags.EnumerateArray().Any(t =>
                FhirBundle.GetString(t, "system") == ObservationFactory.TagSystem
                && FhirBundle.GetString(t, "code") is ObservationFactory.TagCode or DiffTagCode);
        }

        /// <summary>
        /// Hashes the resource's canonical JSON (properties sorted), without meta.lastUpdated and meta.versionId, which reflect when
        /// each server stored the resource rather than what the query returned.
        /// </summary>
        public static string Hash(JsonElement resource)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                WriteCanonical(writer, resource, isRoot: true);
            }

            return Convert.ToHexString(SHA256.HashData(buffer.ToArray()), 0, 8);
        }

        /// <summary>
        /// Returns the value a server sorts the resource by, for the sort parameters the corpus uses; null when unknown (order is then
        /// compared strictly).
        /// </summary>
        public static string SortValue(JsonElement resource, string sort)
        {
            if (string.IsNullOrEmpty(sort))
            {
                return null;
            }

            var values = new List<string>();
            foreach (var raw in sort.Split(','))
            {
                bool descending = raw.Trim().StartsWith('-');
                var param = raw.Trim().TrimStart('-');
                string value = param switch
                {
                    "_id" => FhirBundle.GetString(resource, "id"),
                    "_lastUpdated" => resource.TryGetProperty("meta", out var meta) ? FhirBundle.GetString(meta, "lastUpdated") : null,
                    "birthdate" => FhirBundle.GetString(resource, "birthDate"),
                    "family" => Extreme(resource, "name", n => FhirBundle.GetString(n, "family"), descending),
                    "date" => FhirBundle.GetString(resource, "effectiveDateTime")
                        ?? FhirBundle.GetString(resource, "effectiveInstant")
                        ?? (resource.TryGetProperty("effectivePeriod", out var period) ? FhirBundle.GetString(period, "start") : null)
                        ?? FhirBundle.GetString(resource, "issued")
                        ?? FhirBundle.GetString(resource, "date"),
                    _ => null,
                };

                if (value == null && param is not ("_id" or "_lastUpdated" or "birthdate" or "family" or "date"))
                {
                    return null;
                }

                values.Add(value ?? string.Empty);
            }

            return string.Join('|', values);
        }

        /// <summary>
        /// Follows a search page's $includes link and its next links, adding every non-OperationOutcome entry as an include, so that
        /// truncated _include/_revinclude results are compared in full rather than as whichever subset each server returned first.
        /// Returns false when a page failed (the failure is recorded on the set).
        /// </summary>
        private static async Task<bool> AddIncludesAsync(FhirJsonClient client, DiffResultSet set, string link, DiffQuery query, int maxPages, CancellationToken cancellationToken)
        {
            var pages = 0;
            while (link != null)
            {
                if (pages >= maxPages)
                {
                    set.Truncated = true;
                    return true;
                }

                using var response = await client.SendAsync(HttpMethod.Get, link, null, null, cancellationToken);
                if (!response.IsSuccess || response.Json == null)
                {
                    set.Status = response.Status;
                    set.Error = "$includes: " + Truncate(response.Text);
                    return false;
                }

                pages++;
                set.IncludesPages++;
                AddIncludesPage(set, response.Json.RootElement, query);
                link = FhirBundle.NextLink(response.Json.RootElement);
            }

            return true;
        }

        /// <summary>
        /// Returns the lowest value (highest when descending) across the array, as the server sorts a multi-valued parameter.
        /// </summary>
        private static string Extreme(JsonElement resource, string property, Func<JsonElement, string> select, bool descending)
        {
            if (!resource.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var values = array.EnumerateArray().Select(select).Where(v => v != null).Order(StringComparer.OrdinalIgnoreCase).ToList();
            return values.Count == 0 ? null : descending ? values[^1] : values[0];
        }

        private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element, bool isRoot, bool isMeta = false)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        if (isMeta && property.Name is "lastUpdated" or "versionId")
                        {
                            continue;
                        }

                        writer.WritePropertyName(property.Name);
                        WriteCanonical(writer, property.Value, false, isRoot && property.Name == "meta");
                    }

                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in element.EnumerateArray())
                    {
                        WriteCanonical(writer, item, false);
                    }

                    writer.WriteEndArray();
                    break;
                default:
                    element.WriteTo(writer);
                    break;
            }
        }

        private static string Truncate(string text)
        {
            text ??= string.Empty;
            return text.Length <= 300 ? text : text[..300] + "...";
        }
    }
}
