// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Hl7.Fhir.Rest;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.JobManagement;

namespace Microsoft.Health.Fhir.Core.Features.Operations.BulkDelete
{
    [JobTypeId((int)JobType.BulkDeleteOrchestrator)]
    public class BulkDeleteOrchestratorJob : IJob
    {
        private readonly IQueueClient _queueClient;
        private readonly IScopeProvider<ISearchService> _searchService;
        private const string OperationCompleted = "Completed";

        public BulkDeleteOrchestratorJob(
            IQueueClient queueClient,
            IScopeProvider<ISearchService> searchService)
        {
            EnsureArg.IsNotNull(queueClient, nameof(queueClient));
            EnsureArg.IsNotNull(searchService, nameof(searchService));

            _queueClient = queueClient;
            _searchService = searchService;
        }

        public async Task<string> ExecuteAsync(JobInfo jobInfo, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(jobInfo, nameof(jobInfo));

            BulkDeleteDefinition definition = jobInfo.DeserializeDefinition<BulkDeleteDefinition>();

            try
            {
                BulkDeleteDefinition processingDefinition = null;

                using var searchService = _searchService.Invoke();
                if (string.IsNullOrEmpty(definition.Type))
                {
                    IReadOnlyList<string> resourceTypes = await searchService.Value.GetUsedResourceTypes(cancellationToken);

                    processingDefinition = await CreateProcessingDefinition(jobInfo, definition, searchService.Value, new List<string>(resourceTypes), cancellationToken);
                }
                else
                {
                    processingDefinition = await CreateProcessingDefinition(jobInfo, definition, searchService.Value, new List<string>() { definition.Type }, cancellationToken);
                }

                // Processing Definition can be null if bulk delete was requested on criteria that didn't match any resources. If there is nothing to delete, just finish the job.
                if (processingDefinition != null)
                {
                    await _queueClient.EnqueueAsync(QueueType.BulkDelete, cancellationToken, jobInfo.GroupId, definitions: processingDefinition);
                }

                return OperationCompleted;
            }
            catch (Exception ex) when (ex.IsCustomerCaused())
            {
                var result = new BulkDeleteResult();
                result.Issues.Add(ex.Message);
                throw new JobExecutionException(ex.Message, result, ex, isCustomerCaused: true);
            }
        }

        // Creates a bulk delete processing job.
        // Each processing job only deletes one resource type, but it contains a comma seperated list of all resource types to be deleted. Once one type is deleted it will start a new job to delete the next one.
        internal static async Task<BulkDeleteDefinition> CreateProcessingDefinition(JobInfo jobInfo, BulkDeleteDefinition baseDefinition, ISearchService searchService, IList<string> resourceTypes, CancellationToken cancellationToken)
        {
            var createDate = new PartialDateTime(new DateTimeOffset(jobInfo.CreateDate, TimeSpan.Zero));
            var searchParameters = new List<Tuple<string, string>>()
                {
                    new Tuple<string, string>(KnownQueryParameterNames.LastUpdated, $"lt{createDate}"),
                };

            if (baseDefinition.SearchParameters != null)
            {
                searchParameters.AddRange(baseDefinition.SearchParameters);
            }

            // Only need to know whether at least one resource matches; asking for a single result lets SQL stop at the first match
            // instead of counting every matching row (count_big over large data sets can exceed the SQL command timeout).
            var existenceSearchParameters = new List<Tuple<string, string>>(searchParameters);
            existenceSearchParameters.Add(new Tuple<string, string>(KnownQueryParameterNames.Count, "1"));

            while (resourceTypes.Count > 0)
            {
                SearchResult searchResult = await searchService.SearchAsync(resourceTypes[0], existenceSearchParameters, cancellationToken, resourceVersionTypes: baseDefinition.VersionType);

                if (!searchResult.Results.Any())
                {
                    resourceTypes.RemoveAt(0);
                    continue;
                }

                string resourceType = resourceTypes.JoinByOrSeparator();

                return new BulkDeleteDefinition(
                    JobType.BulkDeleteProcessing,
                    baseDefinition.DeleteOperation,
                    resourceType,
                    searchParameters,
                    baseDefinition.ExcludedResourceTypes,
                    baseDefinition.Url,
                    baseDefinition.BaseUrl,
                    baseDefinition.ParentRequestId,
                    baseDefinition.VersionType,
                    baseDefinition.RemoveReferences,
                    baseDefinition.AllowProfileResourceModification);
            }

            return null;
        }
    }
}
