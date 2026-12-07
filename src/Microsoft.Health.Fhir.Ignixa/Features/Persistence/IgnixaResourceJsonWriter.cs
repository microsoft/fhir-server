// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ignixa.Abstractions;
using Ignixa.Serialization.SourceNodes;
using Microsoft.Health.Fhir.Core.Extensions;

namespace Microsoft.Health.Fhir.Ignixa.Features.Persistence
{
    /// <summary>
    /// Writes a FHIR <see cref="ResourceJsonNode"/> to Firely-compatible canonical persistence JSON
    /// using only Ignixa's generated <see cref="IFhirSchemaProvider"/> and .NET primitives (no Firely SDK calls).
    /// </summary>
    internal static class IgnixaResourceJsonWriter
    {
        private static readonly Regex DecimalPattern = new(
            @"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex DateTimePattern = new(
            @"\A(?<y>[0-9]{4})(?:-(?<m>0[1-9]|1[0-2])(?:-(?<d>0[1-9]|[12][0-9]|3[01])(?:T(?<h>[01][0-9]|2[0-3]):(?<min>[0-5][0-9])(?::(?<s>[0-5][0-9]|60)(?:\.[0-9]+)?)?(?<tz>Z|[+-](?:0[0-9]|1[0-4]):[0-5][0-9])?)?)?)?\z",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex InstantPattern = new(
            @"\A(?<y>[0-9]{4})-(?<m>0[1-9]|1[0-2])-(?<d>0[1-9]|[12][0-9]|3[01])(?:T(?<h>[01][0-9]|2[0-3]):(?<min>[0-5][0-9]):(?<s>[0-5][0-9]|60)(?:\.[0-9]+)?(?<tz>Z|[+-](?:0[0-9]|1[0-4]):[0-5][0-9])?)?\z",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex TimePattern = new(
            @"\A([01][0-9]|2[0-3]):[0-5][0-9](?::([0-5][0-9]|60)(?:\.[0-9]+)?)?\z",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly ConcurrentDictionary<(IFhirSchemaProvider Schema, string TypeName), FrozenDictionary<string, ChildBinding>> ChildCache = new();

        public static string Write(
            ResourceJsonNode resource,
            IFhirSchemaProvider schema,
            string versionIdOverride = null,
            bool omitVersionId = false,
            int initialCapacity = 0,
            bool truncateDateTimeToDate = true)
        {
            var root = (JsonObject)resource.ToSourceNavigator().Meta<JsonNode>();
            var writer = new Writer(schema, versionIdOverride, omitVersionId, initialCapacity > 0 ? initialCapacity : 512, truncateDateTimeToDate);
            writer.WriteObject(root, null, null, root: true);
            return writer.Output.ToString();
        }

        private static FrozenDictionary<string, ChildBinding> GetChildMap(IFhirSchemaProvider schema, IType parent)
        {
            return ChildCache.GetOrAdd(
                (schema, parent.Info.Name),
                static (key, p) => BuildChildMap(key.Schema, p),
                parent);
        }

        private static FrozenDictionary<string, ChildBinding> BuildChildMap(IFhirSchemaProvider schema, IType parent)
        {
            var map = new Dictionary<string, ChildBinding>(StringComparer.Ordinal);
            foreach (IType child in parent.Children)
            {
                if (child is not ITypeExtended metadata)
                {
                    continue;
                }

                string childName = child.Info.Name;
                if (child.Info.IsChoiceElement)
                {
                    foreach (ITypeReference candidate in metadata.Types)
                    {
                        string code = candidate.Code;
                        if (string.IsNullOrEmpty(code))
                        {
                            continue;
                        }

                        IType target = schema.GetTypeDefinition(code);
                        if (target is null)
                        {
                            continue;
                        }

                        string concreteName = string.Create(
                            childName.Length + code.Length,
                            (childName, code),
                            static (span, state) =>
                            {
                                state.childName.AsSpan().CopyTo(span);
                                span[state.childName.Length] = char.ToUpperInvariant(state.code[0]);
                                state.code.AsSpan(1).CopyTo(span[(state.childName.Length + 1)..]);
                            });

                        map.TryAdd(concreteName, new ChildBinding(metadata, target, IsPrimitive(target)));
                    }
                }
                else
                {
                    IType target = ResolveNonChoiceTarget(schema, parent, childName, metadata);
                    if (target is not null)
                    {
                        map.TryAdd(childName, new ChildBinding(metadata, target, IsPrimitive(target)));
                    }
                }
            }

            return map.ToFrozenDictionary(StringComparer.Ordinal);
        }

        private static IType ResolveNonChoiceTarget(IFhirSchemaProvider schema, IType parent, string childName, ITypeExtended metadata)
        {
            if (metadata.ContentReference is { Length: > 0 } reference)
            {
                return schema.GetTypeDefinition(reference.TrimStart('#'));
            }

            string code = metadata.DefaultTypeName;
            if (code is "BackboneElement" or "BackboneType" or "Element"
                && schema.GetTypeDefinition($"{parent.Info.Name}.{childName}") is IType backbone)
            {
                return backbone;
            }

            return code is null ? null : schema.GetTypeDefinition(code);
        }

        private static bool IsPrimitive(IType type) => type.Info.IsPrimitive || type.Info.Name == "xhtml";

        private static bool IsEffectivelyEmpty(JsonNode node)
        {
            if (node is null)
            {
                return true;
            }

            if (node is JsonObject obj)
            {
                foreach ((_, JsonNode value) in obj)
                {
                    if (!IsEffectivelyEmpty(value))
                    {
                        return false;
                    }
                }

                return true;
            }

            if (node is JsonArray arr)
            {
                foreach (JsonNode item in arr)
                {
                    if (!IsEffectivelyEmpty(item))
                    {
                        return false;
                    }
                }

                return true;
            }

            return false;
        }

        private static bool IsReadableTemporal(string type, string text)
        {
            if (text.Length == 0)
            {
                return true;
            }

            return type switch
            {
                "date" => IsValidDateTime(text),
                "dateTime" => IsValidDateTime(text),
                "instant" => IsValidInstant(text),
                "time" => TimePattern.IsMatch(text),
                _ => throw new ArgumentOutOfRangeException(nameof(type)),
            };
        }

        private static bool IsValidDateTime(string text)
        {
            Match match = DateTimePattern.Match(text);
            if (!match.Success)
            {
                return false;
            }

            return ValidateCalendarAndTimezone(match);
        }

        private static bool TryParseInstant(string text, out DateTimeOffset parsed)
        {
            parsed = default;
            Match match = InstantPattern.Match(text);
            if (!match.Success || !ValidateCalendarAndTimezone(match))
            {
                return false;
            }

            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out parsed);
        }

        private static bool IsValidInstant(string text) => TryParseInstant(text, out _);

        private static bool ValidateCalendarAndTimezone(Match match)
        {
            int year = int.Parse(match.Groups["y"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
            if (year < 1)
            {
                return false;
            }

            Group monthGroup = match.Groups["m"];
            Group dayGroup = match.Groups["d"];
            if (monthGroup.Success && dayGroup.Success)
            {
                int month = int.Parse(monthGroup.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
                int day = int.Parse(dayGroup.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
                if (day > DateTime.DaysInMonth(year, month))
                {
                    return false;
                }
            }

            Group tzGroup = match.Groups["tz"];
            if (tzGroup.Success && tzGroup.Length == 6)
            {
                ReadOnlySpan<char> tzSpan = tzGroup.ValueSpan;
                int offsetHours = int.Parse(tzSpan.Slice(1, 2), NumberStyles.None, CultureInfo.InvariantCulture);
                int offsetMinutes = int.Parse(tzSpan.Slice(4, 2), NumberStyles.None, CultureInfo.InvariantCulture);
                if (offsetHours == 14 && offsetMinutes != 0)
                {
                    return false;
                }
            }

            return true;
        }

        private readonly record struct ChildBinding(ITypeExtended Definition, IType Type, bool IsPrimitive);

        private sealed class Writer
        {
            private readonly IFhirSchemaProvider _schema;
            private readonly string _versionIdOverride;
            private readonly bool _omitVersionId;
            private readonly bool _truncateDateTimeToDate;
            private readonly IType _metaType;
            private readonly IType _elementType;

            public Writer(IFhirSchemaProvider schema, string versionIdOverride, bool omitVersionId, int initialCapacity, bool truncateDateTimeToDate)
            {
                _schema = schema;
                _versionIdOverride = versionIdOverride;
                _omitVersionId = omitVersionId;
                _truncateDateTimeToDate = truncateDateTimeToDate;
                _metaType = schema.GetTypeDefinition("Meta");
                _elementType = schema.GetTypeDefinition("Element");
                Output = new StringBuilder(initialCapacity);
            }

            public StringBuilder Output { get; }

            public void WriteObject(JsonObject node, IType type, string path, bool root = false, bool editVersion = false)
            {
                bool isResource = root || type.Info.Name is "Resource" or "DomainResource";
                string resourceType = null;
                if (isResource)
                {
                    if (node["resourceType"] is not JsonValue discriminator
                        || !discriminator.TryGetValue(out resourceType)
                        || string.IsNullOrEmpty(resourceType))
                    {
                        throw Invalid(path is null ? "resourceType" : $"{path}.resourceType", "Expected a resource type name");
                    }

                    path ??= resourceType;
                    type = _schema.GetTypeDefinition(resourceType);
                    if (type is null || !type.Info.IsResource || type.Info.IsAbstract)
                    {
                        throw Invalid($"{path}.resourceType", $"Unknown resource type '{resourceType}'");
                    }
                }

                FrozenDictionary<string, ChildBinding> children = GetChildMap(_schema, type);

                int start = Output.Length;
                Output.Append('{');

                if (root)
                {
                    WritePropertyName("resourceType", start);
                    WriteString(resourceType);
                    WriteProperty(node, type, children, start, "id", node["id"], $"{path}.id");
                    WriteMeta(start, node["meta"], $"{path}.meta", editVersion: true);
                }

                bool replaceVersion = editVersion && _versionIdOverride is not null;
                bool removeVersion = editVersion && _omitVersionId;
                if (editVersion)
                {
                    if (replaceVersion)
                    {
                        WriteVersion(start);
                    }
                    else if (!removeVersion)
                    {
                        WriteRootMetaScalar(node, start, "versionId", "id", path);
                    }

                    WriteRootMetaScalar(node, start, "lastUpdated", "instant", path);
                }

                HashSet<string> writtenChoices = null;
                foreach ((string name, JsonNode value) in node)
                {
                    if ((root && name is "resourceType" or "id" or "_id" or "meta")
                        || ((removeVersion || replaceVersion) && name is "versionId" or "_versionId"))
                    {
                        continue;
                    }

                    if (isResource && name == "resourceType")
                    {
                        WritePropertyName(name, start);
                        WriteString(resourceType);
                    }
                    else if (isResource && name == "meta")
                    {
                        WriteMeta(start, value, $"{path}.meta", editVersion: false);
                    }
                    else
                    {
                        int before = Output.Length;
                        ITypeExtended definition = WriteProperty(node, type, children, start, name, value, $"{path}.{name}", rootMeta: editVersion);
                        if (definition is not null && Output.Length != before && definition.Info.IsChoiceElement && !definition.IsCollection
                            && !(writtenChoices ??= new HashSet<string>(StringComparer.Ordinal)).Add(definition.Info.Name))
                        {
                            throw Invalid($"{path}.{definition.Info.Name}", "Multiple values for a singleton choice");
                        }
                    }
                }

                Output.Append('}');
            }

            private void WriteRootMetaScalar(JsonObject meta, int start, string name, string type, string path)
            {
                string companionName = "_" + name;
                bool normalizeInstant = name == "lastUpdated";
                bool hasValue = meta.TryGetPropertyValue(name, out JsonNode value);
                string valuePath = $"{path}.{(hasValue ? name : companionName)}";
                if (normalizeInstant && hasValue && value is null)
                {
                    throw Invalid(valuePath, "Expected a FHIR instant or a full date");
                }

                if (PrimitiveValue(value, meta[companionName]) is { } scalar)
                {
                    WritePropertyName(name, start);
                    WritePrimitiveValue(scalar, type, valuePath, normalizeInstant);
                }
            }

            private void WriteMeta(int objectStart, JsonNode value, string path, bool editVersion)
            {
                if (value is null)
                {
                    if (editVersion && _versionIdOverride is not null)
                    {
                        WritePropertyName("meta", objectStart);
                        int metaStart = Output.Length;
                        Output.Append('{');
                        WriteVersion(metaStart);
                        Output.Append('}');
                    }

                    return;
                }

                if (value is not JsonObject meta)
                {
                    throw Invalid(path, "Expected a Meta object");
                }

                int start = Output.Length;
                WritePropertyName("meta", objectStart);
                int valueStart = Output.Length;
                WriteObject(meta, _metaType, path, editVersion: editVersion);
                if (Output.Length == valueStart + 2)
                {
                    Output.Length = start;
                }
            }

            private void WriteVersion(int objectStart)
            {
                WritePropertyName("versionId", objectStart);
                WriteString(_versionIdOverride);
            }

            private ITypeExtended WriteProperty(
                JsonObject node,
                IType parent,
                FrozenDictionary<string, ChildBinding> children,
                int objectStart,
                string name,
                JsonNode value,
                string path,
                bool rootMeta = false)
            {
                bool companion = name.Length > 0 && name[0] == '_';
                string elementName = companion ? name[1..] : name;

                if (!children.TryGetValue(elementName, out ChildBinding binding) || (companion && !binding.IsPrimitive))
                {
                    // Firely's FhirJsonParser(PermissiveParsing = true) strips empty objects/arrays before
                    // checking unknown members (e.g., ChargeItem.encounter: {} in R4/R4B). Match that leniency
                    // for empty unknown properties while rejecting non-empty unknown elements.
                    if (IsEffectivelyEmpty(value))
                    {
                        return null;
                    }

                    throw Invalid(path, "Unknown element");
                }

                ITypeExtended definition = binding.Definition;
                IType type = binding.Type;

                if (binding.IsPrimitive)
                {
                    if (!companion || !node.ContainsKey(elementName))
                    {
                        bool normalizeInstant = parent.Info.Name == "Meta" && elementName == "lastUpdated";
                        bool metadataOnly = rootMeta && elementName is "versionId" or "lastUpdated";
                        WritePrimitiveProperty(
                            objectStart,
                            elementName,
                            companion ? null : value,
                            companion ? value : node["_" + elementName],
                            definition.IsCollection,
                            type.Info.Name,
                            path,
                            normalizeInstant,
                            metadataOnly);
                    }

                    return definition;
                }

                if (value is null)
                {
                    return definition;
                }

                int start = Output.Length;
                WritePropertyName(name, objectStart);
                if (definition.IsCollection)
                {
                    int arrayStart = Output.Length;
                    Output.Append('[');
                    int count = SlotCount(value);
                    for (int i = 0; i < count; i++)
                    {
                        int itemStart = Output.Length;
                        if (itemStart > arrayStart + 1)
                        {
                            Output.Append(',');
                        }

                        if (!WriteComplexValue(Slot(value, i), type, $"{path}[{i}]"))
                        {
                            Output.Length = itemStart;
                        }
                    }

                    if (Output.Length > arrayStart + 1)
                    {
                        Output.Append(']');
                    }
                    else
                    {
                        Output.Length = start;
                    }
                }
                else if (!WriteComplexValue(value is JsonArray { Count: 1 } singleton && singleton[0] is JsonObject item ? item : value, type, path))
                {
                    Output.Length = start;
                }

                return definition;
            }

            private void WritePrimitiveProperty(
                int objectStart,
                string name,
                JsonNode value,
                JsonNode companion,
                bool collection,
                string type,
                string path,
                bool normalizeInstant,
                bool metadataOnly)
            {
                string companionName = "_" + name;
                string companionPath = path[..(path.LastIndexOf('.', StringComparison.Ordinal) + 1)] + companionName;
                if (collection)
                {
                    WritePrimitiveArrays(objectStart, name, value, companion, type, path, companionPath);
                    return;
                }

                JsonObject metadata = PrimitiveMetadata(value, companion, path, companionPath);
                if (!metadataOnly && PrimitiveValue(value, companion) is { } scalar)
                {
                    WritePropertyName(name, objectStart);
                    WritePrimitiveValue(scalar, type, path, normalizeInstant);
                }

                if (metadata is not null)
                {
                    int start = Output.Length;
                    WritePropertyName(companionName, objectStart);
                    if (!WriteComplexValue(metadata, _elementType, companionPath))
                    {
                        Output.Length = start;
                    }
                }
            }

            private void WritePrimitiveArrays(int objectStart, string name, JsonNode values, JsonNode companions, string type, string path, string companionPath)
            {
                int count = Math.Max(SlotCount(values), SlotCount(companions));
                var slots = new List<PrimitiveSlot>(count);
                Writer metadataWriter = null;
                bool hasValues = false;
                bool hasMetadata = false;
                for (int i = 0; i < count; i++)
                {
                    JsonNode input = Slot(values, i);
                    string itemPath = $"{path}[{i}]";
                    string itemCompanionPath = $"{companionPath}[{i}]";
                    JsonNode companion = Slot(companions, i);
                    JsonObject metadata = PrimitiveMetadata(input, companion, itemPath, itemCompanionPath);
                    JsonNode value = PrimitiveValue(input, companion);
                    int metadataStart = 0;
                    int metadataLength = 0;
                    if (metadata is not null)
                    {
                        metadataWriter ??= new Writer(_schema, _versionIdOverride, _omitVersionId, 128, _truncateDateTimeToDate);
                        metadataStart = metadataWriter.Output.Length;
                        metadataWriter.WriteComplexValue(metadata, _elementType, itemCompanionPath);
                        metadataLength = metadataWriter.Output.Length - metadataStart;
                    }

                    if (value is not null || metadataLength != 0)
                    {
                        slots.Add(new PrimitiveSlot(value, itemPath, metadataStart, metadataLength));
                        hasValues |= value is not null;
                        hasMetadata |= metadataLength != 0;
                    }
                }

                if (hasValues)
                {
                    WritePropertyName(name, objectStart);
                    Output.Append('[');
                    for (int i = 0; i < slots.Count; i++)
                    {
                        if (i > 0)
                        {
                            Output.Append(',');
                        }

                        PrimitiveSlot slot = slots[i];
                        if (slot.Value is null)
                        {
                            Output.Append("null");
                        }
                        else
                        {
                            WritePrimitiveValue(slot.Value, type, slot.Path);
                        }
                    }

                    Output.Append(']');
                }

                if (hasMetadata)
                {
                    WritePropertyName("_" + name, objectStart);
                    Output.Append('[');
                    for (int i = 0; i < slots.Count; i++)
                    {
                        if (i > 0)
                        {
                            Output.Append(',');
                        }

                        PrimitiveSlot slot = slots[i];
                        if (slot.MetadataLength == 0)
                        {
                            Output.Append("null");
                        }
                        else
                        {
                            Output.Append(metadataWriter.Output, slot.MetadataStart, slot.MetadataLength);
                        }
                    }

                    Output.Append(']');
                }
            }

            private static JsonObject PrimitiveMetadata(JsonNode value, JsonNode companion, string path, string companionPath)
                => value is JsonObject ? RequireElement(value, path) : companion is null or JsonValue ? null : RequireElement(companion, companionPath);

            private static JsonNode PrimitiveValue(JsonNode value, JsonNode companion)
            {
                JsonNode candidate = value is null or JsonObject ? companion as JsonValue : value;
                if (candidate is JsonValue scalar && scalar.TryGetValue<string>(out string text) && string.IsNullOrWhiteSpace(text))
                {
                    return null;
                }

                return candidate;
            }

            private static JsonObject RequireElement(JsonNode value, string path)
            {
                if (value is not JsonObject element)
                {
                    throw Invalid(path, "Expected an Element object");
                }

                foreach ((string name, _) in element)
                {
                    if (name is not ("id" or "extension"))
                    {
                        throw Invalid(path, $"Unexpected primitive metadata property '{name}'");
                    }
                }

                return element;
            }

            private bool WriteComplexValue(JsonNode value, IType type, string path)
            {
                if (value is null)
                {
                    return false;
                }

                if (value is not JsonObject obj)
                {
                    throw Invalid(path, $"Expected a {type.Info.Name} object");
                }

                int start = Output.Length;
                WriteObject(obj, type, path);
                if (Output.Length > start + 2)
                {
                    return true;
                }

                Output.Length = start;
                return false;
            }

            private void WritePrimitiveValue(JsonNode value, string type, string path, bool normalizeInstant = false)
            {
                if (value is not JsonValue scalar)
                {
                    throw Invalid(path, $"Expected a {type} primitive");
                }

                bool isString = scalar.TryGetValue<string>(out string literal);
                string text = isString ? literal : scalar.ToJsonString();
                if (type != "base64Binary")
                {
                    text = text.Trim();
                }

                if (normalizeInstant || type == "instant")
                {
                    if (!isString
                        || !TryParseInstant(text, out DateTimeOffset parsed))
                    {
                        throw Invalid(path, normalizeInstant ? "Expected a FHIR instant or a full date" : "Invalid instant primitive");
                    }

                    WriteString(parsed.ToInstantString());
                    return;
                }

                switch (type)
                {
                    case "code":
                        WriteString(text);
                        return;
                    case "base64Binary" when isString:
                        WriteBase64(text, path);
                        return;
                    case "boolean" when text is "true" or "false":
                        Output.Append(text);
                        return;
                    case "integer":
                    case "positiveInt":
                    case "unsignedInt":
                        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number)
                            && (type != "positiveInt" || number > 0)
                            && (type != "unsignedInt" || number >= 0))
                        {
                            Output.Append(number.ToString(CultureInfo.InvariantCulture));
                            return;
                        }

                        break;
                    case "integer64" when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long wideNumber):
                        WriteString(wideNumber.ToString(CultureInfo.InvariantCulture));
                        return;
                    case "decimal" when decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal amount):
                        Output.Append(DecimalPattern.IsMatch(text) ? text : amount.ToString(CultureInfo.InvariantCulture));
                        return;
                    case "date" or "dateTime" or "instant" or "time":
                        if (IsReadableTemporal(type, text))
                        {
                            if (type == "date" && _truncateDateTimeToDate)
                            {
                                int tIndex = text.IndexOf('T', StringComparison.Ordinal);
                                if (tIndex > 0)
                                {
                                    text = text[..tIndex];
                                }
                            }

                            WriteString(text);
                            return;
                        }

                        break;
                    case "boolean":
                    case "integer64":
                    case "decimal":
                    case "base64Binary":
                    case "xhtml" when !isString:
                        break;
                    default:
                        WriteString(text);
                        return;
                }

                throw Invalid(path, $"Invalid {type} primitive");
            }

            private void WriteBase64(string text, string path)
            {
                string compact = text.Replace(" ", string.Empty, StringComparison.Ordinal)
                    .Replace("\t", string.Empty, StringComparison.Ordinal)
                    .Replace("\r", string.Empty, StringComparison.Ordinal)
                    .Replace("\n", string.Empty, StringComparison.Ordinal);
                byte[] bytes = new byte[compact.Length / 4 * 3];
                if (!Convert.TryFromBase64String(compact, bytes, out int written))
                {
                    throw Invalid(path, "Invalid base64Binary primitive");
                }

                string canonical = Convert.ToBase64String(bytes.AsSpan(0, written));
                if (canonical != compact)
                {
                    throw Invalid(path, "Invalid base64Binary padding bits");
                }

                WriteString(canonical);
            }

            private static FormatException Invalid(string path, string message) => new($"{message} at '{path}'.");

            private static int SlotCount(JsonNode node) => node is JsonArray array ? array.Count : node is null ? 0 : 1;

            private static JsonNode Slot(JsonNode node, int index) =>
                node is JsonArray array ? index < array.Count ? array[index] : null : index == 0 ? node : null;

            private void WritePropertyName(string name, int objectStart)
            {
                if (Output.Length > objectStart + 1)
                {
                    Output.Append(',');
                }

                WriteString(name);
                Output.Append(':');
            }

            private void WriteString(string value)
            {
                Output.Append('"');
                int runStart = 0;
                for (int i = 0; i < value.Length; i++)
                {
                    char character = value[i];
                    string escape = character switch
                    {
                        '"' => "\\\"",
                        '\\' => "\\\\",
                        '\b' => "\\b",
                        '\f' => "\\f",
                        '\n' => "\\n",
                        '\r' => "\\r",
                        '\t' => "\\t",
                        _ => null,
                    };

                    if (escape is not null)
                    {
                        if (i > runStart)
                        {
                            Output.Append(value.AsSpan(runStart, i - runStart));
                        }

                        Output.Append(escape);
                        runStart = i + 1;
                    }
                    else if (character is < '\u0020' or '\u0085' or '\u2028' or '\u2029')
                    {
                        if (i > runStart)
                        {
                            Output.Append(value.AsSpan(runStart, i - runStart));
                        }

                        Output.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                        runStart = i + 1;
                    }
                    else if (char.IsSurrogate(character))
                    {
                        if (i + 1 == value.Length || !char.IsSurrogatePair(character, value[i + 1]))
                        {
                            throw new FormatException("Cannot write an unpaired UTF-16 surrogate to JSON.");
                        }

                        i++;
                    }
                }

                if (runStart < value.Length)
                {
                    Output.Append(value.AsSpan(runStart, value.Length - runStart));
                }

                Output.Append('"');
            }

            private readonly record struct PrimitiveSlot(JsonNode Value, string Path, int MetadataStart, int MetadataLength);
        }
    }
}
