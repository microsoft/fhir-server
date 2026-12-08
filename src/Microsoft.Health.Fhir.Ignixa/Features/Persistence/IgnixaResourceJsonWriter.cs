// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Ignixa.Features.Persistence
{
    /// <summary>
    /// Writes a FHIR resource <see cref="JsonElement"/> directly to Firely-compatible canonical persistence JSON
    /// using Ignixa's generated <see cref="IFhirSchemaProvider"/> and .NET primitives.
    /// </summary>
    internal static partial class IgnixaResourceJsonWriter
    {
        private static readonly ConditionalWeakTable<IFhirSchemaProvider, ConcurrentDictionary<string, FrozenDictionary<string, ChildBinding>>> ChildCache = new();

        /// <summary>
        /// Validates and serializes a <see cref="JsonElement"/> FHIR resource object directly to canonical
        /// persistence JSON without materializing a <c>JsonNode</c> DOM.
        /// </summary>
        /// <param name="root">The root JSON element of the FHIR resource.</param>
        /// <param name="schema">The active FHIR version schema.</param>
        /// <param name="versionIdOverride">Optional value replacing <c>meta.versionId</c> in the serialized output.</param>
        /// <param name="lastUpdatedOverride">Optional formatted FHIR instant replacing <c>meta.lastUpdated</c> in the serialized output.</param>
        /// <param name="omitVersionId">When <c>true</c>, omits <c>meta.versionId</c> from the serialized output.</param>
        /// <param name="initialCapacity">Optional initial output buffer capacity in characters.</param>
        /// <param name="truncateDateTimeToDate">When <c>true</c>, truncates time components on <c>date</c> primitives to match Firely's parser.</param>
        /// <returns>The canonical JSON string.</returns>
        internal static string Write(
            JsonElement root,
            IFhirSchemaProvider schema,
            string versionIdOverride = null,
            string lastUpdatedOverride = null,
            bool omitVersionId = false,
            int initialCapacity = 0,
            bool truncateDateTimeToDate = true)
        {
            return Write(root, schema, out _, versionIdOverride, lastUpdatedOverride, omitVersionId, initialCapacity, truncateDateTimeToDate);
        }

        /// <summary>
        /// Validates and serializes a <see cref="JsonElement"/> FHIR resource object directly to canonical
        /// persistence JSON and reports whether normalization changed the tree relative to the raw input.
        /// </summary>
        /// <param name="root">The root JSON element of the FHIR resource.</param>
        /// <param name="schema">The active FHIR version schema.</param>
        /// <param name="normalizedDivergedFromInput">
        /// <c>true</c> when canonicalization omitted empty/blank elements, trimmed string whitespace,
        /// truncated a <c>date</c>, deduplicated duplicate JSON keys, normalized a number or instant,
        /// stripped soft-deleted extensions, or reshaped a permissive collection/singleton.
        /// </param>
        /// <param name="versionIdOverride">Optional value replacing <c>meta.versionId</c> in the serialized output.</param>
        /// <param name="lastUpdatedOverride">Optional formatted FHIR instant replacing <c>meta.lastUpdated</c> in the serialized output.</param>
        /// <param name="omitVersionId">When <c>true</c>, omits <c>meta.versionId</c> from the serialized output.</param>
        /// <param name="initialCapacity">Optional initial output buffer capacity in characters.</param>
        /// <param name="truncateDateTimeToDate">When <c>true</c>, truncates time components on <c>date</c> primitives to match Firely's parser.</param>
        /// <param name="rejectConditionalReferences">When <c>true</c>, throws <see cref="NotSupportedException"/> if any top-level or nested non-contained <c>Reference.reference</c> contains <c>'?'</c>.</param>
        /// <param name="stripSoftDeleteExtensions">When <c>true</c>, omits root <c>meta.extension</c> entries matching <see cref="KnownFhirPaths.AzureSoftDeletedExtensionUrl"/>.</param>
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

            var writer = new Writer(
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
        /// Validates a raw <c>Extension</c> <see cref="JsonElement"/> object against the active schema using the same
        /// rules as full resource serialization without materializing a <c>JsonNode</c> DOM.
        /// </summary>
        internal static void ValidateExtension(JsonElement extension, IFhirSchemaProvider schema, string pathPrefix)
        {
            IType extensionType = schema.GetTypeDefinition("Extension")
                ?? throw new InvalidOperationException("The active FHIR schema does not define 'Extension'.");
            var writer = new Writer(schema, versionIdOverride: null, lastUpdatedOverride: null, omitVersionId: false, initialCapacity: 128, truncateDateTimeToDate: true, rejectConditionalReferences: false, stripSoftDeleteExtensions: false);
            writer.ValidateComplexJsonElement(extension, extensionType, pathPrefix);
        }

        internal static bool HasSoftDeleteUrl(JsonElement extension)
        {
            return extension.ValueKind == JsonValueKind.Object
                && extension.TryGetProperty("url", out JsonElement urlElement)
                && urlElement.ValueKind == JsonValueKind.String
                && urlElement.GetString().AsSpan().Trim().Equals(KnownFhirPaths.AzureSoftDeletedExtensionUrl, StringComparison.Ordinal);
        }

        private static FrozenDictionary<string, ChildBinding> BuildChildMap(IFhirSchemaProvider schema, IType parent)
        {
            var map = new Dictionary<string, ChildBinding>(StringComparer.Ordinal);
            int bitIndex = 0;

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
                        if (map.TryAdd(
                            concreteName,
                            new ChildBinding(
                                metadata,
                                target,
                                isPrimitive,
                                isPrimitive ? "_" + concreteName : null,
                                "\"" + concreteName + "\":",
                                isPrimitive ? "\"_" + concreteName + "\":" : null,
                                bitIndex)))
                        {
                            bitIndex++;
                        }
                    }
                }
                else
                {
                    IType target = ResolveNonChoiceTarget(schema, parent, childName, metadata);
                    if (target is not null)
                    {
                        bool isPrimitive = IsPrimitive(target);
                        if (map.TryAdd(
                            childName,
                            new ChildBinding(
                                metadata,
                                target,
                                isPrimitive,
                                isPrimitive ? "_" + childName : null,
                                "\"" + childName + "\":",
                                isPrimitive ? "\"_" + childName + "\":" : null,
                                bitIndex)))
                        {
                            bitIndex++;
                        }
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

        private readonly record struct ChildBinding(
            ITypeExtended Definition,
            IType Type,
            bool IsPrimitive,
            string CompanionName,
            string QuotedName,
            string QuotedCompanionName,
            int BitIndex);

        private readonly record struct PathFrame(string Segment, int Index);
    }
}
