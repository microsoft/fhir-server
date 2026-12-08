// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ignixa.Abstractions;
using Ignixa.Serialization.SourceNodes;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;

namespace Microsoft.Health.Fhir.Ignixa.Features.Persistence
{
    /// <summary>
    /// Writes a FHIR <see cref="ResourceJsonNode"/> to Firely-compatible canonical persistence JSON
    /// using Ignixa's generated <see cref="IFhirSchemaProvider"/> and .NET primitives.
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

        private static readonly SearchValues<char> Base64Whitespace = SearchValues.Create(" \t\r\n");

        private static readonly ConditionalWeakTable<IFhirSchemaProvider, ConcurrentDictionary<string, FrozenDictionary<string, ChildBinding>>> ChildCache = new();

        /// <summary>
        /// Validates and serializes <paramref name="resource"/> to canonical persistence JSON.
        /// </summary>
        /// <param name="resource">The parsed FHIR resource node.</param>
        /// <param name="schema">The active FHIR version schema.</param>
        /// <param name="versionIdOverride">Optional value replacing <c>meta.versionId</c> in the serialized output.</param>
        /// <param name="omitVersionId">When <c>true</c>, omits <c>meta.versionId</c> from the serialized output.</param>
        /// <param name="initialCapacity">Optional initial output buffer capacity in characters.</param>
        /// <param name="truncateDateTimeToDate">When <c>true</c>, truncates time components on <c>date</c> primitives to match Firely's parser.</param>
        /// <returns>The canonical JSON string.</returns>
        public static string Write(
            ResourceJsonNode resource,
            IFhirSchemaProvider schema,
            string versionIdOverride = null,
            bool omitVersionId = false,
            int initialCapacity = 0,
            bool truncateDateTimeToDate = true)
        {
            return Write(resource, schema, out _, versionIdOverride, omitVersionId, initialCapacity, truncateDateTimeToDate);
        }

        /// <summary>
        /// Validates and serializes <paramref name="resource"/> to canonical persistence JSON and reports
        /// whether normalization dropped or rewrote nodes relative to the input JSON tree.
        /// </summary>
        /// <param name="resource">The parsed FHIR resource node.</param>
        /// <param name="schema">The active FHIR version schema.</param>
        /// <param name="normalizedDivergedFromInput">
        /// <c>true</c> when canonicalization omitted empty/blank elements, trimmed string whitespace,
        /// truncated a <c>date</c>, or reshaped a permissive collection/singleton so callers indexing the
        /// resource should re-parse the canonical output to keep stored and indexed views identical.
        /// </param>
        /// <param name="versionIdOverride">Optional value replacing <c>meta.versionId</c> in the serialized output.</param>
        /// <param name="omitVersionId">When <c>true</c>, omits <c>meta.versionId</c> from the serialized output.</param>
        /// <param name="initialCapacity">Optional initial output buffer capacity in characters.</param>
        /// <param name="truncateDateTimeToDate">When <c>true</c>, truncates time components on <c>date</c> primitives to match Firely's parser.</param>
        /// <param name="rejectConditionalReferences">When <c>true</c>, throws <see cref="NotSupportedException"/> if any top-level or nested non-contained <c>Reference.reference</c> contains <c>'?'</c>.</param>
        /// <returns>The canonical JSON string.</returns>
        internal static string Write(
            ResourceJsonNode resource,
            IFhirSchemaProvider schema,
            out bool normalizedDivergedFromInput,
            string versionIdOverride = null,
            bool omitVersionId = false,
            int initialCapacity = 0,
            bool truncateDateTimeToDate = true,
            bool rejectConditionalReferences = false)
        {
            if (resource.ToSourceNavigator().Meta<JsonNode>() is not JsonObject root)
            {
                throw new FormatException("Expected a FHIR resource JSON object at ''.");
            }

            var writer = new Writer(schema, versionIdOverride, omitVersionId, initialCapacity > 0 ? initialCapacity : 512, truncateDateTimeToDate, rejectConditionalReferences);
            writer.WriteObject(root, null, root: true);
            normalizedDivergedFromInput = writer.NormalizedDivergedFromInput;
            return writer.Output.ToString();
        }

