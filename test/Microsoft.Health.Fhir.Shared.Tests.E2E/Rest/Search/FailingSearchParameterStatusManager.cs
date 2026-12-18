// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Medino;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Messages.Search;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest.Search
{
    /// <summary>
    /// A status manager replacement that throws when handling
    /// SearchParameterDefinitionManagerInitialized, simulating a status-stage failure.
    /// Other ISearchParameterStatusManager methods are no-ops.
    /// </summary>
    public class FailingSearchParameterStatusManager : ISearchParameterStatusManager, INotificationHandler<SearchParameterDefinitionManagerInitialized>
    {
        public Task HandleAsync(SearchParameterDefinitionManagerInitialized notification, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Simulated status-stage search parameter initialization failure.");

        public Task AddSearchParameterStatusAsync(IReadOnlyCollection<string> searchParamUris, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ApplySearchParameterStatuses(IReadOnlyCollection<ResourceSearchParameterStatus> updatedSearchParameterStatus, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeleteSearchParameterStatusAsync(string url, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyCollection<ResourceSearchParameterStatus>> GetAllSearchParameterStatuses(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyCollection<ResourceSearchParameterStatus>>(Array.Empty<ResourceSearchParameterStatus>());

        public Task UpdateSearchParameterStatusAsync(IReadOnlyCollection<string> searchParameterUris, SearchParameterStatus status, CancellationToken cancellationToken, long? reindexId = null, DateTimeOffset? lastUpdated = null) => Task.CompletedTask;

        public Task<CacheConsistencyResult> CheckCacheConsistencyAsync(DateTime updateEventsSince, DateTime activeHostsSince, CancellationToken cancellationToken, string updateProcess = null) => Task.FromResult(new CacheConsistencyResult());

        public Task TryLogEvent(string process, string status, string text, DateTime? startDate, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task TryLogCacheUpdateProof(string process, string text, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
