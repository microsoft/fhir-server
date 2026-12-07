// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnsureThat;
using Ignixa.Abstractions;
using Ignixa.Serialization;
using Ignixa.Serialization.Models;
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
    /// Zero-Firely Ignixa implementation of <see cref="IImportResourceParser"/> that parses raw NDJSON
    /// resource content, extracts search and compartment indices natively over <see cref="IElement"/>,
    /// and serializes canonical persistence JSON without invoking Firely SDK or Newtonsoft.Json.
    /// </summary>
    public sealed class IgnixaImportResourceParser : IImportResourceParser
    {
        private const int MaxSoftDeleteExtensionRemovals = 1000;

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

            if (string.IsNullOrEmpty(resource.ResourceType) ||
                _schemaContext.Schema.GetTypeDefinition(resource.ResourceType) is null)
            {
                throw new FormatException($"Unknown or missing FHIR resourceType '{resource.ResourceType}'.");
            }

            ImportResourceIdValidator.Validate(resource.Id, _resourceIdPolicy);
            CheckConditionalReferenceInResource(resource, importMode);

            var lastUpdatedIsNull = importMode == ImportMode.InitialLoad || resource.Meta.LastUpdatedOffset == null;
            var lastUpdated = lastUpdatedIsNull ? Clock.UtcNow : resource.Meta.LastUpdatedOffset.Value;
            var truncatedLastUpdated = new DateTimeOffset(lastUpdated.DateTime.TruncateToMillisecond(), lastUpdated.Offset);
            resource.Meta.LastUpdatedOffset = truncatedLastUpdated;
            if (!lastUpdatedIsNull && truncatedLastUpdated > Clock.UtcNow.AddSeconds(10)) // 10 sec is the max for the computers in the domain
            {
                throw new NotSupportedException("LastUpdated in the resource cannot be in the future.");
            }

            var keepVersion = true;
            if (lastUpdatedIsNull || string.IsNullOrEmpty(resource.Meta.VersionId) || !int.TryParse(resource.Meta.VersionId, out var _))
            {
                resource.Meta.VersionId = "1";
                keepVersion = false;
            }

            var isDeleted = IsSoftDeletedAndStrip(resource);

            string serializedJson = IgnixaResourceJsonWriter.Write(
                resource,
                _schemaContext.Schema,
                initialCapacity: rawResource.Length + 64);

            var raw = new RawResource(serializedJson, FhirResourceFormat.Json, isMetaSet: true);

            IElement element = resource.ToElement(_schemaContext.Schema);
            IReadOnlyCollection<SearchIndexEntry> searchIndices = _searchIndexer.Extract(element);

            if (isDeleted && searchIndices.Any(x => x.SearchParameter.Code != KnownQueryParameterNames.LastUpdated && x.SearchParameter.Code != KnownQueryParameterNames.Id))
            {
                searchIndices = searchIndices
                    .Where(x => x.SearchParameter.Code == KnownQueryParameterNames.LastUpdated || x.SearchParameter.Code == KnownQueryParameterNames.Id)
                    .ToList();
            }

            string searchParamHash = _searchParameterDefinitionManager.GetSearchParameterHashForResourceType(resource.ResourceType);
            ResourceWrapperFactory.ExtractMinAndMaxValues(searchIndices);

            IFhirRequestContext fhirRequestContext = _fhirRequestContextAccessor.RequestContext;
            if (!isDeleted && fhirRequestContext.ExecutingBatchOrTransaction)
            {
                fhirRequestContext.Properties[ResourceWrapperFactory.SearchIndexValuesPropertyName] = searchIndices.Count;
            }

            ResourceWrapperFactory.AddLongReferenceIdIssues(fhirRequestContext, searchIndices);

            var resourceWrapper = new ResourceWrapper(
                resource.Id,
                resource.Meta.VersionId,
                resource.ResourceType,
                raw,
                new ResourceRequest(fhirRequestContext.Method, fhirRequestContext.Uri),
                truncatedLastUpdated,
                isDeleted,
                searchIndices,
                _compartmentIndexer.Extract(resource.ResourceType, searchIndices),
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

        /// <summary>
        /// Rejects conditional references (a "reference" value containing '?') found in the fields the
        /// generated Ignixa schema declares as Reference-typed for this resource's own type.
        /// </summary>
        /// <remarks>
        /// Scoped to the resource's direct, schema-declared reference fields only — matching
        /// <see cref="Microsoft.Health.Fhir.Core.Features.Search.TypedElementSearchIndexer"/>, which likewise
        /// never indexes into <c>contained</c> resources. Bundle entries are out of scope for $import: the
        /// generated schema has no reference metadata for <c>Bundle</c> itself (each entry is a distinct,
        /// independently-typed resource, not a Reference-typed field of Bundle), and import NDJSON is expected
        /// to contain individual resources rather than transactional Bundles.
        /// </remarks>
        private void CheckConditionalReferenceInResource(ResourceJsonNode resource, ImportMode importMode)
        {
            if (importMode == ImportMode.IncrementalLoad || resource.ToSourceNavigator().Meta<JsonNode>() is not JsonObject root)
            {
                return;
            }

            foreach (ReferenceFieldMetadata field in _schemaContext.Schema.ReferenceMetadataProvider.GetMetadata(resource.ResourceType))
            {
                // Choice-type fields typed as Reference by the schema (e.g. Extension.value[x]) serialize with
                // the concrete type name suffixed in JSON (valueReference), not the schema's "[x]" placeholder.
                var propertyName = field.ElementPath.EndsWith("[x]", StringComparison.Ordinal)
                    ? string.Concat(field.ElementPath.AsSpan(0, field.ElementPath.Length - 3), "Reference")
                    : field.ElementPath;

                if (!root.TryGetPropertyValue(propertyName, out var value) || value is null)
                {
                    continue;
                }

                if (field.IsCollection && value is JsonArray array)
                {
                    foreach (var item in array)
                    {
                        ThrowIfConditionalReference(item);
                    }
                }
                else
                {
                    // Firely's parser is configured with PermissiveParsing (FhirModule.cs) and tolerates a lone
                    // object where a 0..* field expects an array, treating it as a single-element collection.
                    // Match that leniency here (field.IsCollection but value isn't a JsonArray) instead of
                    // rejecting it - ThrowIfConditionalReference still throws below if this value isn't even
                    // a JSON object.
                    ThrowIfConditionalReference(value);
                }
            }
        }

        /// <summary>
        /// Reads the reference field from the raw JSON object. A missing "reference" property (e.g. an
        /// identifier-only or display-only reference, both valid FHIR) is skipped, matching the Firely parser.
        /// A non-string "reference" scalar (e.g. <c>"reference": 123</c>) deliberately throws.
        /// A reference field that is present but isn't a JSON object at all (schema-invalid, e.g. a bare string
        /// or number) also throws here rather than being silently skipped - confirmed empirically that
        /// <c>resource.ToElement(schema)</c> does NOT reject this shape on its own, so this is the only place
        /// that catches it. A null array item (e.g. <c>[null, {...}]</c>) is treated as absent, not malformed.
        /// </summary>
        private static void ThrowIfConditionalReference(JsonNode referenceNode)
        {
            if (referenceNode is null)
            {
                return;
            }

            JsonObject referenceObject = referenceNode as JsonObject
                ?? throw new FormatException($"Expected a Reference object but found {referenceNode.GetValueKind()}.");

            var reference = referenceObject["reference"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(reference) && reference.Contains('?', StringComparison.Ordinal))
            {
                throw new NotSupportedException($"Conditional reference is not supported for $import in {ImportMode.InitialLoad}.");
            }
        }

        /// <summary>
        /// Checks <c>meta.extension</c> directly in the JSON tree for the canonical Azure soft-deleted
        /// extension (<see cref="KnownFhirPaths.AzureSoftDeletedExtensionUrl"/> with a primitive string
        /// <c>value[x]</c> of <c>"soft-deleted"</c>), removing all extensions with that URL in a single
        /// pass when matched.
        /// </summary>
        private static bool IsSoftDeletedAndStrip(ResourceJsonNode resource)
        {
            if (resource.ToSourceNavigator().Meta<JsonNode>() is not JsonObject root ||
                root["meta"] is not JsonObject meta ||
                !meta.TryGetPropertyValue("extension", out JsonNode extensionNode) ||
                extensionNode is null)
            {
                return false;
            }

            if (extensionNode is JsonArray array)
            {
                bool isDeleted = false;
                for (int i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonObject ext && IsCanonicalSoftDeleteExtension(ext))
                    {
                        isDeleted = true;
                        break;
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

            if (extensionNode is JsonObject singleExtension && IsCanonicalSoftDeleteExtension(singleExtension))
            {
                meta.Remove("extension");
                return true;
            }

            return false;
        }

        private static bool HasSoftDeleteUrl(JsonObject extension)
        {
            return extension.TryGetPropertyValue("url", out JsonNode urlNode) &&
                urlNode is JsonValue urlValue &&
                urlValue.TryGetValue<string>(out string url) &&
                string.Equals(url, KnownFhirPaths.AzureSoftDeletedExtensionUrl, StringComparison.Ordinal);
        }

        private static bool IsCanonicalSoftDeleteExtension(JsonObject extension)
        {
            if (!HasSoftDeleteUrl(extension))
            {
                return false;
            }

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
