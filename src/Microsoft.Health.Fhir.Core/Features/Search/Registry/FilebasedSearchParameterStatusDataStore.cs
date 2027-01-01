// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Health.Core;
using Microsoft.Health.Fhir.Core.Data;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Models;
using Newtonsoft.Json;

namespace Microsoft.Health.Fhir.Core.Features.Search.Registry
{
    public class FilebasedSearchParameterStatusDataStore : ISearchParameterStatusDataStore
    {
        private readonly ISearchParameterDefinitionManager _searchParameterDefinitionManager;
        private readonly IModelInfoProvider _modelInfoProvider;
        private ResourceSearchParameterStatus[] _statusResults;

        public FilebasedSearchParameterStatusDataStore(
            ISearchParameterDefinitionManager searchParameterDefinitionManager,
            IModelInfoProvider modelInfoProvider)
        {
            EnsureArg.IsNotNull(searchParameterDefinitionManager, nameof(searchParameterDefinitionManager));

            _searchParameterDefinitionManager = searchParameterDefinitionManager;
            _modelInfoProvider = modelInfoProvider;
        }

        public delegate ISearchParameterStatusDataStore Resolver();

        public string SearchParamCacheUpdateProcessName => null;

        public async Task TryLogEvent(string process, string status, string text, DateTime? startDate, CancellationToken cancellationToken)
        {
            await Task.CompletedTask; // noop
        }

        public async Task TryLogCacheUpdateProof(string process, string text, CancellationToken cancellationToken)
        {
            await Task.CompletedTask; // noop
        }

        public Task InvalidateCacheUpdateProof(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task<IReadOnlyCollection<ResourceSearchParameterStatus>> GetSearchParameterStatuses(CancellationToken cancellationToken, DateTimeOffset? startLastUpdated = null)
        {
            if (_statusResults == null)
            {
                await using Stream stream = _modelInfoProvider.OpenVersionedFileStream("unsupported-search-parameters.json");
                using var reader = new StreamReader(stream);
#pragma warning disable CA2016
                var content = await reader.ReadToEndAsync();
#pragma warning restore CA2016
                UnsupportedSearchParameters unsupportedParams = JsonConvert.DeserializeObject<UnsupportedSearchParameters>(content);

                // Loads unsupported parameters
                var support = unsupportedParams.Unsupported
                    .Select(x => new ResourceSearchParameterStatus
                    {
                        Uri = x,
                        Status = SearchParameterStatus.Unsupported,
                        LastUpdated = Clock.UtcNow,
                    })
                    .Concat(unsupportedParams.PartialSupport
                        .Select(x => new ResourceSearchParameterStatus
                        {
                            Uri = x,
                            Status = SearchParameterStatus.Enabled,
                            IsPartiallySupported = true,
                            LastUpdated = Clock.UtcNow,
                        }))
                    .ToDictionary(x => x.Uri);

                // Merge with supported list
                _statusResults = _searchParameterDefinitionManager.AllSearchParameters
                    .Where(x => !support.ContainsKey(x.Url))
                    .Select(x => new ResourceSearchParameterStatus
                    {
                        Uri = x.Url,
                        Status = SearchParameterStatus.Enabled,
                        LastUpdated = Clock.UtcNow,
                    })
                    .Concat(support.Values)
                    .ToArray();
            }

            return _statusResults;
        }

        public Task UpsertStatuses(IReadOnlyList<ResourceSearchParameterStatus> statuses, CancellationToken cancellationToken, long? reindexId = null)
        {
            // File based registry does not persist runtime updates
            return Task.CompletedTask;
        }

        public void SyncStatuses(IReadOnlyCollection<ResourceSearchParameterStatus> statuses)
        {
            // Do nothing. This is only required for SQL.
        }

        public Task<CacheConsistencyResult> CheckCacheConsistencyAsync(DateTime updateEventsSince, DateTime activeHostsSince, CancellationToken cancellationToken, string updateProcess = null)
        {
            throw new NotSupportedException("Cache sync is not supported for file-based storage.");
        }

        public async Task<DateTimeOffset> GetMaxLastUpdatedAsync(CancellationToken cancellationToken)
        {
            // Get all statuses to find the max LastUpdated
            var statuses = await GetSearchParameterStatuses(cancellationToken);

            if (!statuses.Any())
            {
                return DateTimeOffset.MinValue;
            }

            return statuses.Max(s => s.LastUpdated);
        }
    }
}
