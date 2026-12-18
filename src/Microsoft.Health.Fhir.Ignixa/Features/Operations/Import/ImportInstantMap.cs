// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Ignixa.Abstractions;

namespace Microsoft.Health.Fhir.Ignixa.Features.Operations.Import
{
    internal sealed class ImportInstantMap
    {
        private readonly Dictionary<string, Dictionary<string, string>> _fields = new(StringComparer.Ordinal);

        internal ImportInstantMap(IFhirSchemaProvider schema)
        {
            var pending = new Queue<string>(schema.ResourceTypeNames);
            while (pending.TryDequeue(out string type))
            {
                if (_fields.ContainsKey(type) || schema.GetTypeDefinition(type) is not { } definition)
                {
                    continue;
                }

                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                _fields.Add(type, fields);
                foreach (ITypeExtended child in definition.Children.OfType<ITypeExtended>())
                {
                    foreach (ITypeReference reference in child.Types)
                    {
                        string name = child.Info.Name;
                        string target = reference.Code;
                        if (child.Info.IsChoiceElement)
                        {
                            name += char.ToUpperInvariant(target[0]) + target[1..];
                        }

                        if (child.ContentReference is { } path)
                        {
                            target = path.TrimStart('#');
                        }
                        else if (target is "BackboneElement" or "Element")
                        {
                            target = type + "." + name;
                        }

                        if (schema.GetTypeDefinition(target)?.Info.IsPrimitive == true)
                        {
                            fields["_" + name] = "Element";
                            if (target != "instant")
                            {
                                continue;
                            }
                        }

                        fields[name] = target;
                    }
                }

                foreach (string target in fields.Values)
                {
                    if (target is not ("instant" or "Resource"))
                    {
                        pending.Enqueue(target);
                    }
                }
            }

            // Propagate reachability to a fixed point, including recursive backbone and Extension paths.
            var reachable = new HashSet<string>(StringComparer.Ordinal) { "instant", "Resource" };
            int previousCount;
            do
            {
                previousCount = reachable.Count;
                foreach (var (type, fields) in _fields)
                {
                    if (fields.Values.Any(reachable.Contains))
                    {
                        reachable.Add(type);
                    }
                }
            }
            while (reachable.Count != previousCount);

            foreach (var fields in _fields.Values)
            {
                foreach (var (name, target) in fields)
                {
                    if (!reachable.Contains(target))
                    {
                        fields.Remove(name);
                    }
                }
            }
        }

        internal void Normalize(JsonNode node, string type)
        {
            if (node is JsonArray array)
            {
                for (int i = 0; i < array.Count; i++)
                {
                    Normalize(array[i], type);
                }
            }
            else if (node is JsonObject obj)
            {
                if (type == "Resource")
                {
                    type = obj["resourceType"]?.GetValue<string>();
                }

                if (type != null && _fields.TryGetValue(type, out var fields))
                {
                    for (int i = 0; i < obj.Count; i++)
                    {
                        var (name, child) = obj.GetAt(i);
                        if (fields.TryGetValue(name, out string target))
                        {
                            Normalize(child, target);
                        }
                    }
                }
            }
            else if (type == "instant" && node is JsonValue value)
            {
                string original = value.GetValue<string>();
                string normalized = ImportInstant.Normalize(original);
                if (normalized != original)
                {
                    value.ReplaceWith(normalized);
                }
            }
        }
    }
}
