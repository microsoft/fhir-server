// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading
{
    /// <summary>Finds every <c>reference</c> string in a resource, by JSON path, so a read-back copy can be compared at the same path.</summary>
    internal static class JsonReferences
    {
        /// <summary>Yields (path, reference) for every <c>{"reference": "..."}</c> in <paramref name="resource"/>; paths look like <c>performer/0/reference</c>.</summary>
        public static IEnumerable<(string Path, string Reference)> Walk(JsonElement resource)
        {
            var found = new List<(string Path, string Reference)>();
            Visit(resource, string.Empty, found);
            return found;
        }

        /// <summary>Returns the string at <paramref name="path"/> (as produced by <see cref="Walk"/>), or null.</summary>
        public static string ValueAt(JsonElement resource, string path)
        {
            JsonElement current = resource;
            foreach (string segment in path.Split('/'))
            {
                if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out JsonElement child))
                {
                    current = child;
                }
                else if (current.ValueKind == JsonValueKind.Array && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < current.GetArrayLength())
                {
                    current = current[index];
                }
                else
                {
                    return null;
                }
            }

            return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
        }

        /// <summary>Parses <c>Patient?identifier=&lt;escaped system&gt;|&lt;escaped value&gt;</c>.</summary>
        public static (string System, string Value) ParseConditional(string reference)
        {
            string query = reference[(reference.IndexOf("identifier=", StringComparison.Ordinal) + "identifier=".Length)..];
            int bar = query.IndexOf('|', StringComparison.Ordinal);
            return (Uri.UnescapeDataString(query[..bar]), Uri.UnescapeDataString(query[(bar + 1)..]));
        }

        /// <summary>Builds <c>Patient?identifier=&lt;escaped system&gt;|&lt;escaped value&gt;</c>.</summary>
        public static string Conditional(string system, string value) =>
            string.Concat("Patient?identifier=", Uri.EscapeDataString(system), "|", Uri.EscapeDataString(value));

        private static void Visit(JsonElement element, string path, List<(string Path, string Reference)> found)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        string child = path.Length == 0 ? property.Name : string.Concat(path, "/", property.Name);
                        if (property.NameEquals("reference") && property.Value.ValueKind == JsonValueKind.String)
                        {
                            found.Add((child, property.Value.GetString()));
                        }
                        else if (!property.NameEquals("contained"))
                        {
                            Visit(property.Value, child, found);
                        }
                    }

                    break;
                case JsonValueKind.Array:
                    int index = 0;
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        Visit(item, string.Concat(path, "/", index.ToString(CultureInfo.InvariantCulture)), found);
                        index++;
                    }

                    break;
            }
        }
    }
}
