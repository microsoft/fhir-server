// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnsureThat;
using Ignixa.Abstractions;
using Ignixa.FhirPath.Evaluation;
using Ignixa.Serialization;
using Ignixa.Serialization.Extensions;
using Ignixa.Serialization.Models;
using Ignixa.Serialization.SourceNodes;
using Ignixa.Validation;
using Ignixa.Validation.Abstractions;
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
using Microsoft.Health.Fhir.Ignixa.Features.Search;

namespace Microsoft.Health.Fhir.Ignixa.Features.Operations.Import
{
    /// <summary>
    /// Ignixa implementation of <see cref="IImportResourceParser"/> that parses raw NDJSON
    /// resource content via Ignixa's <see cref="ResourceJsonNode"/>, extracts search and compartment
    /// indices natively over <see cref="IElement"/>, and serializes persistence JSON directly.
    /// </summary>
    public sealed class IgnixaImportResourceParser : IImportResourceParser
    {
        private const int MaxSoftDeleteExtensionRemovals = 1000;

        // Native JSON parsing alone misses structural errors that Firely rejects. Compatibility checks
        // catch those errors without imposing full FHIR validation or overriding ResourceIdPolicy for the root id.
        private static readonly ValidationSettings ImportValidationSettings = new()
        {
            Depth = ValidationDepth.Compatibility,
            SkipTerminologyValidation = true,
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
            ResourceJsonNode resource = ParseResourceJson(rawResource);

            string resourceType = GetResourceType(resource);
            if (!_schemaContext.IsConcreteResourceType(resourceType))
            {
                throw new FormatException($"Unknown or missing FHIR resourceType '{resourceType ?? string.Empty}'.");
            }

            ImportResourceIdValidator.Validate(GetResourceId(resource), _resourceIdPolicy);

            IElement initialElement = resource.ToElement(_schemaContext.Schema);
            ValidateResource(initialElement, resourceType);
            CheckConditionalReferenceInResource(initialElement, importMode);

            // Firely parses the supplied timestamp even on InitialLoad, which replaces it with server time
            // and resets the version to 1. A malformed instant must still fail the import.
            DateTimeOffset? inputLastUpdated = resource.Meta.LastUpdated is string value ? ImportInstant.Parse(value) : null;
            bool lastUpdatedIsNull = importMode == ImportMode.InitialLoad || inputLastUpdated == null;
            DateTimeOffset lastUpdated = lastUpdatedIsNull ? Clock.UtcNow : inputLastUpdated.Value;
            var truncatedLastUpdated = new DateTimeOffset(lastUpdated.DateTime.TruncateToMillisecond(), lastUpdated.Offset);
            if (!lastUpdatedIsNull && truncatedLastUpdated > Clock.UtcNow.AddSeconds(10)) // 10 sec is the max for the computers in the domain
            {
                throw new NotSupportedException("LastUpdated in the resource cannot be in the future.");
            }

            resource.Meta.LastUpdated = ImportInstant.Format(truncatedLastUpdated);
            JsonObject root = ((IMutableJsonNode)resource).MutableNode;
            JsonObject meta = root["meta"].AsObject();
            meta.Remove("_lastUpdated");

            bool keepVersion = true;
            string versionId = resource.Meta.VersionId;
            if (lastUpdatedIsNull || string.IsNullOrEmpty(versionId) || !int.TryParse(versionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                versionId = "1";
                resource.Meta.VersionId = versionId;
                meta.Remove("_versionId");
                keepVersion = false;
            }

            // SqlServerFhirDataStore (GetJsonValue / SyncVersionIdAndLastUpdatedInMeta) updates RawResource.Data
            // using plain substring IndexOf for the first "versionId":" and "lastUpdated":" without parsing JSON.
            // Place versionId and lastUpdated first inside root meta, and move root meta ahead of any nested
            // objects/arrays (e.g. _id, contained, Bundle.entry, meta.extension valueMeta) so SQL never rewrites
            // a nested field instead of root meta.
            if (meta.IndexOf("versionId") != 0 || meta.IndexOf("lastUpdated") != 1)
            {
                meta.Remove("versionId", out JsonNode version);
                meta.Remove("lastUpdated", out JsonNode updated);
                meta.Insert(0, "versionId", version);
                meta.Insert(1, "lastUpdated", updated);
            }

            int metaIndex = root.IndexOf("meta");
            for (int i = 0; i < metaIndex; i++)
            {
                if (root.GetAt(i).Value is JsonObject or JsonArray)
                {
                    root.Remove("meta");
                    root.Insert(i, "meta", meta);
                    break;
                }
            }

            resource.InvalidateCaches();
            IElement element = resource.ToElement(_schemaContext.Schema);
            bool isDeleted = IsSoftDeleted(element);

            if (isDeleted)
            {
                int softDeleteExtensionsRemoved = 0;
                while (SourceNodeExtensions.RemoveExtension(resource.Meta, KnownFhirPaths.AzureSoftDeletedExtensionUrl))
                {
                    if (++softDeleteExtensionsRemoved > MaxSoftDeleteExtensionRemovals)
                    {
                        throw new FormatException(
                            $"Resource has more than {MaxSoftDeleteExtensionRemovals} extensions matching the soft-deleted URL.");
                    }
                }

                resource.InvalidateCaches();
                element = resource.ToElement(_schemaContext.Schema);
            }

            // ImportInstant.Format matches Firely for root meta.lastUpdated. To avoid walking each JSON tree,
            // we keep other instants verbatim from NDJSON. Firely's POCO round-trip changes Z to +00:00
            // and trims trailing fractional zeros. Both forms represent the same FHIR instant.
            string serializedJson = resource.SerializeToString();
            var raw = new RawResource(serializedJson, FhirResourceFormat.Json, isMetaSet: true);

            IReadOnlyCollection<SearchIndexEntry> searchIndices = _searchIndexer.Extract(element);
            if (isDeleted)
            {
                searchIndices = ResourceWrapperFactory.FilterDeletedResourceSearchIndices(searchIndices);
            }

            string searchParamHash = _searchParameterDefinitionManager.GetSearchParameterHashForResourceType(resourceType);
            ResourceWrapperFactory.ExtractMinAndMaxValues(searchIndices);

            IFhirRequestContext fhirRequestContext = _fhirRequestContextAccessor.RequestContext;

            var resourceWrapper = new ResourceWrapper(
                resource.Id,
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

        private static string GetResourceType(ResourceJsonNode resource)
        {
            try
            {
                return resource.ResourceType;
            }
            catch (InvalidOperationException exception)
            {
                throw new FormatException($"Invalid FHIR resourceType: {exception.Message}", exception);
            }
        }

        private static string GetResourceId(ResourceJsonNode resource)
        {
            try
            {
                return resource.Id;
            }
            catch (InvalidOperationException exception)
            {
                throw new FormatException($"Invalid FHIR id: {exception.Message}", exception);
            }
        }

        private void ValidateResource(IElement element, string resourceType)
        {
            ValidationSchema validationSchema = _schemaContext.GetValidationSchema(resourceType);
            if (validationSchema is null)
            {
                return;
            }

            ValidationResult result = validationSchema.Validate(element, ImportValidationSettings);
            if (result.IsValid)
            {
                return;
            }

            string rootIdPath = $"{resourceType}.id";
            foreach (ValidationIssue issue in result.Issues)
            {
                if (issue.Severity is not (IssueSeverity.Error or IssueSeverity.Fatal))
                {
                    continue;
                }

                // Root resource id is already validated by ImportResourceIdValidator using ResourceIdPolicy (e.g. UseLongResourceIds).
                if (string.Equals(issue.Path, rootIdPath, StringComparison.Ordinal))
                {
                    continue;
                }

                throw new FormatException($"FHIR resource validation failed for '{resourceType}': {issue.Path}: {issue.Message}");
            }
        }

        private static ResourceJsonNode ParseResourceJson(string rawResource)
        {
            if (rawResource is null)
            {
                throw new FormatException("Failed to parse import resource JSON: input is null.");
            }

            try
            {
                return JsonSourceNodeFactory.Parse<ResourceJsonNode>(rawResource);
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            {
                throw new FormatException($"Failed to parse import resource JSON: {exception.Message}", exception);
            }
        }

        private static void CheckConditionalReferenceInResource(IElement root, ImportMode importMode)
        {
            // Firely rejects conditional references only on InitialLoad, including those in Reference extensions.
            if (importMode == ImportMode.IncrementalLoad)
            {
                return;
            }

            CheckConditionalReferenceRecursive(root);
        }

        private static void CheckConditionalReferenceRecursive(IElement element)
        {
            if (string.Equals(element.InstanceType, "Reference", StringComparison.Ordinal))
            {
                foreach (IElement child in element.Children("reference"))
                {
                    if (child.Value is string reference && !string.IsNullOrWhiteSpace(reference) && reference.Contains('?', StringComparison.Ordinal))
                    {
                        throw new NotSupportedException($"Conditional reference is not supported for $import in {ImportMode.InitialLoad}.");
                    }
                }
            }

            foreach (IElement child in element.Children())
            {
                CheckConditionalReferenceRecursive(child);
            }
        }

        private static bool IsSoftDeleted(IElement element)
        {
            var context = new EvaluationContext { Resource = element, RootResource = element };
            return element.Predicate(KnownFhirPaths.IsSoftDeletedExtension, context);
        }
    }
}