        /// <summary>
        /// Validates a raw <c>Extension</c> JSON object against the active schema using the same rules as
        /// full resource serialization (rejecting unknown properties, duplicate <c>value[x]</c>, and invalid primitives).
        /// </summary>
        internal static void ValidateExtension(JsonObject extension, IFhirSchemaProvider schema, string pathPrefix)
        {
            IType extensionType = schema.GetTypeDefinition("Extension")
                ?? throw new InvalidOperationException("The active FHIR schema does not define 'Extension'.");
            var writer = new Writer(schema, versionIdOverride: null, omitVersionId: false, initialCapacity: 128, truncateDateTimeToDate: true, rejectConditionalReferences: false);
            writer.ValidateComplexElement(extension, extensionType, pathPrefix);
        }

        private static FrozenDictionary<string, ChildBinding> GetChildMap(IFhirSchemaProvider schema, IType parent)
        {
            ConcurrentDictionary<string, FrozenDictionary<string, ChildBinding>> schemaCache = ChildCache.GetOrCreateValue(schema);
            return schemaCache.GetOrAdd(
                parent.Info.Name,
                static (_, state) => BuildChildMap(state.schema, state.parent),
                (schema, parent));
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

                        bool isPrimitive = IsPrimitive(target);
                        map.TryAdd(concreteName, new ChildBinding(metadata, target, isPrimitive, isPrimitive ? "_" + concreteName : null));
                    }
                }
                else
                {
                    IType target = ResolveNonChoiceTarget(schema, parent, childName, metadata);
                    if (target is not null)
                    {
                        bool isPrimitive = IsPrimitive(target);
                        map.TryAdd(childName, new ChildBinding(metadata, target, isPrimitive, isPrimitive ? "_" + childName : null));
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
                    if (item is null || !IsEffectivelyEmpty(item))
                    {
                        return false;
                    }
                }

                return true;
            }

            return false;
        }

        private static bool IsReadableTemporal(string type, string text, bool allowDateTimeInDate)
        {
            if (text.Length == 0)
            {
                return true;
            }

            return type switch
            {
                "date" => (allowDateTimeInDate || !text.Contains('T', StringComparison.Ordinal)) && IsValidDateTime(text),
                "dateTime" => IsValidDateTime(text),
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

        internal static bool TryParseInstant(string text, out DateTimeOffset parsed)
        {
            parsed = default;
            Match match = InstantPattern.Match(text);
            if (!match.Success || !ValidateCalendarAndTimezone(match))
            {
                return false;
            }

            // Match Firely's Instant parsing: date-only literals ("YYYY-MM-DD") default to UTC,
            // while timezone-less date+time literals ("YYYY-MM-DDTHH:mm:ss") default to local time.
            DateTimeStyles styles = text.Contains('T', StringComparison.Ordinal)
                ? DateTimeStyles.AssumeLocal
                : DateTimeStyles.AssumeUniversal;
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, styles, out parsed);
        }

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

        private readonly record struct ChildBinding(ITypeExtended Definition, IType Type, bool IsPrimitive, string CompanionName);

        private readonly record struct PathFrame(string Segment, int Index);

        private sealed class Writer
        {
            private readonly IFhirSchemaProvider _schema;
            private readonly string _versionIdOverride;
            private readonly bool _omitVersionId;
            private readonly bool _truncateDateTimeToDate;
            private readonly bool _rejectConditionalReferences;
            private readonly IType _metaType;
            private readonly IType _elementType;
            private readonly List<PathFrame> _path = new(16);
            private int _nestedResourceDepth;

            public Writer(IFhirSchemaProvider schema, string versionIdOverride, bool omitVersionId, int initialCapacity, bool truncateDateTimeToDate, bool rejectConditionalReferences)
            {
                _schema = schema;
                _versionIdOverride = versionIdOverride;
                _omitVersionId = omitVersionId;
                _truncateDateTimeToDate = truncateDateTimeToDate;
                _rejectConditionalReferences = rejectConditionalReferences;
                _metaType = schema.GetTypeDefinition("Meta");
                _elementType = schema.GetTypeDefinition("Element");
                Output = new StringBuilder(initialCapacity);
            }

            public StringBuilder Output { get; }

            public bool NormalizedDivergedFromInput { get; private set; }

            public void ValidateComplexElement(JsonObject obj, IType type, string pathPrefix)
            {
                _path.Add(new PathFrame(pathPrefix, -1));
                WriteObject(obj, type);
                _path.RemoveAt(_path.Count - 1);
            }

            public void WriteObject(JsonObject node, IType type, bool root = false, bool editVersion = false)
            {
                bool isResource = root || type.Info.Name is "Resource" or "DomainResource";
                bool enteredNestedResource = isResource && !root;
                string resourceType = null;
                bool pushedRoot = false;
                if (isResource)
                {
                    if (node["resourceType"] is not JsonValue discriminator
                        || !discriminator.TryGetValue(out resourceType)
                        || string.IsNullOrEmpty(resourceType))
                    {
                        throw Invalid("Expected a resource type name", "resourceType");
                    }

                    if (_path.Count == 0)
                    {
                        _path.Add(new PathFrame(resourceType, -1));
                        pushedRoot = true;
                    }

                    type = _schema.GetTypeDefinition(resourceType);
                    if (type is null || !type.Info.IsResource || type.Info.IsAbstract)
                    {
                        throw Invalid($"Unknown resource type '{resourceType}'", "resourceType");
                    }
                }
                else if (_rejectConditionalReferences
                    && _nestedResourceDepth == 0
                    && string.Equals(type.Info.Name, "Reference", StringComparison.Ordinal)
                    && node.TryGetPropertyValue("reference", out JsonNode refNode)
                    && TryGetPrimitiveScalar(refNode, out _, out bool refIsString, out string refText)
                    && refIsString
                    && !string.IsNullOrWhiteSpace(refText)
                    && refText.Contains('?', StringComparison.Ordinal))
                {
                    throw new NotSupportedException($"Conditional reference is not supported for $import in {ImportMode.InitialLoad}.");
                }

                if (enteredNestedResource)
                {
                    _nestedResourceDepth++;
                }

                try
                {
                    FrozenDictionary<string, ChildBinding> children = GetChildMap(_schema, type);

                    int start = Output.Length;
                    Output.Append('{');

                    if (root)
                    {
                        WritePropertyName("resourceType", start);
                        WriteString(resourceType);
                        WriteProperty(node, type, children, start, "id", node["id"]);
                        WriteMeta(start, node["meta"], editVersion: true);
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
                            WriteRootMetaScalar(node, start, "versionId", "id");
                        }

                        WriteRootMetaScalar(node, start, "lastUpdated", "instant");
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
                            WriteMeta(start, value, editVersion: false);
                        }
                        else
                        {
                            int before = Output.Length;
                            ITypeExtended definition = WriteProperty(node, type, children, start, name, value, rootMeta: editVersion);
                            if (definition is not null && Output.Length != before && definition.Info.IsChoiceElement && !definition.IsCollection
                                && !(writtenChoices ??= new HashSet<string>(StringComparer.Ordinal)).Add(definition.Info.Name))
                            {
                                throw Invalid("Multiple values for a singleton choice", definition.Info.Name);
                            }
                        }
                    }

                    Output.Append('}');
                }
                finally
                {
                    if (enteredNestedResource)
                    {
                        _nestedResourceDepth--;
                    }

                    if (pushedRoot)
                    {
                        _path.RemoveAt(_path.Count - 1);
                    }
                }
            }

            private void WriteRootMetaScalar(JsonObject meta, int start, string name, string type)
            {
                bool normalizeInstant = name == "lastUpdated";
                bool hasValue = meta.TryGetPropertyValue(name, out JsonNode value);
                if (normalizeInstant && hasValue && value is null)
                {
                    throw Invalid("Expected a FHIR instant or a full date", name);
                }

                if (TryGetPrimitiveScalar(value, out JsonNode scalar, out bool isString, out string stringLiteral))
                {
                    WritePropertyName(name, start);
                    WritePrimitiveValue(scalar, isString, stringLiteral, type, name, -1, normalizeInstant);
                }
            }

            private void WriteMeta(int objectStart, JsonNode value, bool editVersion)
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
                    throw Invalid("Expected a Meta object", "meta");
                }

                int start = Output.Length;
                WritePropertyName("meta", objectStart);
                int valueStart = Output.Length;
                _path.Add(new PathFrame("meta", -1));
                WriteObject(meta, _metaType, editVersion: editVersion);
                _path.RemoveAt(_path.Count - 1);
                if (Output.Length == valueStart + 2)
                {
                    Output.Length = start;
                    NormalizedDivergedFromInput = true;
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
                        NormalizedDivergedFromInput = true;
                        return null;
                    }

                    throw Invalid("Unknown element", name);
                }

                ITypeExtended definition = binding.Definition;
                IType type = binding.Type;

                if (binding.IsPrimitive)
                {
                    if (!companion || !node.ContainsKey(elementName))
                    {
                        bool normalizeInstant = parent.Info.Name == "Meta" && elementName == "lastUpdated";
                        bool metadataOnly = rootMeta && elementName is "versionId" or "lastUpdated";
                        JsonNode companionNode = companion
                            ? value
                            : (node.TryGetPropertyValue(binding.CompanionName, out JsonNode foundCompanion) ? foundCompanion : null);
                        WritePrimitiveProperty(
                            objectStart,
                            elementName,
                            binding.CompanionName,
                            name,
                            companion ? null : value,
                            companionNode,
                            definition.IsCollection,
                            type.Info.Name,
                            normalizeInstant,
                            metadataOnly);
                    }

                    return definition;
                }

                if (value is null)
                {
                    NormalizedDivergedFromInput = true;
                    return definition;
                }

                int start = Output.Length;
                WritePropertyName(name, objectStart);
                if (definition.IsCollection)
                {
                    if (value is not JsonArray)
                    {
                        NormalizedDivergedFromInput = true;
                    }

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

                        if (!WriteComplexValue(Slot(value, i), type, name, i))
                        {
                            Output.Length = itemStart;
                            NormalizedDivergedFromInput = true;
                        }
                    }

                    if (Output.Length > arrayStart + 1)
                    {
                        Output.Append(']');
                    }
                    else
                    {
                        Output.Length = start;
                        NormalizedDivergedFromInput = true;
                    }
                }
                else
                {
                    JsonNode complexNode = value;
                    if (value is JsonArray { Count: 1 } singleton && singleton[0] is JsonObject item)
                    {
                        complexNode = item;
                        NormalizedDivergedFromInput = true;
                    }

                    if (!WriteComplexValue(complexNode, type, name, -1))
                    {
                        Output.Length = start;
                        NormalizedDivergedFromInput = true;
                    }
                }

                return definition;
            }

            private void WritePrimitiveProperty(
                int objectStart,
                string name,
                string companionName,
                string valueErrorSegment,
                JsonNode value,
                JsonNode companion,
                bool collection,
                string type,
                bool normalizeInstant,
                bool metadataOnly)
            {
                if (collection)
                {
                    WritePrimitiveArrays(objectStart, name, companionName, valueErrorSegment, value, companion, type);
                    return;
                }

                JsonObject metadata = PrimitiveMetadata(value, companion, valueErrorSegment, companionName, -1);
                if (!metadataOnly && TryGetPrimitiveScalar(value, out JsonNode scalar, out bool isString, out string stringLiteral))
                {
                    WritePropertyName(name, objectStart);
                    WritePrimitiveValue(scalar, isString, stringLiteral, type, valueErrorSegment, -1, normalizeInstant);
                }

                if (metadata is not null)
                {
                    int start = Output.Length;
                    WritePropertyName(companionName, objectStart);
                    if (!WriteComplexValue(metadata, _elementType, companionName, -1))
                    {
                        Output.Length = start;
                        NormalizedDivergedFromInput = true;
                    }
                }
            }

            private void WritePrimitiveArrays(int objectStart, string name, string companionName, string valueErrorSegment, JsonNode values, JsonNode companions, string type)
            {
                if ((values is not null && values is not JsonArray) || (companions is not null && companions is not JsonArray))
                {
                    NormalizedDivergedFromInput = true;
                }

                int count = Math.Max(SlotCount(values), SlotCount(companions));
                if (count == 0)
                {
                    if (values is not null || companions is not null)
                    {
                        NormalizedDivergedFromInput = true;
                    }

                    return;
                }

                // Common fast path: single-item primitive array without companion metadata (e.g., given: ["John"]).
                if (companions is null && count == 1)
                {
                    JsonNode singleInput = Slot(values, 0);
                    if (singleInput is not JsonObject)
                    {
                        if (TryGetPrimitiveScalar(singleInput, out JsonNode singleScalar, out bool singleIsString, out string singleLiteral))
                        {
                            WritePropertyName(name, objectStart);
                            Output.Append('[');
                            WritePrimitiveValue(singleScalar, singleIsString, singleLiteral, type, valueErrorSegment, 0);
                            Output.Append(']');
                        }
                        else
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        return;
                    }
                }

                var slots = new List<PrimitiveSlot>(count);
                Writer metadataWriter = null;
                bool hasValues = false;
                bool hasMetadata = false;
                for (int i = 0; i < count; i++)
                {
                    JsonNode input = Slot(values, i);
                    JsonNode companion = Slot(companions, i);
                    JsonObject metadata = PrimitiveMetadata(input, companion, valueErrorSegment, companionName, i);
                    bool hasScalar = TryGetPrimitiveScalar(input, out JsonNode value, out bool isString, out string stringLiteral);
                    int metadataStart = 0;
                    int metadataLength = 0;
                    if (metadata is not null)
                    {
                        metadataWriter ??= new Writer(_schema, _versionIdOverride, _omitVersionId, 128, _truncateDateTimeToDate, _rejectConditionalReferences && _nestedResourceDepth == 0);
                        metadataWriter._path.Clear();
                        metadataWriter._path.AddRange(_path);
                        metadataStart = metadataWriter.Output.Length;
                        metadataWriter.WriteComplexValue(metadata, _elementType, companionName, i);
                        metadataLength = metadataWriter.Output.Length - metadataStart;
                        if (metadataLength == 0)
                        {
                            NormalizedDivergedFromInput = true;
                        }
                    }

                    if (hasScalar || metadataLength != 0)
                    {
                        slots.Add(new PrimitiveSlot(hasScalar ? value : null, isString, stringLiteral, i, metadataStart, metadataLength));
                        hasValues |= hasScalar;
                        hasMetadata |= metadataLength != 0;
                    }
                    else
                    {
                        NormalizedDivergedFromInput = true;
                    }
                }

                if (metadataWriter is not null && metadataWriter.NormalizedDivergedFromInput)
                {
                    NormalizedDivergedFromInput = true;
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
                            WritePrimitiveValue(slot.Value, slot.IsString, slot.StringLiteral, type, valueErrorSegment, slot.SlotIndex);
                        }
                    }

                    Output.Append(']');
                }

                if (hasMetadata)
                {
                    WritePropertyName(companionName, objectStart);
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

            private JsonObject PrimitiveMetadata(JsonNode value, JsonNode companion, string valueSegment, string companionSegment, int index)
            {
                if (companion is not null)
                {
                    if (value is JsonObject)
                    {
                        throw Invalid("Conflicting primitive metadata", companionSegment, index);
                    }

                    return RequireElement(companion, companionSegment, index);
                }

                if (value is JsonObject)
                {
                    NormalizedDivergedFromInput = true;
                    return RequireElement(value, valueSegment, index);
                }

                return null;
            }

            private bool TryGetPrimitiveScalar(JsonNode value, out JsonNode scalar, out bool isString, out string stringLiteral)
            {
                if (value is null or JsonObject)
                {
                    scalar = null;
                    isString = false;
                    stringLiteral = null;
                    return false;
                }

                if (value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out string text))
                {
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        NormalizedDivergedFromInput = true;
                        scalar = null;
                        isString = false;
                        stringLiteral = null;
                        return false;
                    }

                    scalar = value;
                    isString = true;
                    stringLiteral = text;
                    return true;
                }

                scalar = value;
                isString = false;
                stringLiteral = null;
                return true;
            }

            private JsonObject RequireElement(JsonNode value, string segment, int index)
            {
                if (value is not JsonObject element)
                {
                    throw Invalid("Expected an Element object", segment, index);
                }

                foreach ((string name, _) in element)
                {
                    if (name is not ("id" or "extension"))
                    {
                        throw Invalid($"Unexpected primitive metadata property '{name}'", segment, index);
                    }
                }

                return element;
            }

            private bool WriteComplexValue(JsonNode value, IType type, string segment, int index)
            {
                if (value is null)
                {
                    return false;
                }

                if (value is not JsonObject obj)
                {
                    throw Invalid($"Expected a {type.Info.Name} object", segment, index);
                }

                int start = Output.Length;
                _path.Add(new PathFrame(segment, index));
                WriteObject(obj, type);
                _path.RemoveAt(_path.Count - 1);
                if (Output.Length > start + 2)
                {
                    return true;
                }

                Output.Length = start;
                NormalizedDivergedFromInput = true;
                return false;
            }

            private void WritePrimitiveValue(JsonNode value, bool isString, string literal, string type, string errorSegment, int errorIndex, bool normalizeInstant = false)
            {
                if (value is not JsonValue scalar)
                {
                    throw Invalid($"Expected a {type} primitive", errorSegment, errorIndex);
                }

                string text = isString ? literal : scalar.ToJsonString();
                if (type != "base64Binary")
                {
                    string trimmed = text.Trim();
                    if (isString && trimmed.Length != text.Length)
                    {
                        NormalizedDivergedFromInput = true;
                    }

                    text = trimmed;
                }

                if (normalizeInstant || type == "instant")
                {
                    if (!isString
                        || !TryParseInstant(text, out DateTimeOffset parsed))
                    {
                        throw Invalid(normalizeInstant ? "Expected a FHIR instant or a full date" : "Invalid instant primitive", errorSegment, errorIndex);
                    }

                    string formattedInstant = parsed.ToInstantString();
                    if (!string.Equals(formattedInstant, text, StringComparison.Ordinal))
                    {
                        NormalizedDivergedFromInput = true;
                    }

                    WriteString(formattedInstant);
                    return;
                }

                switch (type)
                {
                    case "code":
                        if (!isString)
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        WriteString(text);
                        return;
                    case "base64Binary" when isString:
                        WriteBase64(text, errorSegment, errorIndex);
                        return;
                    case "boolean" when text is "true" or "false":
                        if (isString)
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        Output.Append(text);
                        return;
                    case "integer":
                    case "positiveInt":
                    case "unsignedInt":
                        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number)
                            && (type != "positiveInt" || number > 0)
                            && (type != "unsignedInt" || number >= 0))
                        {
                            string formatted = number.ToString(CultureInfo.InvariantCulture);
                            if (isString || !string.Equals(formatted, text, StringComparison.Ordinal))
                            {
                                NormalizedDivergedFromInput = true;
                            }

                            Output.Append(formatted);
                            return;
                        }

                        break;
                    case "integer64" when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long wideNumber):
                        string formattedWide = wideNumber.ToString(CultureInfo.InvariantCulture);
                        if (!isString || !string.Equals(formattedWide, text, StringComparison.Ordinal))
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        WriteString(formattedWide);
                        return;
                    case "decimal" when DecimalPattern.IsMatch(text) && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _):
                        if (isString)
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        Output.Append(text);
                        return;
                    case "date" or "dateTime" or "time":
                        if (IsReadableTemporal(type, text, _truncateDateTimeToDate))
                        {
                            if (type == "date" && _truncateDateTimeToDate)
                            {
                                int tIndex = text.IndexOf('T', StringComparison.Ordinal);
                                if (tIndex > 0)
                                {
                                    text = text[..tIndex];
                                    NormalizedDivergedFromInput = true;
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
                        if (!isString)
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        WriteString(text);
                        return;
                }

                throw Invalid($"Invalid {type} primitive", errorSegment, errorIndex);
            }

            private void WriteBase64(string text, string errorSegment, int errorIndex)
            {
                string compact = text;
                if (text.AsSpan().IndexOfAny(Base64Whitespace) >= 0)
                {
                    var sb = new StringBuilder(text.Length);
                    foreach (char c in text)
                    {
                        if (c is not (' ' or '\t' or '\r' or '\n'))
                        {
                            sb.Append(c);
                        }
                    }

                    compact = sb.ToString();
                }

                if ((compact.Length & 3) != 0)
                {
                    throw Invalid("Invalid base64Binary primitive", errorSegment, errorIndex);
                }

                int decodedMaxLength = compact.Length / 4 * 3;
                byte[] rented = decodedMaxLength > 0 ? ArrayPool<byte>.Shared.Rent(decodedMaxLength) : Array.Empty<byte>();
                try
                {
                    if (!Convert.TryFromBase64String(compact, rented.AsSpan(0, decodedMaxLength), out int written))
                    {
                        throw Invalid("Invalid base64Binary primitive", errorSegment, errorIndex);
                    }

                    // Only the final 4-character quantum can contain non-zero unused padding bits.
                    if (compact.Length >= 4 && compact[^1] == '=')
                    {
                        int tailBytes = compact[^2] == '=' ? 1 : 2;
                        Span<char> canonicalTail = stackalloc char[4];
                        if (!Convert.TryToBase64Chars(rented.AsSpan(written - tailBytes, tailBytes), canonicalTail, out int charsWritten)
                            || charsWritten != 4
                            || !canonicalTail.SequenceEqual(compact.AsSpan(compact.Length - 4, 4)))
                        {
                            throw Invalid("Invalid base64Binary padding bits", errorSegment, errorIndex);
                        }
                    }
                }
                finally
                {
                    if (rented.Length > 0)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }

                if (!ReferenceEquals(compact, text))
                {
                    NormalizedDivergedFromInput = true;
                }

                WriteString(compact);
            }

            private FormatException Invalid(string message, string trailingSegment = null, int trailingIndex = -1)
            {
                var sb = new StringBuilder(64);
                for (int i = 0; i < _path.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append('.');
                    }

                    sb.Append(_path[i].Segment);
                    if (_path[i].Index >= 0)
                    {
                        sb.Append('[').Append(_path[i].Index).Append(']');
                    }
                }

                if (trailingSegment is not null)
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('.');
                    }

                    sb.Append(trailingSegment);
                    if (trailingIndex >= 0)
                    {
                        sb.Append('[').Append(trailingIndex).Append(']');
                    }
                }

                return new FormatException($"{message} at '{sb}'.");
            }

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

            private readonly record struct PrimitiveSlot(JsonNode Value, bool IsString, string StringLiteral, int SlotIndex, int MetadataStart, int MetadataLength);
        }
    }
}
