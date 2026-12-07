// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Core.Features.Security;
using Microsoft.Health.Fhir.Core.Features.Compartment;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Search.SemanticSearch;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Persistence
{
    /// <summary>
    /// Provides a mechanism to create a <see cref="ResourceWrapper"/>.
    /// </summary>
    public class ResourceWrapperFactory : IResourceWrapperFactory
    {
        /// <summary>
        /// Request context property that holds the number of search index values extracted for a bundle entry's resource.
        /// </summary>
        public const string SearchIndexValuesPropertyName = "Bundle.Entry.SearchIndexValues";

        private readonly IRawResourceFactory _rawResourceFactory;
        private readonly ISearchIndexer _searchIndexer;
        private readonly RequestContextAccessor<IFhirRequestContext> _fhirRequestContextAccessor;
        private readonly IClaimsExtractor _claimsExtractor;
        private readonly ICompartmentIndexer _compartmentIndexer;
        private readonly ISearchParameterDefinitionManager _searchParameterDefinitionManager;
        private readonly IResourceDeserializer _resourceDeserializer;
        private readonly IVectorSearchIndexer _vectorSearchIndexer;

        /// <summary>
        /// Initializes a new instance of the <see cref="ResourceWrapperFactory"/> class.
        /// </summary>
        /// <param name="rawResourceFactory">The raw resource factory.</param>
        /// <param name="fhirRequestContextAccessor">The FHIR request context accessor.</param>
        /// <param name="searchIndexer">The search indexer used to generate search indices.</param>
        /// <param name="claimsExtractor">The claims extractor used to extract claims.</param>
        /// <param name="compartmentIndexer">The compartment indexer.</param>
        /// <param name="searchParameterDefinitionManager"> The search parameter definition manager.</param>
        /// <param name="resourceDeserializer">Resource deserializer</param>
        /// <param name="vectorSearchIndexer">The optional vector indexer, registered when vector search is enabled.</param>
        public ResourceWrapperFactory(
            IRawResourceFactory rawResourceFactory,
            RequestContextAccessor<IFhirRequestContext> fhirRequestContextAccessor,
            ISearchIndexer searchIndexer,
            IClaimsExtractor claimsExtractor,
            ICompartmentIndexer compartmentIndexer,
            ISearchParameterDefinitionManager searchParameterDefinitionManager,
            IResourceDeserializer resourceDeserializer,
            IVectorSearchIndexer vectorSearchIndexer = null)
        {
            EnsureArg.IsNotNull(rawResourceFactory, nameof(rawResourceFactory));
            EnsureArg.IsNotNull(searchIndexer, nameof(searchIndexer));
            EnsureArg.IsNotNull(fhirRequestContextAccessor, nameof(fhirRequestContextAccessor));
            EnsureArg.IsNotNull(claimsExtractor, nameof(claimsExtractor));
            EnsureArg.IsNotNull(compartmentIndexer, nameof(compartmentIndexer));
            EnsureArg.IsNotNull(searchParameterDefinitionManager, nameof(searchParameterDefinitionManager));
            EnsureArg.IsNotNull(resourceDeserializer, nameof(resourceDeserializer));

            _rawResourceFactory = rawResourceFactory;
            _searchIndexer = searchIndexer;
            _fhirRequestContextAccessor = fhirRequestContextAccessor;
            _claimsExtractor = claimsExtractor;
            _compartmentIndexer = compartmentIndexer;
            _searchParameterDefinitionManager = searchParameterDefinitionManager;
            _resourceDeserializer = resourceDeserializer;
            _vectorSearchIndexer = vectorSearchIndexer;
        }

        /// <inheritdoc />
        public ResourceWrapper Create(ResourceElement resource, bool deleted, bool keepMeta, bool keepVersion = false)
        {
            RawResource rawResource = _rawResourceFactory.Create(resource, keepMeta, keepVersion);
            IReadOnlyCollection<SearchIndexEntry> searchIndices = _searchIndexer.Extract(resource);

            if (deleted)
            {
                searchIndices = FilterDeletedResourceSearchIndices(searchIndices);
            }

            string searchParamHash = _searchParameterDefinitionManager.GetSearchParameterHashForResourceType(resource.InstanceType);

            ExtractMinAndMaxValues(searchIndices);

            IFhirRequestContext fhirRequestContext = _fhirRequestContextAccessor.RequestContext;

            if (!deleted && fhirRequestContext.ExecutingBatchOrTransaction)
            {
                fhirRequestContext.Properties[SearchIndexValuesPropertyName] = searchIndices.Count;
            }

            AddLongReferenceIdIssues(fhirRequestContext, searchIndices);

            return new ResourceWrapper(
                resource,
                rawResource,
                new ResourceRequest(fhirRequestContext.Method, fhirRequestContext.Uri),
                deleted,
                searchIndices,
                _compartmentIndexer.Extract(resource.InstanceType, searchIndices),
                _claimsExtractor.Extract(),
                searchParamHash);
        }

        /// <inheritdoc />
        public void Update(ResourceWrapper resourceWrapper)
        {
            if (resourceWrapper.IsDeleted)
            {
                var searchIndices = resourceWrapper.SearchIndices.Where(x => x.SearchParameter.Code == KnownQueryParameterNames.LastUpdated || x.SearchParameter.Code == KnownQueryParameterNames.Id).ToList();
                resourceWrapper.UpdateSearchIndices(searchIndices);
                return;
            }

            var resourceElement = _resourceDeserializer.Deserialize(resourceWrapper);
            var newIndices = _searchIndexer.Extract(resourceElement);
            var searchParameterHash = _searchParameterDefinitionManager.GetSearchParameterHashForResourceType(resourceElement.InstanceType);
            ExtractMinAndMaxValues(newIndices);
            resourceWrapper.UpdateSearchIndices(newIndices, searchParameterHash);
        }

        /// <inheritdoc />
        public async Task UpdateAsync(IReadOnlyCollection<ResourceWrapper> resources, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resources, nameof(resources));

            foreach (ResourceWrapper resource in resources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Update(resource);
            }

            // Update already extracted every index from the persisted resource, so vector sources need no refresh.
            await IndexVectorsAsync(resources, cancellationToken);
        }

        /// <inheritdoc />
        public async Task UpdateVectorSearchIndicesAsync(IReadOnlyCollection<ResourceWrapper> resources, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resources, nameof(resources));
            cancellationToken.ThrowIfCancellationRequested();

            if (_vectorSearchIndexer == null)
            {
                return;
            }

            foreach (ResourceWrapper resource in resources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RefreshVectorSources(resource);
            }

            await IndexVectorsAsync(resources, cancellationToken);
        }

        /// <summary>
        /// Filters search indices for a soft-deleted resource so only <c>_id</c> and <c>_lastUpdated</c> remain.
        /// </summary>
        /// <param name="searchIndices">The extracted search indices for the resource.</param>
        /// <returns>The original collection when already filtered, or a new filtered list.</returns>
        internal static IReadOnlyCollection<SearchIndexEntry> FilterDeletedResourceSearchIndices(IReadOnlyCollection<SearchIndexEntry> searchIndices)
        {
            if (searchIndices.Any(x => x.SearchParameter.Code != KnownQueryParameterNames.LastUpdated && x.SearchParameter.Code != KnownQueryParameterNames.Id))
            {
                return searchIndices.Where(x => x.SearchParameter.Code == KnownQueryParameterNames.LastUpdated || x.SearchParameter.Code == KnownQueryParameterNames.Id).ToList();
            }

            return searchIndices;
        }

        /// <summary>
        /// Adds a warning to the response of an HTTP request for each search parameter whose reference has a resource id longer
        /// than the maximum resource id length, because such ids are indexed truncated.
        /// Background jobs count these references in their own results instead, because their request context is shared by
        /// concurrent writes and isn't returned to a client.
        /// </summary>
        /// <param name="fhirRequestContext">The current FHIR request context, if available.</param>
        /// <param name="searchIndices">The extracted search indices for the resource.</param>
        internal static void AddLongReferenceIdIssues(IFhirRequestContext fhirRequestContext, IReadOnlyCollection<SearchIndexEntry> searchIndices)
        {
            if (fhirRequestContext == null || fhirRequestContext.IsBackgroundTask || fhirRequestContext.BundleIssues == null)
            {
                return;
            }

            foreach ((SearchIndexEntry entry, _, int maxResourceIdLength) in LongReferenceIdIssue.GetOverlongReferences(searchIndices))
            {
                LongReferenceIdIssue.TryAdd(fhirRequestContext.BundleIssues, entry.SearchParameter.Code, maxResourceIdLength);
            }
        }

        private async Task IndexVectorsAsync(IReadOnlyCollection<ResourceWrapper> resources, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_vectorSearchIndexer != null && resources.Count > 0)
            {
                await _vectorSearchIndexer.UpdateVectorSearchIndicesAsync(resources, cancellationToken);
            }
        }

        // Vector sources are FHIRPath values, and an expression such as meta.versionId reads state that
        // only exists once the version is finalized. Create extracted them from the input resource, so
        // re-extract them from the finalized one; otherwise a reindex of the same resource would produce
        // different passages. Ordinary indices, the search parameter hash and min/max flags stay as created.
        private void RefreshVectorSources(ResourceWrapper resource)
        {
            if (resource.IsDeleted
                || resource.IsHistory
                || !_searchParameterDefinitionManager.GetSearchParameters(resource.ResourceTypeName).Any(searchParameter => searchParameter.VectorConfig != null))
            {
                return;
            }

            IEnumerable<SearchIndexEntry> vectorSources = _searchIndexer
                .Extract(_resourceDeserializer.Deserialize(resource))
                .Where(entry => entry.SearchParameter.VectorConfig != null);

            resource.UpdateSearchIndices(
                (resource.SearchIndices ?? Array.Empty<SearchIndexEntry>())
                .Where(entry => entry.SearchParameter.VectorConfig == null)
                .Concat(vectorSources)
                .ToList());
        }

        /// <summary>
        /// Marks the minimum and maximum sortable search values for each search parameter in <paramref name="searchIndices"/>.
        /// </summary>
        /// <param name="searchIndices">The extracted search indices for a resource.</param>
        internal static void ExtractMinAndMaxValues(IReadOnlyCollection<SearchIndexEntry> searchIndices)
        {
            var minValues = new Dictionary<Uri, ISupportSortSearchValue>();
            var maxValues = new Dictionary<Uri, ISupportSortSearchValue>();

            foreach (SearchIndexEntry currentEntry in searchIndices)
            {
                var currentValue = currentEntry.Value as ISupportSortSearchValue;
                if (currentValue == null)
                {
                    continue;
                }

                if (currentEntry.SearchParameter.SortStatus == SortParameterStatus.Disabled)
                {
                    continue;
                }

                if (minValues.TryGetValue(currentEntry.SearchParameter.Url, out ISupportSortSearchValue existingMinValue))
                {
                    if (currentValue.CompareTo(existingMinValue, ComparisonRange.Min) < 0)
                    {
                        minValues[currentEntry.SearchParameter.Url] = currentValue;
                    }
                }
                else
                {
                    minValues.Add(currentEntry.SearchParameter.Url, currentValue);
                }

                if (maxValues.TryGetValue(currentEntry.SearchParameter.Url, out ISupportSortSearchValue existingMaxValue))
                {
                    if (currentValue.CompareTo(existingMaxValue, ComparisonRange.Max) > 0)
                    {
                        maxValues[currentEntry.SearchParameter.Url] = currentValue;
                    }
                }
                else
                {
                    maxValues.Add(currentEntry.SearchParameter.Url, currentValue);
                }
            }

            foreach (KeyValuePair<Uri, ISupportSortSearchValue> kvp in minValues)
            {
                kvp.Value.IsMin = true;
            }

            foreach (KeyValuePair<Uri, ISupportSortSearchValue> kvp in maxValues)
            {
                kvp.Value.IsMax = true;
            }
        }
    }
}
