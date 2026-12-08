// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;

namespace Microsoft.Health.Fhir.Ignixa.Features.Persistence
{
    /// <summary>
    /// JSON object and property emitter for <see cref="IgnixaResourceJsonWriter"/>.
    /// </summary>
    internal static partial class IgnixaResourceJsonWriter
    {
        private sealed partial class Writer
        {
            private readonly IFhirSchemaProvider _schema;
            private readonly ConcurrentDictionary<string, FrozenDictionary<string, ChildBinding>> _schemaCache;
            private readonly string _versionIdOverride;
            private readonly string _lastUpdatedOverride;
            private readonly bool _omitVersionId;
            private readonly bool _truncateDateTimeToDate;
            private readonly bool _rejectConditionalReferences;
            private readonly bool _stripSoftDeleteExtensions;
            private readonly IType _metaType;
            private readonly IType _elementType;
            private readonly List<PathFrame> _path = new(16);
            private readonly StringBuilder _output;
            private int _nestedResourceDepth;

            public Writer(
                IFhirSchemaProvider schema,
                string versionIdOverride,
                string lastUpdatedOverride,
                bool omitVersionId,
                int initialCapacity,
                bool truncateDateTimeToDate,
                bool rejectConditionalReferences,
                bool stripSoftDeleteExtensions)
            {
                _schema = schema;
                _schemaCache = ChildCache.GetOrCreateValue(schema);
                _versionIdOverride = versionIdOverride;
                _lastUpdatedOverride = lastUpdatedOverride;
                _omitVersionId = omitVersionId;
                _truncateDateTimeToDate = truncateDateTimeToDate;
                _rejectConditionalReferences = rejectConditionalReferences;
                _stripSoftDeleteExtensions = stripSoftDeleteExtensions;
                _metaType = schema.GetTypeDefinition("Meta");
                _elementType = schema.GetTypeDefinition("Element");
                _output = new StringBuilder(initialCapacity);
            }

            public bool NormalizedDivergedFromInput { get; private set; }

            public override string ToString() => _output.ToString();

            public void ValidateComplexJsonElement(JsonElement obj, IType type, string pathPrefix)
            {
                _path.Add(new PathFrame(pathPrefix, -1));
                WriteJsonObject(obj, type);
                _path.RemoveAt(_path.Count - 1);
            }

