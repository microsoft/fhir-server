// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Helpers for reading FHIR search bundles.
    /// </summary>
    internal static class FhirBundle
    {
        /// <summary>
        /// Returns each entry's resource and search mode ("match", "include" or "outcome"; "match" when absent).
        /// </summary>
        public static IEnumerable<(JsonElement Resource, string Mode)> Entries(JsonElement bundle)
        {
            if (bundle.ValueKind == JsonValueKind.Object && bundle.TryGetProperty("entry", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                {
                    if (entry.TryGetProperty("resource", out var resource))
                    {
                        var mode = entry.TryGetProperty("search", out var search) ? GetString(search, "mode") : null;
                        yield return (resource, mode ?? "match");
                    }
                }
            }
        }

        public static IEnumerable<JsonElement> Matches(JsonDocument bundle)
        {
            ArgumentNullException.ThrowIfNull(bundle);
            return Entries(bundle.RootElement).Where(e => e.Mode == "match").Select(e => e.Resource);
        }

        public static IEnumerable<JsonElement> Includes(JsonDocument bundle)
        {
            ArgumentNullException.ThrowIfNull(bundle);
            return Entries(bundle.RootElement).Where(e => e.Mode == "include").Select(e => e.Resource);
        }

        public static string NextLink(JsonElement bundle)
        {
            return Link(bundle, "next", null);
        }

        /// <summary>
        /// Returns the 'related' link to the server's $includes operation, which a search page carries when its _include/_revinclude
        /// results were truncated; null when the page's includes are complete.
        /// </summary>
        public static string IncludesLink(JsonElement bundle)
        {
            return Link(bundle, "related", "$includes");
        }

        private static string Link(JsonElement bundle, string relation, string urlContains)
        {
            if (bundle.ValueKind == JsonValueKind.Object && bundle.TryGetProperty("link", out var links) && links.ValueKind == JsonValueKind.Array)
            {
                foreach (var link in links.EnumerateArray())
                {
                    var url = GetString(link, "url");
                    if (GetString(link, "relation") == relation && url != null && (urlContains == null || url.Contains(urlContains, StringComparison.Ordinal)))
                    {
                        return url;
                    }
                }
            }

            return null;
        }

        public static long? Total(JsonElement bundle)
        {
            return bundle.ValueKind == JsonValueKind.Object && bundle.TryGetProperty("total", out var total) && total.ValueKind == JsonValueKind.Number && total.TryGetInt64(out var value)
                ? value
                : null;
        }

        public static string GetString(JsonElement element, string property)
        {
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        /// <summary>
        /// Returns "Type/id" for a resource, or null.
        /// </summary>
        public static string Key(JsonElement resource)
        {
            var type = GetString(resource, "resourceType");
            var id = GetString(resource, "id");
            return type == null || id == null ? null : type + "/" + id;
        }
    }
}
