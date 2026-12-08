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
using System.Text.Json;
using System.Text.Json.Nodes;
using Ignixa.Abstractions;
using Ignixa.Serialization.SourceNodes;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Ignixa.Features.Persistence
{
    /// <summary>
    /// Writes a FHIR resource (<see cref="ResourceJsonNode"/> or <see cref="JsonElement"/>) to Firely-compatible
    /// canonical persistence JSON using Ignixa's generated <see cref="IFhirSchemaProvider"/> and .NET primitives.
    /// </summary>
    internal static class IgnixaResourceJsonWriter
    {
        private static readonly SearchValues<char> Base64Whitespace = SearchValues.Create(" \t\r\n");

        // All printable ASCII characters (0x20..0x7E) except '"' and '\', which never require JSON escaping.
        private static readonly SearchValues<char> SafeAsciiJsonChars = SearchValues.Create(
            " !#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_`abcdefghijklmnopqrstuvwxyz{|}~");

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

            using var writer = new Writer(
                schema,
                versionIdOverride,
                lastUpdatedOverride: null,
                omitVersionId,
                initialCapacity > 0 ? initialCapacity : 512,
                truncateDateTimeToDate,
                rejectConditionalReferences,
                stripSoftDeleteExtensions: false);
            writer.WriteObject(root, null, root: true);
            normalizedDivergedFromInput = writer.NormalizedDivergedFromInput;
            return writer.ToString();
        }

        /// <summary>
        /// Validates and serializes a <see cref="JsonElement"/> FHIR resource object directly to canonical
        /// persistence JSON without materializing a <see cref="JsonNode"/> DOM.
        /// </summary>
        /// <param name="root">The root JSON element of the FHIR resource.</param>
        /// <param name="schema">The active FHIR version schema.</param>
        /// <param name="normalizedDivergedFromInput">
        /// <c>true</c> when canonicalization omitted empty/blank elements, trimmed string whitespace,
        /// truncated a <c>date</c>, stripped soft-deleted extensions, or reshaped a permissive collection/singleton.
        /// </param>
        /// <param name="versionIdOverride">Optional value replacing <c>meta.versionId</c> in the serialized output.</param>
        /// <param name="lastUpdatedOverride">Optional formatted FHIR instant replacing <c>meta.lastUpdated</c> in the serialized output.</param>
        /// <param name="omitVersionId">When <c>true</c>, omits <c>meta.versionId</c> from the serialized output.</param>
        /// <param name="initialCapacity">Optional initial output buffer capacity in characters.</param>
        /// <param name="truncateDateTimeToDate">When <c>true</c>, truncates time components on <c>date</c> primitives to match Firely's parser.</param>
        /// <param name="rejectConditionalReferences">When <c>true</c>, throws <see cref="NotSupportedException"/> if any top-level or nested non-contained <c>Reference.reference</c> contains <c>'?'</c>.</param>
        /// <param name="stripSoftDeleteExtensions">When <c>true</c>, omits root <c>meta.extension</c> entries matching <see cref="Core.Models.KnownFhirPaths.AzureSoftDeletedExtensionUrl"/>.</param>
        /// <returns>The canonical JSON string.</returns>
        internal static string Write(
            JsonElement root,
            IFhirSchemaProvider schema,
            out bool normalizedDivergedFromInput,
            string versionIdOverride = null,
            string lastUpdatedOverride = null,
            bool omitVersionId = false,
            int initialCapacity = 0,
            bool truncateDateTimeToDate = true,
            bool rejectConditionalReferences = false,
            bool stripSoftDeleteExtensions = false)
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("Expected a FHIR resource JSON object at ''.");
            }

            using var writer = new Writer(
                schema,
                versionIdOverride,
                lastUpdatedOverride,
                omitVersionId,
                initialCapacity > 0 ? initialCapacity : 512,
                truncateDateTimeToDate,
                rejectConditionalReferences,
                stripSoftDeleteExtensions);
            writer.WriteJsonObject(root, null, root: true);
            normalizedDivergedFromInput = writer.NormalizedDivergedFromInput;
            return writer.ToString();
        }

        /// <summary>
        /// Validates a raw <c>Extension</c> JSON object against the active schema using the same rules as
        /// full resource serialization (rejecting unknown properties, duplicate <c>value[x]</c>, and invalid primitives).
        /// </summary>
        internal static void ValidateExtension(JsonObject extension, IFhirSchemaProvider schema, string pathPrefix)
        {
            IType extensionType = schema.GetTypeDefinition("Extension")
                ?? throw new InvalidOperationException("The active FHIR schema does not define 'Extension'.");
            using var writer = new Writer(schema, versionIdOverride: null, lastUpdatedOverride: null, omitVersionId: false, initialCapacity: 128, truncateDateTimeToDate: true, rejectConditionalReferences: false, stripSoftDeleteExtensions: false);
            writer.ValidateComplexElement(extension, extensionType, pathPrefix);
        }

        /// <summary>
        /// Validates a raw <c>Extension</c> <see cref="JsonElement"/> object against the active schema using the same
        /// rules as full resource serialization without materializing a <see cref="JsonNode"/> DOM.
        /// </summary>
        internal static void ValidateExtension(JsonElement extension, IFhirSchemaProvider schema, string pathPrefix)
        {
            IType extensionType = schema.GetTypeDefinition("Extension")
                ?? throw new InvalidOperationException("The active FHIR schema does not define 'Extension'.");
            using var writer = new Writer(schema, versionIdOverride: null, lastUpdatedOverride: null, omitVersionId: false, initialCapacity: 128, truncateDateTimeToDate: true, rejectConditionalReferences: false, stripSoftDeleteExtensions: false);
            writer.ValidateComplexJsonElement(extension, extensionType, pathPrefix);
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
                        map.TryAdd(
                            concreteName,
                            new ChildBinding(
                                metadata,
                                target,
                                isPrimitive,
                                isPrimitive ? "_" + concreteName : null,
                                "\"" + concreteName + "\":",
                                isPrimitive ? "\"_" + concreteName + "\":" : null));
                    }
                }
                else
                {
                    IType target = ResolveNonChoiceTarget(schema, parent, childName, metadata);
                    if (target is not null)
                    {
                        bool isPrimitive = IsPrimitive(target);
                        map.TryAdd(
                            childName,
                            new ChildBinding(
                                metadata,
                                target,
                                isPrimitive,
                                isPrimitive ? "_" + childName : null,
                                "\"" + childName + "\":",
                                isPrimitive ? "\"_" + childName + "\":" : null));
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

        private static bool IsEffectivelyEmpty(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Undefined:
                case JsonValueKind.Null:
                    return true;
                case JsonValueKind.Object:
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        if (!IsEffectivelyEmpty(property.Value))
                        {
                            return false;
                        }
                    }

                    return true;
                case JsonValueKind.Array:
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Null || !IsEffectivelyEmpty(item))
                        {
                            return false;
                        }
                    }

                    return true;
                default:
                    return false;
            }
        }

        internal static bool HasSoftDeleteUrl(JsonElement extension)
        {
            return extension.ValueKind == JsonValueKind.Object
                && extension.TryGetProperty("url", out JsonElement urlElement)
                && urlElement.ValueKind == JsonValueKind.String
                && urlElement.GetString().AsSpan().Trim().Equals(KnownFhirPaths.AzureSoftDeletedExtensionUrl, StringComparison.Ordinal);
        }

        private static bool IsReadableTemporal(string type, string text, bool allowDateTimeInDate)
        {
            if (text.Length == 0)
            {
                return true;
            }

            ReadOnlySpan<char> span = text.AsSpan();
            return type switch
            {
                "date" => (allowDateTimeInDate || !span.Contains('T')) && IsValidDateTime(span),
                "dateTime" => IsValidDateTime(span),
                "time" => IsValidTime(span),
                _ => throw new ArgumentOutOfRangeException(nameof(type)),
            };
        }

        private static bool IsValidDecimalSyntax(ReadOnlySpan<char> text)
        {
            int len = text.Length;
            if (len == 0)
            {
                return false;
            }

            int i = 0;
            if (text[i] == '-')
            {
                if (++i == len)
                {
                    return false;
                }
            }

            if (text[i] == '0')
            {
                i++;
            }
            else if ((uint)(text[i] - '1') <= 8u)
            {
                i++;
                while (i < len && (uint)(text[i] - '0') <= 9u)
                {
                    i++;
                }
            }
            else
            {
                return false;
            }

            if (i < len && text[i] == '.')
            {
                i++;
                int fracStart = i;
                while (i < len && (uint)(text[i] - '0') <= 9u)
                {
                    i++;
                }

                if (i == fracStart)
                {
                    return false;
                }
            }

            if (i < len && (text[i] == 'e' || text[i] == 'E'))
            {
                i++;
                if (i < len && (text[i] == '+' || text[i] == '-'))
                {
                    i++;
                }

                int expStart = i;
                while (i < len && (uint)(text[i] - '0') <= 9u)
                {
                    i++;
                }

                if (i == expStart)
                {
                    return false;
                }
            }

            return i == len;
        }

        private static bool IsValidDateTime(ReadOnlySpan<char> text)
        {
            int len = text.Length;
            if (len < 4 || !TryReadDigits4(text, 0, out int year) || year < 1)
            {
                return false;
            }

            if (len == 4)
            {
                return true;
            }

            if (len < 7 || text[4] != '-' || !TryReadDigits2(text, 5, out int month) || month < 1 || month > 12)
            {
                return false;
            }

            if (len == 7)
            {
                return true;
            }

            if (len < 10 || text[7] != '-' || !TryReadDigits2(text, 8, out int day) || day < 1 || day > DateTime.DaysInMonth(year, month))
            {
                return false;
            }

            if (len == 10)
            {
                return true;
            }

            if (len < 16 || text[10] != 'T'
                || !TryReadDigits2(text, 11, out int hour) || hour > 23
                || text[13] != ':'
                || !TryReadDigits2(text, 14, out int minute) || minute > 59)
            {
                return false;
            }

            int i = 16;
            if (i < len && text[i] == ':')
            {
                if (i + 3 > len || !TryReadDigits2(text, i + 1, out int second) || second > 60)
                {
                    return false;
                }

                i += 3;
                if (i < len && text[i] == '.')
                {
                    i++;
                    int fracStart = i;
                    while (i < len && (uint)(text[i] - '0') <= 9u)
                    {
                        i++;
                    }

                    if (i == fracStart)
                    {
                        return false;
                    }
                }
            }

            return ConsumeOptionalTimezone(text, i);
        }

        private static bool IsValidInstantSyntax(ReadOnlySpan<char> text)
        {
            int len = text.Length;
            if (len < 10
                || !TryReadDigits4(text, 0, out int year) || year < 1
                || text[4] != '-'
                || !TryReadDigits2(text, 5, out int month) || month < 1 || month > 12
                || text[7] != '-'
                || !TryReadDigits2(text, 8, out int day) || day < 1 || day > DateTime.DaysInMonth(year, month))
            {
                return false;
            }

            if (len == 10)
            {
                return true;
            }

            if (len < 19
                || text[10] != 'T'
                || !TryReadDigits2(text, 11, out int hour) || hour > 23
                || text[13] != ':'
                || !TryReadDigits2(text, 14, out int minute) || minute > 59
                || text[16] != ':'
                || !TryReadDigits2(text, 17, out int second) || second > 60)
            {
                return false;
            }

            int i = 19;
            if (i < len && text[i] == '.')
            {
                i++;
                int fracStart = i;
                while (i < len && (uint)(text[i] - '0') <= 9u)
                {
                    i++;
                }

                if (i == fracStart)
                {
                    return false;
                }
            }

            return ConsumeOptionalTimezone(text, i);
        }

        private static bool IsValidTime(ReadOnlySpan<char> text)
        {
            int len = text.Length;
            if (len < 5
                || !TryReadDigits2(text, 0, out int hour) || hour > 23
                || text[2] != ':'
                || !TryReadDigits2(text, 3, out int minute) || minute > 59)
            {
                return false;
            }

            if (len == 5)
            {
                return true;
            }

            if (len < 8 || text[5] != ':' || !TryReadDigits2(text, 6, out int second) || second > 60)
            {
                return false;
            }

            if (len == 8)
            {
                return true;
            }

            if (text[8] != '.' || len == 9)
            {
                return false;
            }

            for (int i = 9; i < len; i++)
            {
                if ((uint)(text[i] - '0') > 9u)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool ConsumeOptionalTimezone(ReadOnlySpan<char> text, int index)
        {
            int len = text.Length;
            if (index == len)
            {
                return true;
            }

            char c = text[index];
            if (c == 'Z')
            {
                return index + 1 == len;
            }

            if ((c == '+' || c == '-') && index + 6 == len && text[index + 3] == ':')
            {
                if (TryReadDigits2(text, index + 1, out int offsetHours)
                    && TryReadDigits2(text, index + 4, out int offsetMinutes)
                    && offsetHours <= 14
                    && offsetMinutes <= 59
                    && !(offsetHours == 14 && offsetMinutes != 0))
                {
                    return true;
                }
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadDigits2(ReadOnlySpan<char> text, int offset, out int value)
        {
            uint d0 = (uint)(text[offset] - '0');
            uint d1 = (uint)(text[offset + 1] - '0');
            if (d0 <= 9u && d1 <= 9u)
            {
                value = (int)((d0 * 10u) + d1);
                return true;
            }

            value = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadDigits4(ReadOnlySpan<char> text, int offset, out int value)
        {
            uint d0 = (uint)(text[offset] - '0');
            uint d1 = (uint)(text[offset + 1] - '0');
            uint d2 = (uint)(text[offset + 2] - '0');
            uint d3 = (uint)(text[offset + 3] - '0');
            if (d0 <= 9u && d1 <= 9u && d2 <= 9u && d3 <= 9u)
            {
                value = (int)((d0 * 1000u) + (d1 * 100u) + (d2 * 10u) + d3);
                return true;
            }

            value = 0;
            return false;
        }

        internal static bool TryParseInstant(string text, out DateTimeOffset parsed)
        {
            parsed = default;
            if (text is null || !IsValidInstantSyntax(text.AsSpan()))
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

        private readonly record struct ChildBinding(
            ITypeExtended Definition,
            IType Type,
            bool IsPrimitive,
            string CompanionName,
            string QuotedName,
            string QuotedCompanionName);

        private readonly record struct PathFrame(string Segment, int Index);

        private struct PooledCharBuffer : IDisposable
        {
            private char[] _buffer;
            private int _length;

            public PooledCharBuffer(int initialCapacity)
            {
                _buffer = ArrayPool<char>.Shared.Rent(Math.Max(initialCapacity, 64));
                _length = 0;
            }

            public int Length
            {
                readonly get => _length;
                set => _length = value;
            }

            public readonly ReadOnlySpan<char> WrittenSpan => _buffer.AsSpan(0, _length);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Append(char value)
            {
                int pos = _length;
                if ((uint)pos < (uint)_buffer.Length)
                {
                    _buffer[pos] = value;
                    _length = pos + 1;
                }
                else
                {
                    GrowAndAppend(value);
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Append(string value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return;
                }

                Append(value.AsSpan());
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Append(ReadOnlySpan<char> value)
            {
                int count = value.Length;
                if (count == 0)
                {
                    return;
                }

                int pos = _length;
                if (pos > _buffer.Length - count)
                {
                    Grow(count);
                }

                value.CopyTo(_buffer.AsSpan(pos));
                _length = pos + count;
            }

            public readonly ReadOnlySpan<char> Slice(int start, int length) => _buffer.AsSpan(start, length);

            public readonly override string ToString() => new string(_buffer, 0, _length);

            public void Dispose()
            {
                char[] toReturn = _buffer;
                _buffer = null;
                _length = 0;
                if (toReturn is not null)
                {
                    ArrayPool<char>.Shared.Return(toReturn);
                }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private void GrowAndAppend(char value)
            {
                Grow(1);
                _buffer[_length++] = value;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private void Grow(int additionalCapacityRequired)
            {
                int newSize = Math.Max(_buffer.Length * 2, _length + additionalCapacityRequired);
                char[] newBuffer = ArrayPool<char>.Shared.Rent(newSize);
                _buffer.AsSpan(0, _length).CopyTo(newBuffer);
                ArrayPool<char>.Shared.Return(_buffer);
                _buffer = newBuffer;
            }
        }

        private sealed class Writer : IDisposable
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
            private PooledCharBuffer _output;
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
                _output = new PooledCharBuffer(initialCapacity);
            }

            public bool NormalizedDivergedFromInput { get; private set; }

            public override string ToString() => _output.ToString();

            public void Dispose() => _output.Dispose();

            private FrozenDictionary<string, ChildBinding> GetChildMapCached(IType parent)
            {
                return _schemaCache.GetOrAdd(
                    parent.Info.Name,
                    static (_, state) => BuildChildMap(state._schema, state.parent),
                    (_schema, parent));
            }

            public void ValidateComplexElement(JsonObject obj, IType type, string pathPrefix)
            {
                _path.Add(new PathFrame(pathPrefix, -1));
                WriteObject(obj, type);
                _path.RemoveAt(_path.Count - 1);
            }

            public void ValidateComplexJsonElement(JsonElement obj, IType type, string pathPrefix)
            {
                _path.Add(new PathFrame(pathPrefix, -1));
                WriteJsonObject(obj, type);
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
                    FrozenDictionary<string, ChildBinding> children = GetChildMapCached(type);

                    int start = _output.Length;
                    _output.Append('{');

                    if (root)
                    {
                        WriteKnownPropertyName("\"resourceType\":", start);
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
                            WriteRootMetaScalar(node, start, "versionId", "\"versionId\":", "id");
                        }

                        WriteRootMetaScalar(node, start, "lastUpdated", "\"lastUpdated\":", "instant");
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
                            WriteKnownPropertyName("\"resourceType\":", start);
                            WriteString(resourceType);
                        }
                        else if (isResource && name == "meta")
                        {
                            WriteMeta(start, value, editVersion: false);
                        }
                        else
                        {
                            int before = _output.Length;
                            ITypeExtended definition = WriteProperty(node, type, children, start, name, value, rootMeta: editVersion);
                            if (definition is not null && _output.Length != before && definition.Info.IsChoiceElement && !definition.IsCollection
                                && !(writtenChoices ??= new HashSet<string>(StringComparer.Ordinal)).Add(definition.Info.Name))
                            {
                                throw Invalid("Multiple values for a singleton choice", definition.Info.Name);
                            }
                        }
                    }

                    _output.Append('}');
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

            private void WriteRootMetaScalar(JsonObject meta, int start, string name, string quotedName, string type)
            {
                bool normalizeInstant = name == "lastUpdated";
                bool hasValue = meta.TryGetPropertyValue(name, out JsonNode value);
                if (normalizeInstant && hasValue && value is null)
                {
                    throw Invalid("Expected a FHIR instant or a full date", name);
                }

                if (TryGetPrimitiveScalar(value, out JsonNode scalar, out bool isString, out string stringLiteral))
                {
                    WriteKnownPropertyName(quotedName, start);
                    WritePrimitiveValue(scalar, isString, stringLiteral, type, name, -1, normalizeInstant);
                }
            }

            private void WriteMeta(int objectStart, JsonNode value, bool editVersion)
            {
                if (value is null)
                {
                    if (editVersion && _versionIdOverride is not null)
                    {
                        WriteKnownPropertyName("\"meta\":", objectStart);
                        int metaStart = _output.Length;
                        _output.Append('{');
                        WriteVersion(metaStart);
                        _output.Append('}');
                    }

                    return;
                }

                if (value is not JsonObject meta)
                {
                    throw Invalid("Expected a Meta object", "meta");
                }

                int start = _output.Length;
                WriteKnownPropertyName("\"meta\":", objectStart);
                int valueStart = _output.Length;
                _path.Add(new PathFrame("meta", -1));
                WriteObject(meta, _metaType, editVersion: editVersion);
                _path.RemoveAt(_path.Count - 1);
                if (_output.Length == valueStart + 2)
                {
                    _output.Length = start;
                    NormalizedDivergedFromInput = true;
                }
            }

            private void WriteVersion(int objectStart)
            {
                WriteKnownPropertyName("\"versionId\":", objectStart);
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
                            binding,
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

                int start = _output.Length;
                WriteKnownPropertyName(binding.QuotedName, objectStart);
                if (definition.IsCollection)
                {
                    if (value is not JsonArray)
                    {
                        NormalizedDivergedFromInput = true;
                    }

                    int arrayStart = _output.Length;
                    _output.Append('[');
                    int count = SlotCount(value);
                    for (int i = 0; i < count; i++)
                    {
                        int itemStart = _output.Length;
                        if (itemStart > arrayStart + 1)
                        {
                            _output.Append(',');
                        }

                        if (!WriteComplexValue(Slot(value, i), type, name, i))
                        {
                            _output.Length = itemStart;
                            NormalizedDivergedFromInput = true;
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
                    JsonNode complexNode = value;
                    if (value is JsonArray { Count: 1 } singleton && singleton[0] is JsonObject item)
                    {
                        complexNode = item;
                        NormalizedDivergedFromInput = true;
                    }

                    if (!WriteComplexValue(complexNode, type, name, -1))
                    {
                        _output.Length = start;
                        NormalizedDivergedFromInput = true;
                    }
                }

                return definition;
            }

            private void WritePrimitiveProperty(
                int objectStart,
                ChildBinding binding,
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
                    WritePrimitiveArrays(objectStart, binding, valueErrorSegment, value, companion, type);
                    return;
                }

                JsonObject metadata = PrimitiveMetadata(value, companion, valueErrorSegment, binding.CompanionName, -1);
                if (!metadataOnly && TryGetPrimitiveScalar(value, out JsonNode scalar, out bool isString, out string stringLiteral))
                {
                    WriteKnownPropertyName(binding.QuotedName, objectStart);
                    WritePrimitiveValue(scalar, isString, stringLiteral, type, valueErrorSegment, -1, normalizeInstant);
                }

                if (metadata is not null)
                {
                    int start = _output.Length;
                    WriteKnownPropertyName(binding.QuotedCompanionName, objectStart);
                    if (!WriteComplexValue(metadata, _elementType, binding.CompanionName, -1))
                    {
                        _output.Length = start;
                        NormalizedDivergedFromInput = true;
                    }
                }
            }

            private void WritePrimitiveArrays(int objectStart, ChildBinding binding, string valueErrorSegment, JsonNode values, JsonNode companions, string type)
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
                            WriteKnownPropertyName(binding.QuotedName, objectStart);
                            _output.Append('[');
                            WritePrimitiveValue(singleScalar, singleIsString, singleLiteral, type, valueErrorSegment, 0);
                            _output.Append(']');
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
                try
                {
                    bool hasValues = false;
                    bool hasMetadata = false;
                    for (int i = 0; i < count; i++)
                    {
                        JsonNode input = Slot(values, i);
                        JsonNode companion = Slot(companions, i);
                        JsonObject metadata = PrimitiveMetadata(input, companion, valueErrorSegment, binding.CompanionName, i);
                        bool hasScalar = TryGetPrimitiveScalar(input, out JsonNode value, out bool isString, out string stringLiteral);
                        int metadataStart = 0;
                        int metadataLength = 0;
                        if (metadata is not null)
                        {
                            metadataWriter ??= new Writer(_schema, _versionIdOverride, lastUpdatedOverride: null, _omitVersionId, 128, _truncateDateTimeToDate, _rejectConditionalReferences && _nestedResourceDepth == 0, stripSoftDeleteExtensions: false);
                            metadataWriter._path.Clear();
                            metadataWriter._path.AddRange(_path);
                            metadataStart = metadataWriter._output.Length;
                            metadataWriter.WriteComplexValue(metadata, _elementType, binding.CompanionName, i);
                            metadataLength = metadataWriter._output.Length - metadataStart;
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
                        WriteKnownPropertyName(binding.QuotedName, objectStart);
                        _output.Append('[');
                        for (int i = 0; i < slots.Count; i++)
                        {
                            if (i > 0)
                            {
                                _output.Append(',');
                            }

                            PrimitiveSlot slot = slots[i];
                            if (slot.Value is null)
                            {
                                _output.Append("null");
                            }
                            else
                            {
                                WritePrimitiveValue(slot.Value, slot.IsString, slot.StringLiteral, type, valueErrorSegment, slot.SlotIndex);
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

                            PrimitiveSlot slot = slots[i];
                            if (slot.MetadataLength == 0)
                            {
                                _output.Append("null");
                            }
                            else
                            {
                                _output.Append(metadataWriter._output.Slice(slot.MetadataStart, slot.MetadataLength));
                            }
                        }

                        _output.Append(']');
                    }
                }
                finally
                {
                    metadataWriter?.Dispose();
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

                int start = _output.Length;
                _path.Add(new PathFrame(segment, index));
                WriteObject(obj, type);
                _path.RemoveAt(_path.Count - 1);
                if (_output.Length > start + 2)
                {
                    return true;
                }

                _output.Length = start;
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
                WritePrimitiveValueCore(text, isString, type, errorSegment, errorIndex, normalizeInstant);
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
                    _output.Append('{');

                    if (root)
                    {
                        WriteKnownPropertyName("\"resourceType\":", start);
                        WriteString(resourceType);
                        bool hasId = node.TryGetProperty("id", out JsonElement idElement);
                        if (hasId || node.TryGetProperty("_id", out _))
                        {
                            WriteJsonProperty(node, type, children, start, "id", hasId ? idElement : default);
                        }

                        bool hasMeta = node.TryGetProperty("meta", out JsonElement metaElement);
                        WriteJsonMeta(start, hasMeta ? metaElement : default, editVersion: true);
                    }

                    bool isImportMetaOverride = editVersion && _lastUpdatedOverride is not null;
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
                            WriteJsonRootMetaScalar(node, start, "versionId", "\"versionId\":", "id");
                        }

                        if (isImportMetaOverride)
                        {
                            WriteKnownPropertyName("\"lastUpdated\":", start);
                            WriteString(_lastUpdatedOverride);
                        }
                        else
                        {
                            WriteJsonRootMetaScalar(node, start, "lastUpdated", "\"lastUpdated\":", "instant");
                        }
                    }

                    HashSet<string> writtenChoices = null;
                    foreach (JsonProperty property in node.EnumerateObject())
                    {
                        string name = property.Name;
                        if ((root && name is "resourceType" or "id" or "_id" or "meta")
                            || (!isImportMetaOverride && (removeVersion || replaceVersion) && name is "versionId" or "_versionId"))
                        {
                            continue;
                        }

                        if (isResource && name == "resourceType")
                        {
                            WriteKnownPropertyName("\"resourceType\":", start);
                            WriteString(resourceType);
                        }
                        else if (isResource && name == "meta")
                        {
                            WriteJsonMeta(start, property.Value, editVersion: false);
                        }
                        else
                        {
                            int before = _output.Length;
                            ITypeExtended definition = WriteJsonProperty(node, type, children, start, name, property.Value, rootMeta: editVersion);
                            if (definition is not null && _output.Length != before && definition.Info.IsChoiceElement && !definition.IsCollection
                                && !(writtenChoices ??= new HashSet<string>(StringComparer.Ordinal)).Add(definition.Info.Name))
                            {
                                throw Invalid("Multiple values for a singleton choice", definition.Info.Name);
                            }
                        }
                    }

                    _output.Append('}');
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

            private void WriteJsonRootMetaScalar(JsonElement meta, int start, string name, string quotedName, string type)
            {
                bool normalizeInstant = name == "lastUpdated";
                bool hasValue = meta.TryGetProperty(name, out JsonElement value);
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
                IType parent,
                FrozenDictionary<string, ChildBinding> children,
                int objectStart,
                string name,
                JsonElement value,
                bool rootMeta = false)
            {
                bool companion = name.Length > 0 && name[0] == '_';
                string elementName = companion ? name[1..] : name;

                if (!children.TryGetValue(elementName, out ChildBinding binding) || (companion && !binding.IsPrimitive))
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
                    if (!companion || !node.TryGetProperty(elementName, out _))
                    {
                        bool normalizeInstant = parent.Info.Name == "Meta" && elementName == "lastUpdated";
                        bool metadataOnly = rootMeta && elementName is "versionId" or "lastUpdated";
                        JsonElement companionElement = companion
                            ? value
                            : (node.TryGetProperty(binding.CompanionName, out JsonElement foundCompanion) ? foundCompanion : default);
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

            private void WriteJsonPrimitiveProperty(
                int objectStart,
                ChildBinding binding,
                string valueErrorSegment,
                JsonElement value,
                JsonElement companion,
                bool collection,
                string type,
                bool normalizeInstant,
                bool metadataOnly)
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
                    WriteJsonPrimitiveValue(value, isString, stringLiteral, type, valueErrorSegment, -1, normalizeInstant);
                }

                if (hasMetadata)
                {
                    int start = _output.Length;
                    WriteKnownPropertyName(binding.QuotedCompanionName, objectStart);
                    if (!WriteJsonComplexValue(metadata, _elementType, binding.CompanionName, -1))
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

                // Fast path for plain primitive JSON arrays without companion metadata (e.g., given: ["John", "James"]).
                if (hasValuesProp && !hasCompanionsProp && values.ValueKind == JsonValueKind.Array)
                {
                    int arrayLen = values.GetArrayLength();
                    if (arrayLen == 0)
                    {
                        NormalizedDivergedFromInput = true;
                        return;
                    }

                    int propStart = _output.Length;
                    bool savedDiverged = NormalizedDivergedFromInput;
                    WriteKnownPropertyName(binding.QuotedName, objectStart);
                    int arrStart = _output.Length;
                    _output.Append('[');
                    int idx = 0;
                    bool sawEmbeddedObject = false;
                    foreach (JsonElement item in values.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object)
                        {
                            sawEmbeddedObject = true;
                            break;
                        }

                        if (TryGetJsonPrimitiveScalar(item, out bool isString, out string literal))
                        {
                            if (_output.Length > arrStart + 1)
                            {
                                _output.Append(',');
                            }

                            WriteJsonPrimitiveValue(item, isString, literal, type, valueErrorSegment, idx);
                        }
                        else
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        idx++;
                    }

                    if (!sawEmbeddedObject)
                    {
                        if (_output.Length > arrStart + 1)
                        {
                            _output.Append(']');
                        }
                        else
                        {
                            _output.Length = propStart;
                            NormalizedDivergedFromInput = true;
                        }

                        return;
                    }

                    _output.Length = propStart;
                    NormalizedDivergedFromInput = savedDiverged;
                }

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
                try
                {
                    bool hasValues = false;
                    bool hasMetadata = false;
                    for (int i = 0; i < count; i++)
                    {
                        JsonElement input = JsonSlot(values, i);
                        JsonElement companion = JsonSlot(companions, i);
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
                                WriteJsonPrimitiveValue(slot.Value, slot.IsString, slot.StringLiteral, type, valueErrorSegment, slot.SlotIndex);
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
                                _output.Append(metadataWriter._output.Slice(slot.MetadataStart, slot.MetadataLength));
                            }
                        }

                        _output.Append(']');
                    }
                }
                finally
                {
                    metadataWriter?.Dispose();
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
                        string text = value.GetString();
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

            private void WriteJsonPrimitiveValue(JsonElement value, bool isString, string literal, string type, string errorSegment, int errorIndex, bool normalizeInstant = false)
            {
                if (literal is null)
                {
                    throw Invalid($"Expected a {type} primitive", errorSegment, errorIndex);
                }

                WritePrimitiveValueCore(literal, isString, type, errorSegment, errorIndex, normalizeInstant);
            }

            private void WritePrimitiveValueCore(string text, bool isString, string type, string errorSegment, int errorIndex, bool normalizeInstant)
            {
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

                        _output.Append(text);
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

                            _output.Append(formatted);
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
                    case "decimal" when IsValidDecimalSyntax(text.AsSpan()) && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _):
                        if (isString)
                        {
                            NormalizedDivergedFromInput = true;
                        }

                        _output.Append(text);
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

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static bool IsNullOrUndefined(JsonElement element) => element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;

            private static int JsonSlotCount(JsonElement node) =>
                node.ValueKind == JsonValueKind.Array ? node.GetArrayLength() : IsNullOrUndefined(node) ? 0 : 1;

            private static JsonElement JsonSlot(JsonElement node, int index) =>
                node.ValueKind == JsonValueKind.Array ? (index < node.GetArrayLength() ? node[index] : default) : (index == 0 ? node : default);

            private static int SlotCount(JsonNode node) => node is JsonArray array ? array.Count : node is null ? 0 : 1;

            private static JsonNode Slot(JsonNode node, int index) =>
                node is JsonArray array ? index < array.Count ? array[index] : null : index == 0 ? node : null;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void WriteKnownPropertyName(string quotedName, int objectStart)
            {
                if (_output.Length > objectStart + 1)
                {
                    _output.Append(',');
                }

                _output.Append(quotedName);
            }

            private void WriteString(string value)
            {
                ReadOnlySpan<char> span = value.AsSpan();
                int firstSpecial = span.IndexOfAnyExcept(SafeAsciiJsonChars);
                if (firstSpecial < 0)
                {
                    _output.Append('"');
                    _output.Append(span);
                    _output.Append('"');
                    return;
                }

                _output.Append('"');
                int runStart = 0;
                for (int i = firstSpecial; i < span.Length; i++)
                {
                    char character = span[i];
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
                            _output.Append(span.Slice(runStart, i - runStart));
                        }

                        _output.Append(escape);
                        runStart = i + 1;
                    }
                    else if (character is < '\u0020' or '\u0085' or '\u2028' or '\u2029')
                    {
                        if (i > runStart)
                        {
                            _output.Append(span.Slice(runStart, i - runStart));
                        }

                        _output.Append("\\u");
                        _output.Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                        runStart = i + 1;
                    }
                    else if (char.IsSurrogate(character))
                    {
                        if (i + 1 == span.Length || !char.IsSurrogatePair(character, span[i + 1]))
                        {
                            throw new FormatException("Cannot write an unpaired UTF-16 surrogate to JSON.");
                        }

                        i++;
                    }
                }

                if (runStart < span.Length)
                {
                    _output.Append(span.Slice(runStart));
                }

                _output.Append('"');
            }

            private readonly record struct PrimitiveSlot(JsonNode Value, bool IsString, string StringLiteral, int SlotIndex, int MetadataStart, int MetadataLength);

            private readonly record struct JsonPrimitiveSlot(bool HasValue, JsonElement Value, bool IsString, string StringLiteral, int SlotIndex, int MetadataStart, int MetadataLength);
        }
    }
}