            public void WriteJsonObject(JsonElement node, IType type, bool root = false, bool editVersion = false)
            {
                bool isResource = root || type.Info.Name is "Resource" or "DomainResource";
                bool enteredNestedResource = isResource && !root;
                string resourceType = null;
                bool pushedRoot = false;
                if (isResource)
                {
                    if (!node.TryGetProperty("resourceType", out JsonElement discriminator)
                        || discriminator.ValueKind != JsonValueKind.String
                        || string.IsNullOrEmpty(resourceType = discriminator.GetString()))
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
                    && node.TryGetProperty("reference", out JsonElement refElement)
                    && refElement.ValueKind == JsonValueKind.String)
                {
                    string refText = refElement.GetString();
                    if (!string.IsNullOrWhiteSpace(refText) && refText.Contains('?', StringComparison.Ordinal))
                    {
                        throw new NotSupportedException($"Conditional reference is not supported for $import in {ImportMode.InitialLoad}.");
                    }
                }

                if (enteredNestedResource)
                {
                    _nestedResourceDepth++;
                }

                try
                {
                    FrozenDictionary<string, ChildBinding> children = GetChildMapCached(type);
                    int start = _output.Length;
                    int pathCount = _path.Count;
                    bool needsDedup;

                    try
                    {
                        needsDedup = !TryWriteJsonObjectFast(node, type, resourceType, isResource, root, editVersion, children, start);
                    }
                    catch (Exception ex) when (ex is FormatException or NotSupportedException && HasDuplicatePropertyNames(node))
                    {
                        if (_path.Count > pathCount)
                        {
                            _path.RemoveRange(pathCount, _path.Count - pathCount);
                        }

                        needsDedup = true;
                    }

                    if (needsDedup)
                    {
                        // Duplicate property name detected: rewind this object and re-emit with last-wins deduplication.
                        NormalizedDivergedFromInput = true;
                        _output.Length = start;

                        var dedup = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                        foreach (JsonProperty p in node.EnumerateObject())
                        {
                            dedup[p.Name] = p.Value;
                        }

                        WriteJsonObjectDeduplicated(node, dedup, type, resourceType, isResource, root, editVersion, children, start);
                    }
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

            private bool TryWriteJsonObjectFast(
                JsonElement node,
                IType type,
                string resourceType,
                bool isResource,
                bool root,
                bool editVersion,
                FrozenDictionary<string, ChildBinding> children,
                int start)
            {
                _output.Append('{');

                WriteObjectPreamble(node, dedup: null, type, resourceType, root, editVersion, children, start, out bool isImportMetaOverride, out bool replaceVersion, out bool removeVersion);

                ulong seenPrimary = 0;
                ulong seenCompanion = 0;
                uint seenSkippedSpecial = 0;
                HashSet<string> seenOverflow = null;
                HashSet<string> writtenChoices = null;

                foreach (JsonProperty property in node.EnumerateObject())
                {
                    string name = property.Name;
                    if (root && name is "resourceType" or "id" or "_id" or "meta")
                    {
                        uint bit = name switch
                        {
                            "resourceType" => 1u,
                            "id" => 2u,
                            "_id" => 4u,
                            _ => 8u,
                        };

                        if ((seenSkippedSpecial & bit) != 0)
                        {
                            // Root preamble already emitted last-wins via TryGetProperty; flag divergence so indexer re-parses canonical JSON.
                            NormalizedDivergedFromInput = true;
                        }

                        seenSkippedSpecial |= bit;
                        continue;
                    }

                    if (!isImportMetaOverride && (removeVersion || replaceVersion) && name is "versionId" or "_versionId")
                    {
                        uint bit = name == "versionId" ? 16u : 32u;
                        if ((seenSkippedSpecial & bit) != 0)
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        seenSkippedSpecial |= bit;
                        continue;
                    }

                    bool isCompanion = name.Length > 0 && name[0] == '_';
                    string elementName = isCompanion ? name[1..] : name;
                    bool hasBinding = children.TryGetValue(elementName, out ChildBinding binding);

                    if (!TryMarkSeen(name, isCompanion, hasBinding, binding, ref seenPrimary, ref seenCompanion, ref seenOverflow))
                    {
                        return false;
                    }

                    WriteObjectMember(
                        node,
                        dedup: null,
                        type,
                        resourceType,
                        isResource,
                        editVersion,
                        start,
                        name,
                        isCompanion,
                        elementName,
                        hasBinding,
                        binding,
                        property.Value,
                        ref writtenChoices);
                }

                _output.Append('}');
                return true;
            }

            private void WriteJsonObjectDeduplicated(
                JsonElement node,
                Dictionary<string, JsonElement> dedup,
                IType type,
                string resourceType,
                bool isResource,
                bool root,
                bool editVersion,
                FrozenDictionary<string, ChildBinding> children,
                int start)
            {
                _output.Append('{');

                WriteObjectPreamble(node, dedup, type, resourceType, root, editVersion, children, start, out bool isImportMetaOverride, out bool replaceVersion, out bool removeVersion);

                HashSet<string> writtenChoices = null;
                foreach (KeyValuePair<string, JsonElement> entry in dedup)
                {
                    string name = entry.Key;
                    if ((root && name is "resourceType" or "id" or "_id" or "meta")
                        || (!isImportMetaOverride && (removeVersion || replaceVersion) && name is "versionId" or "_versionId"))
                    {
                        continue;
                    }

                    bool isCompanion = name.Length > 0 && name[0] == '_';
                    string elementName = isCompanion ? name[1..] : name;
                    bool hasBinding = children.TryGetValue(elementName, out ChildBinding binding);

                    WriteObjectMember(
                        node,
                        dedup,
                        type,
                        resourceType,
                        isResource,
                        editVersion,
                        start,
                        name,
                        isCompanion,
                        elementName,
                        hasBinding,
                        binding,
                        entry.Value,
                        ref writtenChoices);
                }

                _output.Append('}');
            }

            private void WriteObjectPreamble(
                JsonElement node,
                Dictionary<string, JsonElement> dedup,
                IType type,
                string resourceType,
                bool root,
                bool editVersion,
                FrozenDictionary<string, ChildBinding> children,
                int start,
                out bool isImportMetaOverride,
                out bool replaceVersion,
                out bool removeVersion)
            {
                if (root)
                {
                    WriteKnownPropertyName("\"resourceType\":", start);
                    WriteString(resourceType);
                    bool hasId = TryGetMember(node, dedup, "id", out JsonElement idElement);
                    if (hasId || TryGetMember(node, dedup, "_id", out _))
                    {
                        bool hasIdBinding = children.TryGetValue("id", out ChildBinding idBinding);
                        WriteJsonProperty(node, dedup, type, start, "id", companion: false, "id", hasIdBinding, idBinding, hasId ? idElement : default);
                    }

                    bool hasMeta = TryGetMember(node, dedup, "meta", out JsonElement metaElement);
                    WriteJsonMeta(start, hasMeta ? metaElement : default, editVersion: true);
                }

                isImportMetaOverride = editVersion && _lastUpdatedOverride is not null;
                replaceVersion = editVersion && _versionIdOverride is not null;
                removeVersion = editVersion && _omitVersionId;
                if (editVersion)
                {
                    if (replaceVersion)
                    {
                        WriteVersion(start);
                    }
                    else if (!removeVersion)
                    {
                        WriteJsonRootMetaScalar(node, dedup, start, "versionId", "\"versionId\":", "id");
                    }

                    if (isImportMetaOverride)
                    {
                        WriteKnownPropertyName("\"lastUpdated\":", start);
                        WriteString(_lastUpdatedOverride);
                    }
                    else
                    {
                        WriteJsonRootMetaScalar(node, dedup, start, "lastUpdated", "\"lastUpdated\":", "instant");
                    }
                }
            }

            private void WriteObjectMember(
                JsonElement node,
                Dictionary<string, JsonElement> dedup,
                IType type,
                string resourceType,
                bool isResource,
                bool editVersion,
                int start,
                string name,
                bool isCompanion,
                string elementName,
                bool hasBinding,
                ChildBinding binding,
                JsonElement value,
                ref HashSet<string> writtenChoices)
            {
                if (isResource && name == "resourceType")
                {
                    WriteKnownPropertyName("\"resourceType\":", start);
                    WriteString(resourceType);
                }
                else if (isResource && name == "meta")
                {
                    WriteJsonMeta(start, value, editVersion: false);
                }
                else
                {
                    int before = _output.Length;
                    ITypeExtended definition = WriteJsonProperty(node, dedup, type, start, name, isCompanion, elementName, hasBinding, binding, value, rootMeta: editVersion);
                    if (definition is not null && _output.Length != before && definition.Info.IsChoiceElement && !definition.IsCollection
                        && !(writtenChoices ??= new HashSet<string>(StringComparer.Ordinal)).Add(definition.Info.Name))
                    {
                        throw Invalid("Multiple values for a singleton choice", definition.Info.Name);
                    }
                }
            }

            private static bool HasDuplicatePropertyNames(JsonElement node)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonProperty p in node.EnumerateObject())
                {
                    if (!seen.Add(p.Name))
                    {
                        return true;
                    }
                }

                return false;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static bool TryMarkSeen(
                string name,
                bool isCompanion,
                bool hasBinding,
                ChildBinding binding,
                ref ulong seenPrimary,
                ref ulong seenCompanion,
                ref HashSet<string> seenOverflow)
            {
                if (hasBinding && binding.BitIndex < 64)
                {
                    ulong bit = 1UL << binding.BitIndex;
                    if (isCompanion)
                    {
                        if ((seenCompanion & bit) != 0)
                        {
                            return false;
                        }

                        seenCompanion |= bit;
                        return true;
                    }

                    if ((seenPrimary & bit) != 0)
                    {
                        return false;
                    }

                    seenPrimary |= bit;
                    return true;
                }

                seenOverflow ??= new HashSet<string>(StringComparer.Ordinal);
                return seenOverflow.Add(name);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static bool TryGetMember(JsonElement node, Dictionary<string, JsonElement> dedup, string name, out JsonElement value)
            {
                return dedup is not null
                    ? dedup.TryGetValue(name, out value)
                    : node.TryGetProperty(name, out value);
            }

            private FrozenDictionary<string, ChildBinding> GetChildMapCached(IType parent)
            {
                return _schemaCache.GetOrAdd(
                    parent.Info.Name,
                    static (_, state) => BuildChildMap(state._schema, state.parent),
                    (_schema, parent));
            }

            private void WriteVersion(int objectStart)
            {
                WriteKnownPropertyName("\"versionId\":", objectStart);
                WriteString(_versionIdOverride);
            }

            private void WriteJsonRootMetaScalar(JsonElement meta, Dictionary<string, JsonElement> dedup, int start, string name, string quotedName, string type)
            {
                bool normalizeInstant = name == "lastUpdated";
                bool hasValue = TryGetMember(meta, dedup, name, out JsonElement value);
                if (normalizeInstant && hasValue && value.ValueKind == JsonValueKind.Null)
                {
                    throw Invalid("Expected a FHIR instant or a full date", name);
                }

                if (hasValue && TryGetJsonPrimitiveScalar(value, out bool isString, out string stringLiteral))
                {
                    WriteKnownPropertyName(quotedName, start);
                    WriteJsonPrimitiveValue(value, isString, stringLiteral, type, name, -1, normalizeInstant);
                }
            }

            private void WriteJsonMeta(int objectStart, JsonElement value, bool editVersion)
            {
                if (IsNullOrUndefined(value))
                {
                    if (editVersion && (_versionIdOverride is not null || _lastUpdatedOverride is not null))
                    {
                        WriteKnownPropertyName("\"meta\":", objectStart);
                        int metaStart = _output.Length;
                        _output.Append('{');
                        if (_versionIdOverride is not null)
                        {
                            WriteVersion(metaStart);
                        }

                        if (_lastUpdatedOverride is not null)
                        {
                            WriteKnownPropertyName("\"lastUpdated\":", metaStart);
                            WriteString(_lastUpdatedOverride);
                        }

                        _output.Append('}');
                    }

                    return;
                }

                if (value.ValueKind != JsonValueKind.Object)
                {
                    throw Invalid("Expected a Meta object", "meta");
                }

                int start = _output.Length;
                WriteKnownPropertyName("\"meta\":", objectStart);
                int valueStart = _output.Length;
                _path.Add(new PathFrame("meta", -1));
                WriteJsonObject(value, _metaType, editVersion: editVersion);
                _path.RemoveAt(_path.Count - 1);
                if (_output.Length == valueStart + 2)
                {
                    _output.Length = start;
                    NormalizedDivergedFromInput = true;
                }
            }

            private ITypeExtended WriteJsonProperty(
                JsonElement node,
                Dictionary<string, JsonElement> dedup,
                IType parent,
                int objectStart,
                string name,
                bool companion,
                string elementName,
                bool hasBinding,
                ChildBinding binding,
                JsonElement value,
                bool rootMeta = false)
            {
                if (!hasBinding || (companion && !binding.IsPrimitive))
                {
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
                    if (!companion || !TryGetMember(node, dedup, elementName, out _))
                    {
                        bool normalizeInstant = parent.Info.Name == "Meta" && elementName == "lastUpdated";
                        bool metadataOnly = rootMeta && elementName is "versionId" or "lastUpdated";
                        JsonElement companionElement = companion
                            ? value
                            : (TryGetMember(node, dedup, binding.CompanionName, out JsonElement foundCompanion) ? foundCompanion : default);
                        WriteJsonPrimitiveProperty(
                            objectStart,
                            binding,
                            name,
                            companion ? default : value,
                            companionElement,
                            definition.IsCollection,
                            type.Info.Name,
                            normalizeInstant,
                            metadataOnly);
                    }

                    return definition;
                }

                if (IsNullOrUndefined(value))
                {
                    NormalizedDivergedFromInput = true;
                    return definition;
                }

                bool stripSoftDelete = rootMeta && _stripSoftDeleteExtensions && elementName == "extension";
                int start = _output.Length;
                WriteKnownPropertyName(binding.QuotedName, objectStart);
                if (definition.IsCollection)
                {
                    int arrayStart = _output.Length;
                    _output.Append('[');
                    if (value.ValueKind == JsonValueKind.Array)
                    {
                        int i = 0;
                        foreach (JsonElement item in value.EnumerateArray())
                        {
                            int itemStart = _output.Length;
                            if (stripSoftDelete && item.ValueKind == JsonValueKind.Object && HasSoftDeleteUrl(item))
                            {
                                NormalizedDivergedFromInput = true;
                                i++;
                                continue;
                            }

                            if (itemStart > arrayStart + 1)
                            {
                                _output.Append(',');
                            }

                            if (!WriteJsonComplexValue(item, type, name, i))
                            {
                                _output.Length = itemStart;
                                NormalizedDivergedFromInput = true;
                            }

                            i++;
                        }
                    }
                    else
                    {
                        NormalizedDivergedFromInput = true;
                        if (!(stripSoftDelete && value.ValueKind == JsonValueKind.Object && HasSoftDeleteUrl(value)))
                        {
                            if (!WriteJsonComplexValue(value, type, name, 0))
                            {
                                _output.Length = arrayStart + 1;
                            }
                        }
                    }

                    if (_output.Length > arrayStart + 1)
                    {
                        _output.Append(']');
                    }
                    else
                    {
                        _output.Length = start;
                        NormalizedDivergedFromInput = true;
                    }
                }
                else
                {
                    JsonElement complexNode = value;
                    if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 1)
                    {
                        JsonElement first = value[0];
                        if (first.ValueKind == JsonValueKind.Object)
                        {
                            complexNode = first;
                            NormalizedDivergedFromInput = true;
                        }
                    }

                    if (!WriteJsonComplexValue(complexNode, type, name, -1))
                    {
                        _output.Length = start;
                        NormalizedDivergedFromInput = true;
                    }
                }

                return definition;
            }

            private bool WriteJsonComplexValue(JsonElement value, IType type, string segment, int index)
            {
                if (IsNullOrUndefined(value))
                {
                    return false;
                }

                if (value.ValueKind != JsonValueKind.Object)
                {
                    throw Invalid($"Expected a {type.Info.Name} object", segment, index);
                }

                int start = _output.Length;
                _path.Add(new PathFrame(segment, index));
                WriteJsonObject(value, type);
                _path.RemoveAt(_path.Count - 1);
                if (_output.Length > start + 2)
                {
                    return true;
                }

                _output.Length = start;
                NormalizedDivergedFromInput = true;
                return false;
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

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static bool IsNullOrUndefined(JsonElement element) => element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void WriteKnownPropertyName(string quotedName, int objectStart)
            {
                if (_output.Length > objectStart + 1)
                {
                    _output.Append(',');
                }

                _output.Append(quotedName);
            }
        }
    }
}
