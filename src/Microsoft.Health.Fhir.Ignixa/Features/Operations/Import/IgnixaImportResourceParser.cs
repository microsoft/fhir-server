// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnsureThat;
using Ignixa.Abstractions;
using Ignixa.Serialization;
using Ignixa.Serialization.SourceNodes;
using Microsoft.Health.Core.Extensions;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Core.Features.Security;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Compartment;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Ignixa.Features.Persistence;
using Microsoft.Health.Fhir.Ignixa.Features.Search;

namespace Microsoft.Health.Fhir.Ignixa.Features.Operations.Import
{
    /// <summary>
    /// Ignixa implementation of <see cref="IImportResourceParser"/> that parses raw NDJSON
    /// resource content, extracts search and compartment indices natively over <see cref="IElement"/>,
    /// and serializes canonical persistence JSON.
    /// </summary>
    public sealed class IgnixaImportResourceParser : IImportResourceParser
    {
        private const int MaxSoftDeleteExtensionRemovals = 1000;

        private static readonly ConditionalWeakTable<IFhirSchemaProvider, ConcurrentDictionary<string, string[][]>> ReferencePathCache = new();

        private readonly IgnixaSchemaContext _schemaContext;
        private readonly IIgnixaElementSearchIndexer _searchIndexer;
        private readonly ICompartmentIndexer _compartmentIndexer;
        private readonly ISearchParameterDefinitionManager _searchParameterDefinitionManager;
        private readonly RequestContextAccessor<IFhirRequestContext> _fhirRequestContextAccessor;
        private readonly IClaimsExtractor _claimsExtractor;
        private readonly ResourceIdPolicy _resourceIdPolicy;

        /// <summary>
        /// Initializes a new instance of the <see cref="IgnixaImportResourceParser"/> class.
        /// </summary>
        /// <param name="schemaContext">The Ignixa generated schema for the current FHIR version.</param>
        /// <param name="searchIndexer">The native Ignixa element search indexer.</param>
        /// <param name="compartmentIndexer">The compartment indexer.</param>
        /// <param name="searchParameterDefinitionManager">The search parameter definition manager.</param>
        /// <param name="fhirRequestContextAccessor">The FHIR request context accessor.</param>
        /// <param name="claimsExtractor">The claims extractor.</param>
        /// <param name="resourceIdPolicy">The resource id policy.</param>
        public IgnixaImportResourceParser(
            IgnixaSchemaContext schemaContext,
            IIgnixaElementSearchIndexer searchIndexer,
            ICompartmentIndexer compartmentIndexer,
            ISearchParameterDefinitionManager searchParameterDefinitionManager,
            RequestContextAccessor<IFhirRequestContext> fhirRequestContextAccessor,
            IClaimsExtractor claimsExtractor,
            ResourceIdPolicy resourceIdPolicy)
        {
            _schemaContext = EnsureArg.IsNotNull(schemaContext, nameof(schemaContext));
            _searchIndexer = EnsureArg.IsNotNull(searchIndexer, nameof(searchIndexer));
            _compartmentIndexer = EnsureArg.IsNotNull(compartmentIndexer, nameof(compartmentIndexer));
            _searchParameterDefinitionManager = EnsureArg.IsNotNull(searchParameterDefinitionManager, nameof(searchParameterDefinitionManager));
            _fhirRequestContextAccessor = EnsureArg.IsNotNull(fhirRequestContextAccessor, nameof(fhirRequestContextAccessor));
            _claimsExtractor = EnsureArg.IsNotNull(claimsExtractor, nameof(claimsExtractor));
            _resourceIdPolicy = EnsureArg.IsNotNull(resourceIdPolicy, nameof(resourceIdPolicy));
        }

