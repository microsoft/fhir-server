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
            private readonly List<ScannedProperty> _propScratch = new(32);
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
                        || string.IsNullOrEmpty(resourceType = GetStringAllowingLoneSurrogates(discriminator)))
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
                    string refText = GetStringAllowingLoneSurrogates(refElement);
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
                    int propStart = _propScratch.Count;
                    bool hasDuplicate = false;

                    ulong seenPrimary = 0;
                    ulong seenCompanion = 0;
                    bool seenResourceType = false;
                    HashSet<string> seenOverflow = null;

                    foreach (JsonProperty property in node.EnumerateObject())
                    {
                        string name = property.Name;
                        bool isCompanion = name.Length > 0 && name[0] == '_';
                        string elementName = isCompanion ? name[1..] : name;
                        bool hasBinding = children.TryGetValue(elementName, out ChildBinding binding);

                        if (!hasDuplicate)
                        {
                            if (name == "resourceType")
                            {
                                if (seenResourceType)
                                {
                                    hasDuplicate = true;
                                }
                                else
                                {
                                    seenResourceType = true;
                                }
                            }
                            else if (!TryMarkSeen(name, isCompanion, hasBinding, binding, ref seenPrimary, ref seenCompanion, ref seenOverflow))
                            {
                                hasDuplicate = true;
                            }
                        }

                        _propScratch.Add(new ScannedProperty(name, elementName, isCompanion, hasBinding, binding, property.Value));
                    }

                    int propEnd = _propScratch.Count;
                    try
                    {
                        if (hasDuplicate)
                        {
                            // Duplicate property name detected up front: emit once with last-wins deduplication (O(N), no rewind).
                            NormalizedDivergedFromInput = true;
                            var dedup = new Dictionary<string, JsonElement>(propEnd - propStart, StringComparer.Ordinal);
                            for (int i = propStart; i < propEnd; i++)
                            {
                                ScannedProperty scanned = _propScratch[i];
                                dedup[scanned.Name] = scanned.Value;
                            }

                            WriteJsonObjectDeduplicated(node, dedup, type, resourceType, isResource, root, editVersion, children, start);
                        }
                        else
                        {
                            WriteJsonObjectScanned(node, propStart, propEnd, type, resourceType, isResource, root, editVersion, children, start);
                        }
                    }
                    finally
                    {
                        if (_propScratch.Count > propStart)
                        {
                            _propScratch.RemoveRange(propStart, _propScratch.Count - propStart);
                        }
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

            private void WriteJsonObjectScanned(
                JsonElement node,
                int propStart,
                int propEnd,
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

                HashSet<string> writtenChoices = null;

                for (int i = propStart; i < propEnd; i++)
                {
                    ScannedProperty scanned = _propScratch[i];
                    string name = scanned.Name;
                    if ((root && name is "resourceType" or "id" or "_id" or "meta")
                        || (!isImportMetaOverride && (removeVersion || replaceVersion) && name is "versionId" or "_versionId"))
                    {
                        continue;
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
                        scanned.IsCompanion,
                        scanned.ElementName,
                        scanned.HasBinding,
                        scanned.Binding,
                        scanned.Value,
                        ref writtenChoices);
                }

                _output.Append('}');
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
                    TryGetMember(node, dedup, "meta", out JsonElement metaElement);
                    bool hasIdCompanion = TryGetMember(node, dedup, "_id", out _);

                    // SQL import reads the first versionId and lastUpdated, including those inside _id extensions.
                    bool metaBeforeId = _lastUpdatedOverride is not null && hasIdCompanion;
                    if (metaBeforeId)
                    {
                        WriteJsonMeta(start, metaElement, editVersion: true);
                    }

                    bool hasId = TryGetMember(node, dedup, "id", out JsonElement idElement);
                    if (hasId || hasIdCompanion)
                    {
                        bool hasIdBinding = children.TryGetValue("id", out ChildBinding idBinding);
                        WriteJsonProperty(node, dedup, type, start, "id", companion: false, "id", hasIdBinding, idBinding, hasId ? idElement : default);
                    }

                    if (!metaBeforeId)
                    {
                        WriteJsonMeta(start, metaElement, editVersion: true);
                    }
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
                if (hasValue && value.ValueKind == JsonValueKind.Null)
                {
                    NormalizedDivergedFromInput = true;
                    return;
                }

                if (hasValue && TryGetJsonPrimitiveScalar(value, out bool isString, out string stringLiteral))
                {
                    WriteKnownPropertyName(quotedName, start);
                    WriteJsonPrimitiveValue(value, isString, stringLiteral, type, name, -1, normalizeInstant);
                }
            }

            private void WriteJsonMeta(int objectStart, JsonElement value, bool editVersion)
            {
                if (value.ValueKind == JsonValueKind.Array && TryUnwrapSingletonObjectArray(value, out JsonElement unwrappedMeta))
                {
                    NormalizedDivergedFromInput = true;
                    value = unwrappedMeta;
                }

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
                        bool omitCompanion = metadataOnly && _lastUpdatedOverride is not null
                            && (elementName == "lastUpdated" || _versionIdOverride is not null);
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
                            metadataOnly,
                            omitCompanion);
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
                    if (value.ValueKind == JsonValueKind.Array && TryUnwrapSingletonObjectArray(value, out JsonElement unwrappedComplex))
                    {
                        NormalizedDivergedFromInput = true;
                        if (IsNullOrUndefined(unwrappedComplex))
                        {
                            _output.Length = start;
                            return definition;
                        }

                        complexNode = unwrappedComplex;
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

            private readonly record struct ScannedProperty(
                string Name,
                string ElementName,
                bool IsCompanion,
                bool HasBinding,
                ChildBinding Binding,
                JsonElement Value);
        }
    }
}
