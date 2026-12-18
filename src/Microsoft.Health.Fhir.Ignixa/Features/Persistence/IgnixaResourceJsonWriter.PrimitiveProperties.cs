// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.Health.Fhir.Ignixa.Features.Persistence
{
    /// <summary>
    /// Primitive property and companion-extension array emitters for <see cref="IgnixaResourceJsonWriter"/>.
    /// </summary>
    internal static partial class IgnixaResourceJsonWriter
    {
        private sealed partial class Writer
        {
            private void WriteJsonPrimitiveProperty(
                int objectStart,
                ChildBinding binding,
                string valueErrorSegment,
                JsonElement value,
                JsonElement companion,
                bool collection,
                string type,
                bool normalizeInstant,
                bool metadataOnly,
                bool omitCompanion)
            {
                if (collection)
                {
                    WriteJsonPrimitiveArrays(objectStart, binding, valueErrorSegment, value, companion, type);
                    return;
                }

                bool hasMetadata = TryGetJsonPrimitiveMetadata(value, companion, valueErrorSegment, binding.CompanionName, -1, out JsonElement metadata);
                if (!metadataOnly && TryGetJsonPrimitiveScalar(value, out bool isString, out string stringLiteral))
                {
                    WriteKnownPropertyName(binding.QuotedName, objectStart);
                    WriteJsonPrimitiveValue(value, isString, stringLiteral, type, valueErrorSegment, -1, normalizeInstant, binding.AllowedCodes);
                }

                if (hasMetadata)
                {
                    int start = _output.Length;
                    WriteKnownPropertyName(binding.QuotedCompanionName, objectStart);
                    bool wroteMetadata = WriteJsonComplexValue(metadata, _elementType, binding.CompanionName, -1);
                    if (!wroteMetadata || omitCompanion)
                    {
                        _output.Length = start;
                        NormalizedDivergedFromInput = true;
                    }
                }
            }

            private void WriteJsonPrimitiveArrays(int objectStart, ChildBinding binding, string valueErrorSegment, JsonElement values, JsonElement companions, string type)
            {
                bool hasValuesProp = !IsNullOrUndefined(values);
                bool hasCompanionsProp = !IsNullOrUndefined(companions);

                if ((hasValuesProp && values.ValueKind != JsonValueKind.Array) || (hasCompanionsProp && companions.ValueKind != JsonValueKind.Array))
                {
                    NormalizedDivergedFromInput = true;
                }

                int count = Math.Max(JsonSlotCount(values), JsonSlotCount(companions));
                if (count == 0)
                {
                    if (hasValuesProp || hasCompanionsProp)
                    {
                        NormalizedDivergedFromInput = true;
                    }

                    return;
                }

                var slots = new List<JsonPrimitiveSlot>(count);
                Writer metadataWriter = null;
                bool hasValues = false;
                bool hasMetadata = false;
                bool isValuesArray = values.ValueKind == JsonValueKind.Array;
                bool isCompanionsArray = companions.ValueKind == JsonValueKind.Array;
                JsonElement.ArrayEnumerator valuesEnumerator = isValuesArray ? values.EnumerateArray() : default;
                JsonElement.ArrayEnumerator companionsEnumerator = isCompanionsArray ? companions.EnumerateArray() : default;

                for (int i = 0; i < count; i++)
                {
                    JsonElement input = isValuesArray
                        ? (valuesEnumerator.MoveNext() ? valuesEnumerator.Current : default)
                        : (i == 0 ? values : default);
                    JsonElement companion = isCompanionsArray
                        ? (companionsEnumerator.MoveNext() ? companionsEnumerator.Current : default)
                        : (i == 0 ? companions : default);
                    bool hasItemMetadata = TryGetJsonPrimitiveMetadata(input, companion, valueErrorSegment, binding.CompanionName, i, out JsonElement metadata);
                    bool hasScalar = TryGetJsonPrimitiveScalar(input, out bool isString, out string stringLiteral);
                    int metadataStart = 0;
                    int metadataLength = 0;
                    if (hasItemMetadata)
                    {
                        metadataWriter ??= new Writer(_schema, _versionIdOverride, lastUpdatedOverride: null, _omitVersionId, 128, _truncateDateTimeToDate, _rejectConditionalReferences && _nestedResourceDepth == 0, stripSoftDeleteExtensions: false);
                        metadataWriter._path.Clear();
                        metadataWriter._path.AddRange(_path);
                        metadataStart = metadataWriter._output.Length;
                        metadataWriter.WriteJsonComplexValue(metadata, _elementType, binding.CompanionName, i);
                        metadataLength = metadataWriter._output.Length - metadataStart;
                        if (metadataLength == 0)
                        {
                            NormalizedDivergedFromInput = true;
                        }
                    }

                    if (hasScalar || metadataLength != 0)
                    {
                        slots.Add(new JsonPrimitiveSlot(hasScalar, input, isString, stringLiteral, i, metadataStart, metadataLength));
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
                    WriteKnownPropertyName(binding.QuotedName, objectStart);
                    _output.Append('[');
                    for (int i = 0; i < slots.Count; i++)
                    {
                        if (i > 0)
                        {
                            _output.Append(',');
                        }

                        JsonPrimitiveSlot slot = slots[i];
                        if (!slot.HasValue)
                        {
                            _output.Append("null");
                        }
                        else
                        {
                            WriteJsonPrimitiveValue(slot.Value, slot.IsString, slot.StringLiteral, type, valueErrorSegment, slot.SlotIndex, allowedCodes: binding.AllowedCodes);
                        }
                    }

                    _output.Append(']');
                }

                if (hasMetadata)
                {
                    WriteKnownPropertyName(binding.QuotedCompanionName, objectStart);
                    _output.Append('[');
                    for (int i = 0; i < slots.Count; i++)
                    {
                        if (i > 0)
                        {
                            _output.Append(',');
                        }

                        JsonPrimitiveSlot slot = slots[i];
                        if (slot.MetadataLength == 0)
                        {
                            _output.Append("null");
                        }
                        else
                        {
                            _output.Append(metadataWriter._output.ToString(slot.MetadataStart, slot.MetadataLength));
                        }
                    }

                    _output.Append(']');
                }
            }

            private bool TryGetJsonPrimitiveMetadata(JsonElement value, JsonElement companion, string valueSegment, string companionSegment, int index, out JsonElement metadata)
            {
                if (!IsNullOrUndefined(companion))
                {
                    if (value.ValueKind == JsonValueKind.Object)
                    {
                        throw Invalid("Conflicting primitive metadata", companionSegment, index);
                    }

                    metadata = RequireJsonElement(companion, companionSegment, index);
                    return true;
                }

                if (value.ValueKind == JsonValueKind.Object)
                {
                    NormalizedDivergedFromInput = true;
                    metadata = RequireJsonElement(value, valueSegment, index);
                    return true;
                }

                metadata = default;
                return false;
            }

            private bool TryGetJsonPrimitiveScalar(JsonElement value, out bool isString, out string stringLiteral)
            {
                switch (value.ValueKind)
                {
                    case JsonValueKind.Undefined:
                    case JsonValueKind.Null:
                    case JsonValueKind.Object:
                        isString = false;
                        stringLiteral = null;
                        return false;
                    case JsonValueKind.String:
                        string text = GetStringAllowingLoneSurrogates(value, out bool replacedLoneSurrogate);
                        if (replacedLoneSurrogate)
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        if (string.IsNullOrWhiteSpace(text))
                        {
                            NormalizedDivergedFromInput = true;
                            isString = false;
                            stringLiteral = null;
                            return false;
                        }

                        isString = true;
                        stringLiteral = text;
                        return true;
                    case JsonValueKind.True:
                        isString = false;
                        stringLiteral = "true";
                        return true;
                    case JsonValueKind.False:
                        isString = false;
                        stringLiteral = "false";
                        return true;
                    case JsonValueKind.Number:
                        isString = false;
                        stringLiteral = value.GetRawText();
                        return true;
                    default:
                        isString = false;
                        stringLiteral = null;
                        return true;
                }
            }

            private JsonElement RequireJsonElement(JsonElement value, string segment, int index)
            {
                if (value.ValueKind != JsonValueKind.Object)
                {
                    throw Invalid("Expected an Element object", segment, index);
                }

                foreach (JsonProperty prop in value.EnumerateObject())
                {
                    if (prop.Name is not ("id" or "extension"))
                    {
                        throw Invalid($"Unexpected primitive metadata property '{prop.Name}'", segment, index);
                    }
                }

                return value;
            }

            private static int JsonSlotCount(JsonElement node) =>
                node.ValueKind == JsonValueKind.Array ? node.GetArrayLength() : IsNullOrUndefined(node) ? 0 : 1;

            private readonly record struct JsonPrimitiveSlot(bool HasValue, JsonElement Value, bool IsString, string StringLiteral, int SlotIndex, int MetadataStart, int MetadataLength);
        }
    }
}
