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
using Medino;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Core;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Messages.Search;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Search.Registry
{
    public class SearchParameterStatusManager : INotificationHandler<SearchParameterDefinitionManagerInitialized>, ISearchParameterStatusManager
    {
        private readonly ISearchParameterStatusDataStore _searchParameterStatusDataStore;
        private readonly ISearchParameterDefinitionManager _searchParameterDefinitionManager;
        private readonly ISearchParameterSupportResolver _searchParameterSupportResolver;
        private readonly IMediator _mediator;
        private readonly ILogger<SearchParameterStatusManager> _logger;
        private readonly List<string> enabledSortIndices = new List<string>() { "http://hl7.org/fhir/SearchParameter/individual-birthdate", "http://hl7.org/fhir/SearchParameter/individual-family", "http://hl7.org/fhir/SearchParameter/individual-given" };

        public SearchParameterStatusManager(
            ISearchParameterStatusDataStore searchParameterStatusDataStore,
            ISearchParameterDefinitionManager searchParameterDefinitionManager,
            ISearchParameterSupportResolver searchParameterSupportResolver,
            IMediator mediator,
            ILogger<SearchParameterStatusManager> logger)
        {
            EnsureArg.IsNotNull(searchParameterStatusDataStore, nameof(searchParameterStatusDataStore));
            EnsureArg.IsNotNull(searchParameterDefinitionManager, nameof(searchParameterDefinitionManager));
            EnsureArg.IsNotNull(searchParameterSupportResolver, nameof(searchParameterSupportResolver));
            EnsureArg.IsNotNull(mediator, nameof(mediator));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _searchParameterStatusDataStore = searchParameterStatusDataStore;
            _searchParameterDefinitionManager = searchParameterDefinitionManager;
            _searchParameterSupportResolver = searchParameterSupportResolver;
            _mediator = mediator;
            _logger = logger;
        }

        public string SearchParamCacheUpdateProcessName => _searchParameterStatusDataStore.SearchParamCacheUpdateProcessName;

        internal async Task EnsureInitializedAsync(CancellationToken cancellationToken)
        {
            var updated = new List<SearchParameterInfo>();
            var searchParamResourceStatus = await _searchParameterStatusDataStore.GetSearchParameterStatuses(cancellationToken);
            var parameters = searchParamResourceStatus
                .ToDictionary(x => x.Uri?.OriginalString, StringComparer.Ordinal);

            EnsureArg.IsNotNull(_searchParameterDefinitionManager.AllSearchParameters);
            EnsureArg.IsTrue(_searchParameterDefinitionManager.AllSearchParameters.Any());
            EnsureArg.IsTrue(parameters.Any());

            // Set states of known parameters
            foreach (SearchParameterInfo p in _searchParameterDefinitionManager.AllSearchParameters)
            {
                if (parameters.TryGetValue(p.Url?.OriginalString, out ResourceSearchParameterStatus result))
                {
                    var tempStatus = EvaluateSearchParamStatus(p, result);

                    if (result.Status == SearchParameterStatus.Unsupported)
                    {
                        // Re-check if this parameter is now supported.
                        (bool Supported, bool IsPartiallySupported) supportedResult = CheckSearchParameterSupport(p);
                        tempStatus.IsSupported = supportedResult.Supported;
                        tempStatus.IsPartiallySupported = supportedResult.IsPartiallySupported;
                    }

                    if (p.IsSearchable != tempStatus.IsSearchable ||
                        p.IsSupported != tempStatus.IsSupported ||
                        p.IsPartiallySupported != tempStatus.IsPartiallySupported ||
                        p.SortStatus != result.SortStatus ||
                        p.SearchParameterStatus != tempStatus.Status)
                    {
                        p.IsSearchable = tempStatus.IsSearchable;
                        p.IsSupported = tempStatus.IsSupported;
                        p.IsPartiallySupported = tempStatus.IsPartiallySupported;
                        p.SortStatus = result.SortStatus;
                        p.SearchParameterStatus = tempStatus.Status;

                        updated.Add(p);
                    }
                }
                else
                {
                    // ResourceTypeSearchParameter is a special hardcoded parameter added to
                    // AllSearchParameters by the UrlLookup registration. It has no entry in the
                    // status store and SearchParameterSupportResolver.IsSearchParameterSupported
                    // throws "No target resources defined" for it because it has no BaseResourceTypes
                    // or TargetResourceTypes. Force it to searchable/supported so background tasks
                    // (which use SearchableSearchParameterDefinitionManager with UsePartialSearchParams=false)
                    // don't throw SearchParameterNotSupportedException.
                    if (p.Url == SearchParameterNames.ResourceTypeUri)
                    {
                        p.IsSearchable = true;
                        p.IsSupported = true;
                        updated.Add(p);
                        continue;
                    }

                    p.IsSearchable = false;

                    // Check if this parameter is now supported.
                    (bool Supported, bool IsPartiallySupported) supportedResult = CheckSearchParameterSupport(p);
                    p.IsSupported = supportedResult.Supported;
                    p.IsPartiallySupported = supportedResult.IsPartiallySupported;

                    updated.Add(p);
                }
            }

            var disableSortIndicesList = _searchParameterDefinitionManager.AllSearchParameters.Where(u => enabledSortIndices.Contains(u.Url.ToString()) && u.SortStatus != SortParameterStatus.Enabled);
            if (disableSortIndicesList.Any())
            {
                _logger.LogError("SearchParameterStatusManager: Sort status is not enabled {Environment.NewLine} {Message}", Environment.NewLine, string.Join($"{Environment.NewLine}    ", disableSortIndicesList.Select(u => "Url : " + u.Url.ToString() + ", Sort status : " + u.SortStatus.ToString())));
            }

            await _mediator.PublishAsync(new SearchParametersUpdatedNotification(updated), cancellationToken);
            await _mediator.PublishAsync(new SearchParametersInitializedNotification(), cancellationToken);
        }

        public async Task HandleAsync(SearchParameterDefinitionManagerInitialized notification, CancellationToken cancellationToken)
        {
            _logger.LogInformation("SearchParameterStatusManager: initialization starting...");
            await EnsureInitializedAsync(cancellationToken);
            _logger.LogInformation("SearchParameterStatusManager: initialization completed.");
        }

        public async Task UpdateSearchParameterStatusAsync(IReadOnlyCollection<string> searchParameterUris, SearchParameterStatus status, CancellationToken cancellationToken, long? reindexId = null, DateTimeOffset? lastUpdated = null)
        {
            EnsureArg.IsNotNull(searchParameterUris);

            var statuses = new List<ResourceSearchParameterStatus>();
            foreach (string uri in searchParameterUris)
            {
                _logger.LogInformation($"UpdateSearchParameterStatus: url=[{uri}] status={status} starting...");

                // Validate that the search parameter exists in the definition manager.
                // This makes sense only for status other than Deleted.
                if (status != SearchParameterStatus.Deleted)
                {
                    _searchParameterDefinitionManager.GetSearchParameter(uri);
                }

                // It does not make sense to keep any of existing ResourceSearchParameterStatus components as results do not depend on them.
                statuses.Add(new ResourceSearchParameterStatus
                {
                    Status = status,
                    Uri = new Uri(uri),
                    LastUpdated = lastUpdated ?? DateTimeOffset.UtcNow,
                });
            }

            await _searchParameterStatusDataStore.UpsertStatuses(statuses, cancellationToken, reindexId);
            _logger.LogInformation($"UpdateSearchParameterStatus: urls=[{string.Join(", ", searchParameterUris)}] completed.");
        }

        public async Task<(IReadOnlyCollection<ResourceSearchParameterStatus> Statuses, DateTimeOffset? LastUpdated)> GetSearchParameterStatusUpdates(CancellationToken cancellationToken, DateTimeOffset? startLastUpdated = null)
        {
            var searchParamStatuses = await _searchParameterStatusDataStore.GetSearchParameterStatuses(cancellationToken, startLastUpdated);
            var lastUpdated = searchParamStatuses.Any() ? searchParamStatuses.Max(_ => _.LastUpdated) : (DateTimeOffset?)null;
            return (searchParamStatuses, lastUpdated);
        }

        // This is just a conveniance wrapper method that should not be going to store directly
        public async Task<IReadOnlyCollection<ResourceSearchParameterStatus>> GetAllSearchParameterStatuses(CancellationToken cancellationToken)
        {
            return (await GetSearchParameterStatusUpdates(cancellationToken)).Statuses;
        }

        /// <summary>
        /// Used to apply search parameter status updates in the SearchParameterDefinitionManager.
        /// </summary>
        /// <param name="updatedSearchParameterStatus">Collection of updated search parameter statuses</param>
        /// <param name="cancellationToken">Cancellation Token</param>
        public async Task ApplySearchParameterStatuses(IReadOnlyCollection<ResourceSearchParameterStatus> updatedSearchParameterStatus, CancellationToken cancellationToken)
        {
            if (!updatedSearchParameterStatus.Any())
            {
                _logger.LogDebug("ApplySearchParameterStatuses: No search parameter status updates to apply.");
                return;
            }

            var updated = new List<SearchParameterInfo>();

            foreach (var paramStatus in updatedSearchParameterStatus)
            {
                if (_searchParameterDefinitionManager.TryGetSearchParameter(paramStatus.Uri.OriginalString, out var param))
                {
                    var tempStatus = EvaluateSearchParamStatus(param, paramStatus);

                    param.IsSearchable = tempStatus.IsSearchable;
                    param.IsSupported = tempStatus.IsSupported;
                    param.IsPartiallySupported = tempStatus.IsPartiallySupported;
                    param.SortStatus = paramStatus.SortStatus;
                    param.SearchParameterStatus = tempStatus.Status;
                    updated.Add(param);
                }
                else if (!updatedSearchParameterStatus.Any(p => p.Uri.Equals(paramStatus.Uri) && (p.Status == SearchParameterStatus.Deleted || p.Status == SearchParameterStatus.Disabled)))
                {
                    // if we cannot find the search parameter in the search parameter definition manager
                    // and there is an entry in the list of updates with a delete status then it indicates
                    // the search parameter was deleted before it was added to this instance, and there is no issue
                    // however if there is no indication that the search parameter was deleted, then there is a problem
                    _logger.LogError(Core.Resources.UnableToUpdateSearchParameter, paramStatus.Uri);
                }
            }

            _searchParameterStatusDataStore.SyncStatuses(updatedSearchParameterStatus);

            _logger.LogDebug($"ApplySearchParameterStatuses: Synced params. urls=[{string.Join(", ", updatedSearchParameterStatus.Select(_ => _.Uri))}]");
            await _mediator.PublishAsync(new SearchParametersUpdatedNotification(updated), cancellationToken);
        }

        private (bool Supported, bool IsPartiallySupported) CheckSearchParameterSupport(SearchParameterInfo parameterInfo)
        {
            try
            {
                return _searchParameterSupportResolver.IsSearchParameterSupported(parameterInfo);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Unable to resolve search parameter {Code}. Exception: {Exception}", parameterInfo?.Code, ex);
                return (false, false);
            }
        }

        private static TempStatus EvaluateSearchParamStatus(SearchParameterInfo parameter, ResourceSearchParameterStatus paramStatus)
        {
            // Keep the stored definition and its lifecycle intact for other versions and administrative deletion.
            // Only this server's effective search/index state (including the reindex hash) is unsupported.
            TempStatus tempStatus;
            tempStatus.Status = parameter.GetEffectiveStatus(paramStatus.Status);
            tempStatus.IsSearchable = tempStatus.Status == SearchParameterStatus.Enabled;
            tempStatus.IsSupported = tempStatus.Status == SearchParameterStatus.Supported || tempStatus.Status == SearchParameterStatus.Enabled;
            tempStatus.IsPartiallySupported = !parameter.IsLegacyVectorParameter && paramStatus.IsPartiallySupported;

            return tempStatus;
        }

        public async Task<CacheConsistencyResult> CheckCacheConsistencyAsync(DateTime updateEventsSince, DateTime activeHostsSince, CancellationToken cancellationToken, string updateProcess = null)
        {
            return await _searchParameterStatusDataStore.CheckCacheConsistencyAsync(updateEventsSince, activeHostsSince, cancellationToken, updateProcess);
        }

        public async Task TryLogEvent(string process, string status, string text, DateTime? startDate, CancellationToken cancellationToken)
        {
            await _searchParameterStatusDataStore.TryLogEvent(process, status, text, startDate, cancellationToken);
        }

        public async Task TryLogCacheUpdateProof(string process, string text, CancellationToken cancellationToken)
        {
            await _searchParameterStatusDataStore.TryLogCacheUpdateProof(process, text, cancellationToken);
        }

        /// <summary>
        /// Persists an invalid cache proof before the local cache changes.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        public async Task InvalidateCacheUpdateProof(CancellationToken cancellationToken)
        {
            await _searchParameterStatusDataStore.InvalidateCacheUpdateProof(cancellationToken);
        }

        private struct TempStatus
        {
            public SearchParameterStatus Status;
            public bool IsSearchable;
            public bool IsSupported;
            public bool IsPartiallySupported;
        }
    }
}
