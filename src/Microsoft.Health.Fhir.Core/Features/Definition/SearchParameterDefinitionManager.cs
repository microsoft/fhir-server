// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.Utility;
using Medino;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers;
using Microsoft.Health.Fhir.Core.Features.Health;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Messages.CapabilityStatement;
using Microsoft.Health.Fhir.Core.Messages.Search;
using Microsoft.Health.Fhir.Core.Messages.Storage;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Scoping;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Core.Features.Definition
{
    /// <summary>
    /// Provides mechanism to access search parameter definition.
    /// </summary>
    public class SearchParameterDefinitionManager : ISearchParameterDefinitionManager, INotificationHandler<SearchParametersUpdatedNotification>, INotificationHandler<StorageInitializedNotification>
    {
        private readonly IModelInfoProvider _modelInfoProvider;
        private readonly IMediator _mediator;
        private readonly ConcurrentDictionary<string, string> _resourceTypeSearchParameterHashMap;
        private readonly IScopeProvider<ISearchService> _searchServiceFactory;
        private readonly ISearchParameterComparer<SearchParameterInfo> _searchParameterComparer;
        private readonly IScopeProvider<ISearchParameterStatusDataStore> _searchParameterStatusDataStoreFactory;
        private readonly IScopeProvider<IFhirDataStore> _fhirDataStoreFactory;
        private readonly ILogger _logger;
        private readonly object _writeLock = new();

        private bool _initialized = false;

        public SearchParameterDefinitionManager(
            IModelInfoProvider modelInfoProvider,
            IMediator mediator,
            IScopeProvider<ISearchService> searchServiceFactory,
            ISearchParameterComparer<SearchParameterInfo> searchParameterComparer,
            IScopeProvider<ISearchParameterStatusDataStore> searchParameterStatusDataStoreFactory,
            IScopeProvider<IFhirDataStore> fhirDataStoreFactory,
            ILogger<SearchParameterDefinitionManager> logger,
            IOptions<CoreFeatureConfiguration> coreFeatureConfiguration)
        {
            EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider));
            EnsureArg.IsNotNull(mediator, nameof(mediator));
            EnsureArg.IsNotNull(searchServiceFactory, nameof(searchServiceFactory));
            EnsureArg.IsNotNull(searchParameterComparer, nameof(searchParameterComparer));
            EnsureArg.IsNotNull(searchParameterStatusDataStoreFactory, nameof(searchParameterStatusDataStoreFactory));
            EnsureArg.IsNotNull(fhirDataStoreFactory, nameof(fhirDataStoreFactory));
            EnsureArg.IsNotNull(logger, nameof(logger));
            EnsureArg.IsNotNull(coreFeatureConfiguration, nameof(coreFeatureConfiguration));

            _modelInfoProvider = modelInfoProvider;
            _mediator = mediator;
            _resourceTypeSearchParameterHashMap = new ConcurrentDictionary<string, string>();
            TypeLookup = new ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>>();
            UrlLookup = new ConcurrentDictionary<string, SearchParameterInfo>();
            _searchServiceFactory = searchServiceFactory;
            _searchParameterComparer = searchParameterComparer;
            _searchParameterStatusDataStoreFactory = searchParameterStatusDataStoreFactory;
            _fhirDataStoreFactory = fhirDataStoreFactory;
            _logger = logger;

            var bundle = SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters("search-parameters.json", _modelInfoProvider);
            var msBundle = SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters("ms-search-parameters.json", _modelInfoProvider);

            var searchParamResources = bundle.Entries.Select(e => e.Resource).ToList();
            searchParamResources.AddRange(msBundle.Entries.Select(e => e.Resource));

            SearchParameterDefinitionBuilder.Build(
                searchParamResources,
                UrlLookup,
                TypeLookup,
                _modelInfoProvider,
                _searchParameterComparer,
                _logger,
                isSystemDefined: true,
                enableTemporalClassification: coreFeatureConfiguration.Value.EnableSearchParameterTemporalClassification);
        }

        internal ConcurrentDictionary<string, SearchParameterInfo> UrlLookup { get; set; }

        // TypeLookup: Resource type -> code -> ordered queue of definition URLs.
        internal ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> TypeLookup { get; set; }

        public IEnumerable<SearchParameterInfo> AllSearchParameters => UrlLookup.Values;

        public IReadOnlyDictionary<string, string> SearchParameterHashMap
        {
            get { return new ReadOnlyDictionary<string, string>(_resourceTypeSearchParameterHashMap.ToDictionary(kvp => kvp.Key, kvp => kvp.Value)); }
        }

        public async Task EnsureInitializedAsync(CancellationToken cancellationToken)
        {
            try
            {
                _initialized = true;
                await LoadSearchParamsFromDataStore(cancellationToken);

                await _mediator.PublishAsync(new SearchParameterDefinitionManagerInitialized(), cancellationToken);
            }
            catch
            {
                _initialized = false;
                throw;
            }
        }

        public void EnsureInitialized()
        {
            if (!_initialized)
            {
                _logger.LogWarning("Search parameters are not initialized.");

                // throw new InitializationException("Failed to initialize search parameters");
            }
        }

        public IEnumerable<SearchParameterInfo> GetSearchParameters(string resourceType)
        {
            EnsureInitialized();

            if (TypeLookup.TryGetValue(resourceType, out ConcurrentDictionary<string, ConcurrentQueue<string>> value))
            {
                return value.Values
                    .SelectMany(x => x)
                    .Where(uri => UrlLookup.TryGetValue(uri, out _))
                    .Select(uri => UrlLookup[uri])
                    .ToList();
            }

            throw new ResourceNotSupportedException(resourceType);
        }

        public SearchParameterInfo GetSearchParameter(string resourceType, string code)
        {
            EnsureInitialized();

            if (TryGetFromTypeLookup(resourceType, code, out SearchParameterInfo searchParameter))
            {
                return searchParameter;
            }

            throw new SearchParameterNotSupportedException(resourceType, code);
        }

        public bool TryGetSearchParameter(string resourceType, string code, out SearchParameterInfo searchParameter)
        {
            EnsureInitialized();

            return TryGetFromTypeLookup(resourceType, code, out searchParameter);
        }

        public bool TryGetSearchParameter(string resourceType, string code, bool excludePendingDelete, out SearchParameterInfo searchParameter)
        {
            EnsureInitialized();

            if (TryGetFromTypeLookup(resourceType, code, out searchParameter))
            {
                if (excludePendingDelete && searchParameter.SearchParameterStatus == SearchParameterStatus.PendingDelete)
                {
                    searchParameter = null;
                    return false;
                }

                return true;
            }

            return false;
        }

        public SearchParameterInfo GetSearchParameter(string definitionUri)
        {
            EnsureInitialized();
            if (UrlLookup.TryGetValue(definitionUri, out SearchParameterInfo value))
            {
                return value;
            }

            throw new SearchParameterNotSupportedException(definitionUri);
        }

        public bool TryGetSearchParameter(string definitionUri, out SearchParameterInfo value)
        {
            EnsureInitialized();
            return UrlLookup.TryGetValue(definitionUri, out value);
        }

        public bool TryGetSearchParameter(string definitionUri, bool excludePendingDelete, out SearchParameterInfo value)
        {
            EnsureInitialized();
            if (UrlLookup.TryGetValue(definitionUri, out value))
            {
                if (excludePendingDelete && value.SearchParameterStatus == SearchParameterStatus.PendingDelete)
                {
                    value = null;
                    return false;
                }

                return true;
            }

            return false;
        }

        public string GetSearchParameterHashForResourceType(string resourceType)
        {
            EnsureInitialized();
            EnsureArg.IsNotNullOrWhiteSpace(resourceType, nameof(resourceType));

            if (_resourceTypeSearchParameterHashMap.TryGetValue(resourceType, out string hash))
            {
                return hash;
            }

            return null;
        }

        public void UpdateSearchParameterHashMap(Dictionary<string, string> updatedSearchParamHashMap)
        {
            EnsureArg.IsNotNull(updatedSearchParamHashMap, nameof(updatedSearchParamHashMap));

            foreach (KeyValuePair<string, string> kvp in updatedSearchParamHashMap)
            {
                _resourceTypeSearchParameterHashMap.AddOrUpdate(
                    kvp.Key,
                    kvp.Value,
                    (resourceType, existingValue) => kvp.Value);
            }
        }

        public void AddNewSearchParameters(IReadOnlyCollection<ITypedElement> searchParameters, bool calculateHash = true)
        {
            lock (_writeLock)
            {
                SearchParameterDefinitionBuilder.Build(
                    searchParameters,
                    UrlLookup,
                    TypeLookup,
                    _modelInfoProvider,
                    _searchParameterComparer,
                    _logger);
            }

            if (calculateHash)
            {
                CalculateSearchParameterHash();
            }
        }

        private void CalculateSearchParameterHash()
        {
            foreach (string resourceName in TypeLookup.Keys)
            {
                var searchParameters = GetSearchParameters(resourceName);
                if (searchParameters.Any())
                {
                    string searchParamHash = searchParameters.CalculateSearchParameterHash();
                    _resourceTypeSearchParameterHashMap.AddOrUpdate(
                        resourceName,
                        searchParamHash,
                        (resourceType, existingValue) => searchParamHash);
                }
            }
        }

        public void DeleteSearchParameter(ITypedElement searchParam)
        {
            var searchParamWrapper = new SearchParameterWrapper(searchParam);
            DeleteSearchParameter(searchParamWrapper.Url);
        }

        public void DeleteSearchParameter(string url, bool calculateHash = true)
        {
            var updated = false;

            lock (_writeLock)
            {
                if (!UrlLookup.TryRemove(url, out SearchParameterInfo searchParameterInfo))
                {
                    throw new ResourceNotFoundException(string.Format(Core.Resources.CustomSearchParameterNotfound, url));
                }

                // find all derived resources from the list of base resources
                var allResourceTypes = GetDerivedResourceTypes(searchParameterInfo.BaseResourceTypes);
                foreach (var resourceType in allResourceTypes)
                {
                    if (TypeLookup.TryGetValue(resourceType, out var lookup) &&
                        lookup.TryGetValue(searchParameterInfo.Code, out var q) &&
                        q.Any(x => string.Equals(x, url, StringComparison.Ordinal)))
                    {
                        var newq = new ConcurrentQueue<string>(q.Where(x => !string.Equals(x, url, StringComparison.Ordinal)));
                        if (lookup.TryUpdate(searchParameterInfo.Code, newq, q))
                        {
                            updated = true;
                        }
                        else
                        {
                            _logger.LogError("Failed to remove a search parameter from TypeLookup: {Url}, {ResourceType}, {Code}", url, resourceType, searchParameterInfo.Code);
                        }
                    }
                }
            }

            if (calculateHash && updated)
            {
                CalculateSearchParameterHash();
            }
        }

        public void UpdateSearchParameterStatus(string url, SearchParameterStatus desiredStatus)
        {
            if (UrlLookup.TryGetValue(url, out var searchParameterInfo))
            {
                searchParameterInfo.SearchParameterStatus = desiredStatus;
            }
        }

        public async Task HandleAsync(SearchParametersUpdatedNotification notification, CancellationToken cancellationToken)
        {
            var retry = 0;
            while (retry < 3)
            {
                try
                {
                    _logger.LogInformation("SearchParameterDefinitionManager: Search parameters updated");
                    CalculateSearchParameterHash();
                    await _mediator.PublishAsync(new RebuildCapabilityStatement(RebuildPart.SearchParameter), cancellationToken);
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Error calculating search parameter hash. Retry {retry}");
                    retry++;
                }
            }

            // Not reporting notification while we investigate why this could happen
            // await _mediator.PublishAsync(new ImproperBehaviorNotification("Error calculating search parameter hash"), cancellationToken);
        }

        public async Task HandleAsync(StorageInitializedNotification notification, CancellationToken cancellationToken)
        {
            var retry = 0;
            while (retry < 3)
            {
                try
                {
                    _logger.LogInformation("SearchParameterDefinitionManager: Storage initialized");
                    await EnsureInitializedAsync(cancellationToken);
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Error initializing search parameters. Retry {retry}");
                    retry++;
                }
            }

            // Not reporting notification while we investigate why this could happen
            // await _mediator.PublishAsync(new ImproperBehaviorNotification("Error initializing search parameters"), cancellationToken);
        }

        private async Task LoadSearchParamsFromDataStore(CancellationToken cancellationToken)
        {
            // now read in any previously POST'd SearchParameter resources
            using IScoped<ISearchService> search = _searchServiceFactory.Invoke();
            using IScoped<ISearchParameterStatusDataStore> statusDataStore = _searchParameterStatusDataStoreFactory.Invoke();
            using IScoped<IFhirDataStore> fhirDataStore = _fhirDataStoreFactory.Invoke();

            string continuationToken = null;
            var entries = new List<SearchResultEntry>();

            try
            {
                do
                {
                    var searchOptions = new SearchOptions();
                    searchOptions.Sort = new List<(SearchParameterInfo, SortOrder)>();
                    searchOptions.UnsupportedSearchParams = new List<Tuple<string, string>>();
                    searchOptions.Expression = Expression.SearchParameter(SearchParameterInfo.ResourceTypeSearchParameter, Expression.StringEquals(FieldName.TokenCode, null, KnownResourceTypes.SearchParameter, false));
                    searchOptions.MaxItemCount = 100;
                    searchOptions.ResourceVersionTypes = ResourceVersionType.Latest;
                    if (continuationToken != null)
                    {
                        searchOptions.ContinuationToken = continuationToken;
                    }

                    var result = await search.Value.SearchAsync(searchOptions, cancellationToken);
                    continuationToken = result?.ContinuationToken;

                    if (result?.Results != null)
                    {
                        entries.AddRange(result.Results);
                    }
                }
                while (continuationToken != null);
            }
            catch (Exception ex) when (entries.Count > 0)
            {
                _logger.LogError(ex, "LoadSearchParamsFromDataStore aborted after fetching {FetchedCount} search parameters; none were published.", entries.Count);
                throw;
            }

            int totalLoaded = 0;

            lock (_writeLock)
            {
                SearchParameterDefinitionBuildSession session = SearchParameterDefinitionBuilder.CreateSession(
                    UrlLookup,
                    TypeLookup,
                    _modelInfoProvider,
                    _searchParameterComparer,
                    _logger);

                // Stage non-composites before composites so composites can resolve custom components regardless of page order.
                List<(SearchResultEntry Entry, ITypedElement SearchParam)> deferredComposites = null;

                foreach (SearchResultEntry entry in entries)
                {
                    ITypedElement searchParam = null;
                    try
                    {
                        searchParam = entry.Resource.RawResource.ToITypedElement(_modelInfoProvider);
                        if (IsCompositeSearchParameter(searchParam))
                        {
                            (deferredComposites ??= new List<(SearchResultEntry, ITypedElement)>()).Add((entry, searchParam));
                            continue;
                        }

                        session.Apply(new List<ITypedElement>() { searchParam });
                        totalLoaded++;
                    }
                    catch (FhirException ex)
                    {
                        LogLoadSearchParameterFhirException(ex, searchParam, entry.Resource);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException || ex is OutOfMemoryException || ex is StackOverflowException || ex is ThreadAbortException))
                    {
                        LogLoadSearchParameterException(ex, searchParam, entry.Resource);
                    }
                }

                if (deferredComposites != null)
                {
                    foreach ((SearchResultEntry entry, ITypedElement searchParam) in deferredComposites)
                    {
                        try
                        {
                            session.Apply(new List<ITypedElement>() { searchParam });
                            totalLoaded++;
                        }
                        catch (FhirException ex)
                        {
                            LogLoadSearchParameterFhirException(ex, searchParam, entry.Resource);
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException || ex is OutOfMemoryException || ex is StackOverflowException || ex is ThreadAbortException))
                        {
                            LogLoadSearchParameterException(ex, searchParam, entry.Resource);
                        }
                    }
                }

                session.Publish();
            }

            _logger.LogInformation($"LoadSearchParamsFromDataStore: Total search parameters loaded = {totalLoaded}");
        }

        private void LogLoadSearchParameterFhirException(FhirException ex, ITypedElement searchParam, ResourceWrapper resource)
        {
            var issueDetails = new StringBuilder();
            foreach (OperationOutcomeIssue issue in ex.Issues)
            {
                issueDetails.Append(issue.Diagnostics).Append("; ");
            }

            _logger.LogWarning(
                ex,
                "LoadSearchParamsFromDataStore: Error loading search parameter {Url} from data store. Issues: {Issues}",
                TryGetSearchParameterIdentifier(searchParam, resource),
                issueDetails.ToString());
        }

        private void LogLoadSearchParameterException(Exception ex, ITypedElement searchParam, ResourceWrapper resource)
        {
            _logger.LogError(
                ex,
                "LoadSearchParamsFromDataStore: Error loading search parameter {Url} from data store.",
                TryGetSearchParameterIdentifier(searchParam, resource));
        }

        private static bool IsCompositeSearchParameter(ITypedElement searchParam)
        {
            return string.Equals(
                SearchParameterElementReader.GetStringChild(searchParam, "type"),
                SearchParamType.Composite.GetLiteral(),
                StringComparison.OrdinalIgnoreCase);
        }

        private static string TryGetSearchParameterIdentifier(ITypedElement searchParam, ResourceWrapper resource)
        {
            if (searchParam != null)
            {
                try
                {
                    string url = searchParam.Children("url").FirstOrDefault()?.Value?.ToString();
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        return url;
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException || ex is OutOfMemoryException || ex is StackOverflowException || ex is ThreadAbortException))
                {
                    // Fall back to the stored resource id if reading url from the malformed element fails.
                }
            }

            return resource?.ResourceId;
        }

        private bool TryGetFromTypeLookup(string resourceType, string code, out SearchParameterInfo searchParameter)
        {
            searchParameter = null;

            if (!TypeLookup.TryGetValue(resourceType, out var lookup) ||
                !lookup.TryGetValue(code, out var queue))
            {
                return false;
            }

            searchParameter = queue
                .Where(uri => UrlLookup.ContainsKey(uri))
                .Select(uri => UrlLookup[uri])
                .FirstOrDefault();

            return searchParameter != null;
        }

        public ICollection<string> GetDerivedResourceTypes(IReadOnlyCollection<string> resourceTypes)
        {
            return GetDerivedResourceTypes(_modelInfoProvider, resourceTypes);
        }

        public static ICollection<string> GetDerivedResourceTypes(IModelInfoProvider modelInfoProvider,  IReadOnlyCollection<string> resourceTypes)
        {
            var completeResourceList = new HashSet<string>(resourceTypes);

            foreach (var baseResourceType in resourceTypes)
            {
                if (baseResourceType == KnownResourceTypes.Resource)
                {
                    completeResourceList.UnionWith(modelInfoProvider.GetResourceTypeNames().ToHashSet());

                    // We added all possible resource types, so no need to continue
                    break;
                }

                if (baseResourceType == KnownResourceTypes.DomainResource)
                {
                    var domainResourceChildResourceTypes = modelInfoProvider.GetResourceTypeNames().ToHashSet();

                    // Remove types that inherit from Resource directly
                    domainResourceChildResourceTypes.Remove(KnownResourceTypes.Binary);
                    domainResourceChildResourceTypes.Remove(KnownResourceTypes.Bundle);
                    domainResourceChildResourceTypes.Remove(KnownResourceTypes.Parameters);

                    completeResourceList.UnionWith(domainResourceChildResourceTypes);
                }
            }

            return completeResourceList;
        }
    }
}
