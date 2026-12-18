// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using EnsureThat;
using Ignixa.Abstractions;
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

        // Match Newtonsoft.Json's permissive JSON reader used by Firely's FhirJsonParser.
        private static readonly JsonDocumentOptions PermissiveJsonDocumentOptions = new()
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        };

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
            JsonDocument inputDoc = ParseJsonDocument(rawResource);
            string resourceType;
            string resourceId;
            bool lastUpdatedIsNull;
            DateTimeOffset truncatedLastUpdated;
            string versionId;
            bool keepVersion;
            bool isDeleted;
            RawResource raw;
            IReadOnlyCollection<SearchIndexEntry> searchIndices;

            try
            {
                JsonElement root = inputDoc.RootElement;

                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw new FormatException("Expected a FHIR resource JSON object.");
                }

                if (!root.TryGetProperty("resourceType", out JsonElement resourceTypeElement)
                    || resourceTypeElement.ValueKind != JsonValueKind.String)
                {
                    throw new FormatException($"Unknown or missing FHIR resourceType '{(resourceTypeElement.ValueKind == JsonValueKind.Undefined ? string.Empty : resourceTypeElement.ToString())}'.");
                }

                resourceType = IgnixaResourceJsonWriter.GetStringAllowingLoneSurrogates(resourceTypeElement);
                if (!_schemaContext.IsConcreteResourceType(resourceType))
                {
                    throw new FormatException($"Unknown or missing FHIR resourceType '{resourceType}'.");
                }

                resourceId = ReadAndValidateRawId(root, resourceType);
                ImportResourceIdValidator.Validate(resourceId, _resourceIdPolicy);

                (DateTimeOffset? parsedLastUpdated, string rawVersionId) = ReadAndValidateRawMeta(root, resourceType);

                lastUpdatedIsNull = importMode == ImportMode.InitialLoad || parsedLastUpdated == null;
                DateTimeOffset lastUpdated = lastUpdatedIsNull ? Clock.UtcNow : parsedLastUpdated.Value;
                truncatedLastUpdated = new DateTimeOffset(lastUpdated.DateTime.TruncateToMillisecond(), lastUpdated.Offset);
                if (!lastUpdatedIsNull && truncatedLastUpdated > Clock.UtcNow.AddSeconds(10)) // 10 sec is the max for the computers in the domain
                {
                    throw new NotSupportedException("LastUpdated in the resource cannot be in the future.");
                }

                keepVersion = true;
                versionId = rawVersionId;
                if (lastUpdatedIsNull || string.IsNullOrEmpty(rawVersionId) || !int.TryParse(rawVersionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                {
                    versionId = "1";
                    keepVersion = false;
                }

                isDeleted = IsSoftDeleted(root, resourceType, _schemaContext.Schema);
                string lastUpdatedString = ImportInstant.Format(truncatedLastUpdated);

                string serializedJson = IgnixaResourceJsonWriter.Write(
                    root,
                    _schemaContext.Schema,
                    out bool normalizedDivergedFromInput,
                    versionIdOverride: keepVersion ? null : versionId,
                    lastUpdatedOverride: lastUpdatedString,
                    initialCapacity: rawResource.Length + 64,
                    rejectConditionalReferences: importMode == ImportMode.InitialLoad,
                    stripSoftDeleteExtensions: isDeleted);

                raw = new RawResource(serializedJson, FhirResourceFormat.Json, isMetaSet: true);

                // When canonicalization dropped blank/empty nodes, trimmed strings, normalized dates/numbers/duplicate keys,
                // or stripped soft-delete extensions, index the canonical JSON so search indices always match
                // the stored resource representation. Dispose inputDoc first so both documents are not pinned simultaneously.
                if (normalizedDivergedFromInput)
                {
                    inputDoc.Dispose();
                    inputDoc = null;

                    using JsonDocument canonicalDoc = ParseJsonDocument(serializedJson);
                    searchIndices = _searchIndexer.Extract(
                        canonicalDoc.RootElement,
                        resourceType,
                        truncatedLastUpdated,
                        versionId);
                }
                else
                {
                    searchIndices = _searchIndexer.Extract(
                        root,
                        resourceType,
                        truncatedLastUpdated,
                        versionId);
                }
            }
            finally
            {
                inputDoc?.Dispose();
            }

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

        private static JsonDocument ParseJsonDocument(string rawResource)
        {
            if (rawResource is null)
            {
                throw new FormatException("Failed to parse import resource JSON: input is null.");
            }

            try
            {
                return JsonDocument.Parse(rawResource, PermissiveJsonDocumentOptions);
            }
            catch (JsonException exception)
            {
                throw new FormatException($"Failed to parse import resource JSON: {exception.Message}", exception);
            }
        }

        private static string ReadAndValidateRawId(JsonElement root, string resourceType)
        {
            if (!root.TryGetProperty("id", out JsonElement idElement) || idElement.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (idElement.ValueKind != JsonValueKind.String)
            {
                throw new FormatException($"Invalid id primitive at '{resourceType}.id'.");
            }

            string trimmed = IgnixaResourceJsonWriter.GetStringAllowingLoneSurrogates(idElement).Trim();
            return trimmed.Length > 0 ? trimmed : null;
        }

        private static (DateTimeOffset? LastUpdated, string VersionId) ReadAndValidateRawMeta(JsonElement root, string resourceType)
        {
            if (!root.TryGetProperty("meta", out JsonElement metaElement) || metaElement.ValueKind == JsonValueKind.Null)
            {
                return (null, null);
            }

            if (metaElement.ValueKind == JsonValueKind.Array && IgnixaResourceJsonWriter.TryUnwrapSingletonObjectArray(metaElement, out JsonElement unwrappedMeta))
            {
                if (unwrappedMeta.ValueKind == JsonValueKind.Undefined)
                {
                    return (null, null);
                }

                metaElement = unwrappedMeta;
            }

            if (metaElement.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException($"Expected a Meta object at '{resourceType}.meta'.");
            }

            DateTimeOffset? parsedLastUpdated = null;
            if (metaElement.TryGetProperty("lastUpdated", out JsonElement luElement) && luElement.ValueKind != JsonValueKind.Null)
            {
                if (luElement.ValueKind != JsonValueKind.String)
                {
                    throw new FormatException($"Expected a FHIR instant or a full date at '{resourceType}.meta.lastUpdated'.");
                }

                string trimmedLu = IgnixaResourceJsonWriter.GetStringAllowingLoneSurrogates(luElement).Trim();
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
            if (metaElement.TryGetProperty("versionId", out JsonElement verElement) && verElement.ValueKind != JsonValueKind.Null)
            {
                if (verElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    throw new FormatException($"Invalid id primitive at '{resourceType}.meta.versionId'.");
                }

                string verText = verElement.ValueKind == JsonValueKind.String ? IgnixaResourceJsonWriter.GetStringAllowingLoneSurrogates(verElement) : verElement.GetRawText();
                string trimmedVer = verText.Trim();
                rawVersionId = trimmedVer.Length > 0 ? trimmedVer : null;
            }

            return (parsedLastUpdated, rawVersionId);
        }

        /// <summary>
        /// Checks <c>meta.extension</c> directly on the <see cref="JsonElement"/> for the canonical Azure
        /// soft-deleted extension (<see cref="KnownFhirPaths.AzureSoftDeletedExtensionUrl"/> with a primitive
        /// string <c>value[x]</c> of <c>"soft-deleted"</c>), validating matching extensions against the schema.
        /// Actual stripping occurs during streaming JSON serialization when <c>stripSoftDeleteExtensions</c> is enabled.
        /// </summary>
        private static bool IsSoftDeleted(JsonElement root, string resourceType, IFhirSchemaProvider schema)
        {
            if (!root.TryGetProperty("meta", out JsonElement meta))
            {
                return false;
            }

            if (meta.ValueKind == JsonValueKind.Array && IgnixaResourceJsonWriter.TryUnwrapSingletonObjectArray(meta, out JsonElement unwrappedMeta))
            {
                meta = unwrappedMeta;
            }

            if (meta.ValueKind != JsonValueKind.Object ||
                !meta.TryGetProperty("extension", out JsonElement extensionElement) ||
                extensionElement.ValueKind == JsonValueKind.Null)
            {
                return false;
            }

            string extensionPath = $"{resourceType}.meta.extension";

            if (extensionElement.ValueKind == JsonValueKind.Array)
            {
                bool isDeleted = false;
                int matchingCount = 0;
                foreach (JsonElement item in extensionElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && HasSoftDeleteUrl(item))
                    {
                        IgnixaResourceJsonWriter.ValidateExtension(item, schema, extensionPath);
                        matchingCount++;
                        if (HasCanonicalSoftDeleteValue(item))
                        {
                            isDeleted = true;
                        }
                    }
                }

                if (isDeleted && matchingCount > MaxSoftDeleteExtensionRemovals)
                {
                    throw new FormatException(
                        $"Resource has more than {MaxSoftDeleteExtensionRemovals} extensions matching the soft-deleted URL.");
                }

                return isDeleted;
            }

            if (extensionElement.ValueKind == JsonValueKind.Object && HasSoftDeleteUrl(extensionElement))
            {
                IgnixaResourceJsonWriter.ValidateExtension(extensionElement, schema, extensionPath);
                return HasCanonicalSoftDeleteValue(extensionElement);
            }

            return false;
        }

        private static bool HasSoftDeleteUrl(JsonElement extension)
        {
            return extension.TryGetProperty("url", out JsonElement urlElement) &&
                urlElement.ValueKind == JsonValueKind.String &&
                IgnixaResourceJsonWriter.GetStringAllowingLoneSurrogates(urlElement).AsSpan().Trim().Equals(KnownFhirPaths.AzureSoftDeletedExtensionUrl, StringComparison.Ordinal);
        }

        private static bool HasCanonicalSoftDeleteValue(JsonElement extension)
        {
            foreach (JsonProperty property in extension.EnumerateObject())
            {
                if (property.Name.Length > 5 &&
                    property.Name.StartsWith("value", StringComparison.Ordinal) &&
                    property.Value.ValueKind == JsonValueKind.String &&
                    IgnixaResourceJsonWriter.GetStringAllowingLoneSurrogates(property.Value).AsSpan().Trim().Equals("soft-deleted", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
