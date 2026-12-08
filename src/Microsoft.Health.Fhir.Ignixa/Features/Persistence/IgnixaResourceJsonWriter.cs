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
using Ignixa.Specification.Generated;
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
        private static readonly ConditionalWeakTable<IFhirSchemaProvider, ConcurrentDictionary<string, FrozenSet<string>>> RequiredCodeSetCache = new();

        // Firely defines these enums in its shared cross-version Hl7.Fhir.Base assembly as the union of
        // STU3/R4/R4B/R5 literals, so older Firely parsers accept newer-version codes on these ValueSets.
        private static readonly FrozenSet<string> FirelySharedEnumValueSets = FrozenSet.ToFrozenSet(
            [
                "http://hl7.org/fhir/ValueSet/bundle-type",
                "http://hl7.org/fhir/ValueSet/filter-operator",
                "http://hl7.org/fhir/ValueSet/http-verb",
                "http://hl7.org/fhir/ValueSet/identifier-use",
                "http://hl7.org/fhir/ValueSet/issue-severity",
                "http://hl7.org/fhir/ValueSet/issue-type",
                "http://hl7.org/fhir/ValueSet/quantity-comparator",
            ],
            StringComparer.Ordinal);

        // Firely shares these enums across R4/R4B/R5 while STU3 uses version-specific enums.
        private static readonly FrozenSet<string> FirelyR4SharedEnumValueSets = FrozenSet.ToFrozenSet(
            [
                "http://hl7.org/fhir/ValueSet/discriminator-type",
                "http://hl7.org/fhir/ValueSet/FHIR-version",
                "http://hl7.org/fhir/ValueSet/related-artifact-type",
            ],
            StringComparer.Ordinal);

        private static readonly Lazy<IValueSetProvider[]> CrossVersionValueSetProviders = new(
            static () => [new R4BValueSetProvider(), new R5ValueSetProvider()]);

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
                && GetStringAllowingLoneSurrogates(urlElement).AsSpan().Trim().Equals(KnownFhirPaths.AzureSoftDeletedExtensionUrl, StringComparison.Ordinal);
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
                                bitIndex,
                                AllowedCodes: null)))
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
                        FrozenSet<string> allowedCodes = GetRequiredAllowedCodes(schema, parent, childName, target, metadata);
                        if (map.TryAdd(
                            childName,
                            new ChildBinding(
                                metadata,
                                target,
                                isPrimitive,
                                isPrimitive ? "_" + childName : null,
                                "\"" + childName + "\":",
                                isPrimitive ? "\"_" + childName + "\":" : null,
                                bitIndex,
                                allowedCodes)))
                        {
                            bitIndex++;
                        }
                    }
                }
            }

            return map.ToFrozenDictionary(StringComparer.Ordinal);
        }

        private static FrozenSet<string> GetRequiredAllowedCodes(IFhirSchemaProvider schema, IType parent, string childName, IType target, ITypeExtended metadata)
        {
            if (!string.Equals(target.Info.Name, "code", StringComparison.Ordinal)
                || metadata.Binding is not { ValueSet: { Length: > 0 } valueSetUrl } binding
                || !string.Equals(binding.Strength, "required", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // Firely models these two elements as plain Code / FhirString rather than Code<TEnum>,
            // so Firely accepts any string value rather than enforcing the ValueSet binding.
            if ((string.Equals(parent.Info.Name, "CapabilityStatement.rest.Resource", StringComparison.Ordinal)
                    && string.Equals(childName, "type", StringComparison.Ordinal)
                    && schema.Version != FhirVersion.Stu3)
                || (string.Equals(parent.Info.Name, "Bundle.Link", StringComparison.Ordinal)
                    && string.Equals(childName, "relation", StringComparison.Ordinal)))
            {
                return null;
            }

            IValueSetProvider valueSetProvider = schema.ValueSetProvider;
            if (valueSetProvider is null)
            {
                return null;
            }

            ConcurrentDictionary<string, FrozenSet<string>> cache = RequiredCodeSetCache.GetOrCreateValue(schema);
            return cache.GetOrAdd(
                valueSetUrl,
                static (url, state) =>
                {
                    (IFhirSchemaProvider activeSchema, IValueSetProvider provider) = state;
                    int pipeIndex = url.IndexOf('|', StringComparison.Ordinal);
                    string baseUrl = pipeIndex > 0 ? url[..pipeIndex] : url;
                    string lookupUrl = provider.IsKnownValueSet(url)
                        ? url
                        : (provider.IsKnownValueSet(baseUrl) ? baseUrl : null);

                    if (lookupUrl is null)
                    {
                        return null;
                    }

                    IReadOnlyList<FhirCode> codes = provider.GetCodes(lookupUrl);
                    if (codes is null || codes.Count == 0)
                    {
                        return null;
                    }

                    var set = new HashSet<string>(codes.Count, StringComparer.Ordinal);
                    for (int i = 0; i < codes.Count; i++)
                    {
                        string code = codes[i].Code;
                        if (!string.IsNullOrEmpty(code))
                        {
                            set.Add(code);
                        }
                    }

                    if ((activeSchema.Version != FhirVersion.R5 && FirelySharedEnumValueSets.Contains(baseUrl))
                        || (activeSchema.Version is FhirVersion.R4 or FhirVersion.R4B && FirelyR4SharedEnumValueSets.Contains(baseUrl)))
                    {
                        foreach (IValueSetProvider extraProvider in CrossVersionValueSetProviders.Value)
                        {
                            if (extraProvider.IsKnownValueSet(baseUrl))
                            {
                                IReadOnlyList<FhirCode> extraCodes = extraProvider.GetCodes(baseUrl);
                                for (int i = 0; i < extraCodes.Count; i++)
                                {
                                    string code = extraCodes[i].Code;
                                    if (!string.IsNullOrEmpty(code))
                                    {
                                        set.Add(code);
                                    }
                                }
                            }
                        }
                    }
                    else if (activeSchema.Version is FhirVersion.Stu3 or FhirVersion.R4
                        && string.Equals(baseUrl, "http://hl7.org/fhir/ValueSet/item-type", StringComparison.Ordinal))
                    {
                        // Firely's QuestionnaireItemType includes "question" across STU3/R4/R4B/R5 (without R5's "coding").
                        set.Add("question");
                    }

                    return set.Count > 0 ? set.ToFrozenSet(StringComparer.Ordinal) : null;
                },
                (schema, valueSetProvider));
        }

        internal static FrozenSet<string> GetAllowedCodes(IFhirSchemaProvider schema, IType parent, string childName)
        {
            ConcurrentDictionary<string, FrozenDictionary<string, ChildBinding>> schemaCache = ChildCache.GetOrCreateValue(schema);
            FrozenDictionary<string, ChildBinding> children = schemaCache.GetOrAdd(
                parent.Info.Name,
                static (_, state) => BuildChildMap(state.schema, state.parent),
                (schema, parent));
            return children.TryGetValue(childName, out ChildBinding binding) ? binding.AllowedCodes : null;
        }

        internal static bool TryUnwrapSingletonObjectArray(JsonElement array, out JsonElement singleObject)
        {
            singleObject = default;
            bool found = false;
            foreach (JsonElement item in array.EnumerateArray())
            {
                if (IsEffectivelyEmpty(item))
                {
                    continue;
                }

                if (found || item.ValueKind != JsonValueKind.Object)
                {
                    singleObject = default;
                    return false;
                }

                singleObject = item;
                found = true;
            }

            return true;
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
            int BitIndex,
            FrozenSet<string> AllowedCodes);

        private readonly record struct PathFrame(string Segment, int Index);
    }
}