        /// <inheritdoc />
        public ImportResource Parse(long index, long offset, int length, string rawResource, ImportMode importMode)
        {
            ResourceJsonNode resource = ParseResourceJson(rawResource);

            if (resource.ToSourceNavigator().Meta<JsonNode>() is not JsonObject root)
            {
                throw new FormatException("Expected a FHIR resource JSON object.");
            }

            string resourceType = resource.ResourceType;
            if (!_schemaContext.IsConcreteResourceType(resourceType))
            {
                throw new FormatException($"Unknown or missing FHIR resourceType '{resourceType}'.");
            }

            string resourceId = ReadAndValidateRawId(root, resourceType);
            ImportResourceIdValidator.Validate(resourceId, _resourceIdPolicy);
            CheckConditionalReferenceInResource(root, resourceType, importMode);

            // Inspect raw meta before touching resource.Meta, because Ignixa's Meta getter replaces
            // non-object meta nodes and LastUpdatedOffset returns null for unparseable timestamps.
            (DateTimeOffset? parsedLastUpdated, string rawVersionId, bool versionIdNeedsRewrite) = ReadAndValidateRawMeta(root, resourceType);

            bool lastUpdatedIsNull = importMode == ImportMode.InitialLoad || parsedLastUpdated == null;
            DateTimeOffset lastUpdated = lastUpdatedIsNull ? Clock.UtcNow : parsedLastUpdated.Value;
            DateTimeOffset truncatedLastUpdated = new DateTimeOffset(lastUpdated.DateTime.TruncateToMillisecond(), lastUpdated.Offset);
            resource.Meta.LastUpdatedOffset = truncatedLastUpdated;
            if (!lastUpdatedIsNull && lastUpdated > Clock.UtcNow.AddSeconds(10)) // 10 sec is the max for the computers in the domain
            {
                throw new NotSupportedException("LastUpdated in the resource cannot be in the future.");
            }

            bool keepVersion = true;
            string versionId = rawVersionId;
            if (lastUpdatedIsNull || string.IsNullOrEmpty(rawVersionId) || !int.TryParse(rawVersionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                versionId = "1";
                resource.Meta.VersionId = versionId;
                keepVersion = false;
            }
            else if (versionIdNeedsRewrite)
            {
                resource.Meta.VersionId = rawVersionId;
            }

            bool isDeleted = IsSoftDeletedAndStrip(root, resourceType, _schemaContext.Schema);

            string serializedJson = IgnixaResourceJsonWriter.Write(
                resource,
                _schemaContext.Schema,
                out bool normalizedDivergedFromInput,
                initialCapacity: rawResource.Length + 64);

            var raw = new RawResource(serializedJson, FhirResourceFormat.Json, isMetaSet: true);

            // When canonicalization dropped blank/empty nodes, trimmed strings, or normalized dates/collections,
            // index the canonical JSON so search indices always match the stored resource representation.
            ResourceJsonNode indexableResource = normalizedDivergedFromInput ? ParseResourceJson(serializedJson) : resource;
            IElement element = indexableResource.ToElement(_schemaContext.Schema);
            IReadOnlyCollection<SearchIndexEntry> searchIndices = _searchIndexer.Extract(element);

            if (isDeleted)
            {
                searchIndices = ResourceWrapperFactory.FilterDeletedResourceSearchIndices(searchIndices);
            }

            string searchParamHash = _searchParameterDefinitionManager.GetSearchParameterHashForResourceType(resourceType);
            ResourceWrapperFactory.ExtractMinAndMaxValues(searchIndices);

            IFhirRequestContext fhirRequestContext = _fhirRequestContextAccessor.RequestContext;
            if (!isDeleted && fhirRequestContext.ExecutingBatchOrTransaction)
            {
                fhirRequestContext.Properties[ResourceWrapperFactory.SearchIndexValuesPropertyName] = searchIndices.Count;
            }

            ResourceWrapperFactory.AddLongReferenceIdIssues(fhirRequestContext, searchIndices);

            var resourceWrapper = new ResourceWrapper(
                resourceId,
                versionId,
                resourceType,
                raw,
                new ResourceRequest(fhirRequestContext.Method, fhirRequestContext.Uri),
                truncatedLastUpdated,
                isDeleted,
                searchIndices,
                _compartmentIndexer.Extract(resourceType, searchIndices),
                _claimsExtractor.Extract(),
                searchParamHash);

            return new ImportResource(index, offset, length, !lastUpdatedIsNull, keepVersion, isDeleted, resourceWrapper);
        }

        private static ResourceJsonNode ParseResourceJson(string rawResource)
        {
            try
            {
                return JsonSourceNodeFactory.Parse<ResourceJsonNode>(rawResource);
            }
            catch (JsonException exception)
            {
                throw new FormatException($"Failed to parse import resource JSON: {exception.Message}", exception);
            }
        }

        private static string ReadAndValidateRawId(JsonObject root, string resourceType)
        {
            if (!root.TryGetPropertyValue("id", out JsonNode idNode) || idNode is null)
            {
                return null;
            }

            if (idNode is not JsonValue idValue || !idValue.TryGetValue<string>(out string rawId))
            {
                throw new FormatException($"Invalid id primitive at '{resourceType}.id'.");
            }

            string trimmed = rawId.Trim();
            return trimmed.Length > 0 ? trimmed : null;
        }

        private static (DateTimeOffset? LastUpdated, string VersionId, bool VersionIdNeedsRewrite) ReadAndValidateRawMeta(JsonObject root, string resourceType)
        {
            if (!root.TryGetPropertyValue("meta", out JsonNode metaNode) || metaNode is null)
            {
                return (null, null, false);
            }

            if (metaNode is not JsonObject metaObj)
            {
                throw new FormatException($"Expected a Meta object at '{resourceType}.meta'.");
            }

            DateTimeOffset? parsedLastUpdated = null;
            if (metaObj.TryGetPropertyValue("lastUpdated", out JsonNode luNode))
            {
                if (luNode is null || luNode is not JsonValue luVal || !luVal.TryGetValue<string>(out string luText))
                {
                    throw new FormatException($"Expected a FHIR instant or a full date at '{resourceType}.meta.lastUpdated'.");
                }

                string trimmedLu = luText.Trim();
                if (trimmedLu.Length > 0)
                {
                    if (!IgnixaResourceJsonWriter.TryParseInstant(trimmedLu, out DateTimeOffset offset))
                    {
                        throw new FormatException($"Expected a FHIR instant or a full date at '{resourceType}.meta.lastUpdated'.");
                    }

                    parsedLastUpdated = offset;
                }
            }

            string rawVersionId = null;
            bool versionIdNeedsRewrite = false;
            if (metaObj.TryGetPropertyValue("versionId", out JsonNode verNode) && verNode is not null)
            {
                if (verNode is not JsonValue verVal)
                {
                    throw new FormatException($"Invalid id primitive at '{resourceType}.meta.versionId'.");
                }

                bool isString = verVal.TryGetValue<string>(out string verStr);
                string verText = isString ? verStr : verVal.ToJsonString();
                string trimmedVer = verText.Trim();
                rawVersionId = trimmedVer.Length > 0 ? trimmedVer : null;
                versionIdNeedsRewrite = !isString || !string.Equals(verStr, trimmedVer, StringComparison.Ordinal);
            }

            return (parsedLastUpdated, rawVersionId, versionIdNeedsRewrite);
        }

        /// <summary>
        /// Rejects conditional references (a "reference" value containing '?') found in any direct or
        /// nested Reference-typed element declared by the schema for <paramref name="resourceType"/>.
        /// </summary>
        private void CheckConditionalReferenceInResource(JsonObject root, string resourceType, ImportMode importMode)
        {
            if (importMode == ImportMode.IncrementalLoad)
            {
                return;
            }

            string[][] referencePaths = GetReferencePaths(_schemaContext.Schema, resourceType);
            for (int i = 0; i < referencePaths.Length; i++)
            {
                CheckReferencePathSegment(root, referencePaths[i], 0);
            }
        }

        private static string[][] GetReferencePaths(IFhirSchemaProvider schema, string resourceType)
        {
            ConcurrentDictionary<string, string[][]> schemaCache = ReferencePathCache.GetOrCreateValue(schema);
            return schemaCache.GetOrAdd(
                resourceType,
                static (typeName, s) =>
                {
                    var paths = new List<string[]>();
                    var seen = new HashSet<string>(StringComparer.Ordinal);

                    foreach (ReferenceFieldMetadata field in s.ReferenceMetadataProvider.GetMetadata(typeName))
                    {
                        string path = field.ElementPath.EndsWith("[x]", StringComparison.Ordinal)
                            ? string.Concat(field.ElementPath.AsSpan(0, field.ElementPath.Length - 3), "Reference")
                            : field.ElementPath;

                        if (seen.Add(path))
                        {
                            paths.Add(path.Split('.'));
                        }
                    }

                    IType rootType = s.GetTypeDefinition(typeName);
                    if (rootType is not null)
                    {
                        var prefix = new List<string>(4);
                        var activeTypes = new HashSet<string>(StringComparer.Ordinal);
                        CollectBackboneReferencePaths(s, rootType, prefix, activeTypes, seen, paths);
                    }

                    return paths.ToArray();
                },
                schema);
        }

        private static void CollectBackboneReferencePaths(
            IFhirSchemaProvider schema,
            IType parent,
            List<string> prefix,
            HashSet<string> activeTypes,
            HashSet<string> seenPaths,
            List<string[]> results)
        {
            if (!activeTypes.Add(parent.Info.Name))
            {
                return;
            }

            try
            {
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
                            if (string.Equals(candidate.Code, "Reference", StringComparison.Ordinal))
                            {
                                prefix.Add(childName + "Reference");
                                AddReferencePath(prefix, seenPaths, results);
                                prefix.RemoveAt(prefix.Count - 1);
                                break;
                            }
                        }

                        continue;
                    }

                    string defaultType = metadata.DefaultTypeName;
                    if (string.Equals(defaultType, "Reference", StringComparison.Ordinal))
                    {
                        prefix.Add(childName);
                        AddReferencePath(prefix, seenPaths, results);
                        prefix.RemoveAt(prefix.Count - 1);
                        continue;
                    }

                    // Recurse into BackboneElement / BackboneType / ContentReference sub-structures on this
                    // resource, intentionally stopping at embedded Resource / DomainResource containers (such
                    // as `contained` and `Bundle.entry.resource`).
                    IType backbone = null;
                    if (metadata.ContentReference is { Length: > 0 } contentRef)
                    {
                        backbone = schema.GetTypeDefinition(contentRef.TrimStart('#'));
                    }
                    else if (defaultType is "BackboneElement" or "BackboneType" or "Element")
                    {
                        backbone = schema.GetTypeDefinition($"{parent.Info.Name}.{childName}");
                    }

                    if (backbone is not null && !backbone.Info.IsResource && backbone.Info.Name is not ("Resource" or "DomainResource"))
                    {
                        prefix.Add(childName);
                        CollectBackboneReferencePaths(schema, backbone, prefix, activeTypes, seenPaths, results);
                        prefix.RemoveAt(prefix.Count - 1);
                    }
                }
            }
            finally
            {
                activeTypes.Remove(parent.Info.Name);
            }
        }

        private static void AddReferencePath(List<string> segments, HashSet<string> seenPaths, List<string[]> results)
        {
            string key = string.Join('.', segments);
            if (seenPaths.Add(key))
            {
                results.Add(segments.ToArray());
            }
        }

        private static void CheckReferencePathSegment(JsonNode current, string[] segments, int segmentIndex)
        {
            if (current is null)
            {
                return;
            }

            if (current is JsonArray array)
            {
                for (int i = 0; i < array.Count; i++)
                {
                    CheckReferencePathSegment(array[i], segments, segmentIndex);
                }

                return;
            }

            if (segmentIndex == segments.Length)
            {
                ThrowIfConditionalReference(current);
                return;
            }

            if (current is JsonObject obj &&
                obj.TryGetPropertyValue(segments[segmentIndex], out JsonNode child) &&
                child is not null)
            {
                CheckReferencePathSegment(child, segments, segmentIndex + 1);
            }
        }

        /// <summary>
        /// Validates that a schema-typed Reference object does not contain a conditional reference ('?').
        /// A missing "reference" property (identifier-only or display-only reference) is skipped, while
        /// a non-object Reference node or non-string "reference" scalar throws <see cref="FormatException"/>.
        /// </summary>
        private static void ThrowIfConditionalReference(JsonNode referenceNode)
        {
            if (referenceNode is null)
            {
                return;
            }

            JsonObject referenceObject = referenceNode as JsonObject
                ?? throw new FormatException($"Expected a Reference object but found {referenceNode.GetValueKind()}.");

            if (!referenceObject.TryGetPropertyValue("reference", out JsonNode refNode) || refNode is null)
            {
                return;
            }

            if (refNode is not JsonValue refVal || !refVal.TryGetValue<string>(out string reference))
            {
                throw new FormatException("Expected a string 'reference' value on Reference object.");
            }

            if (!string.IsNullOrWhiteSpace(reference) && reference.Contains('?', StringComparison.Ordinal))
            {
                throw new NotSupportedException($"Conditional reference is not supported for $import in {ImportMode.InitialLoad}.");
            }
        }

        /// <summary>
        /// Checks <c>meta.extension</c> directly in the JSON tree for the canonical Azure soft-deleted
        /// extension (<see cref="KnownFhirPaths.AzureSoftDeletedExtensionUrl"/> with a primitive string
        /// <c>value[x]</c> of <c>"soft-deleted"</c>), validating matching extensions against the schema
        /// before removing them in a single pass.
        /// </summary>
        private static bool IsSoftDeletedAndStrip(JsonObject root, string resourceType, IFhirSchemaProvider schema)
        {
            if (root["meta"] is not JsonObject meta ||
                !meta.TryGetPropertyValue("extension", out JsonNode extensionNode) ||
                extensionNode is null)
            {
                return false;
            }

            string extensionPath = $"{resourceType}.meta.extension";

            if (extensionNode is JsonArray array)
            {
                bool isDeleted = false;
                for (int i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonObject ext && HasSoftDeleteUrl(ext))
                    {
                        IgnixaResourceJsonWriter.ValidateExtension(ext, schema, extensionPath);
                        if (HasCanonicalSoftDeleteValue(ext))
                        {
                            isDeleted = true;
                        }
                    }
                }

                if (!isDeleted)
                {
                    return false;
                }

                int removed = 0;
                for (int i = array.Count - 1; i >= 0; i--)
                {
                    if (array[i] is JsonObject ext && HasSoftDeleteUrl(ext))
                    {
                        if (++removed > MaxSoftDeleteExtensionRemovals)
                        {
                            throw new FormatException(
                                $"Resource has more than {MaxSoftDeleteExtensionRemovals} extensions matching the soft-deleted URL.");
                        }

                        array.RemoveAt(i);
                    }
                }

                if (array.Count == 0)
                {
                    meta.Remove("extension");
                }

                return true;
            }

            if (extensionNode is JsonObject singleExtension && HasSoftDeleteUrl(singleExtension))
            {
                IgnixaResourceJsonWriter.ValidateExtension(singleExtension, schema, extensionPath);
                if (HasCanonicalSoftDeleteValue(singleExtension))
                {
                    meta.Remove("extension");
                    return true;
                }
            }

            return false;
        }

        private static bool HasSoftDeleteUrl(JsonObject extension)
        {
            return extension.TryGetPropertyValue("url", out JsonNode urlNode) &&
                urlNode is JsonValue urlValue &&
                urlValue.TryGetValue<string>(out string url) &&
                url.AsSpan().Trim().Equals(KnownFhirPaths.AzureSoftDeletedExtensionUrl, StringComparison.Ordinal);
        }

        private static bool HasCanonicalSoftDeleteValue(JsonObject extension)
        {
            foreach (KeyValuePair<string, JsonNode> property in extension)
            {
                if (property.Key.Length > 5 &&
                    property.Key.StartsWith("value", StringComparison.Ordinal) &&
                    property.Value is JsonValue val &&
                    val.TryGetValue<string>(out string str) &&
                    str.AsSpan().Trim().Equals("soft-deleted", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
