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
using EnsureThat.Enforcers;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.Rest;
using Hl7.Fhir.Utility;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Reindex;
using Microsoft.Health.Fhir.Core.Features.Operations.Reindex.Models;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.Registration;
using Microsoft.Health.Fhir.Core.UnitTests.Extensions;
using Microsoft.Health.Fhir.Core.UnitTests.Features.Search;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.JobManagement;
using Microsoft.Health.JobManagement.UnitTests;
using Microsoft.Health.Test.Utilities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Operations.Reindex
{
    [CollectionDefinition("ReindexOrchestratorJobTests")]
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.IndexAndReindex)]
    public class ReindexOrchestratorJobTests
    {
        private readonly ISearchService _searchService = Substitute.For<ISearchService>();
        private readonly CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();
        private readonly ISearchParameterStatusManager _searchParameterStatusManager;
        private readonly ISearchParameterDefinitionManager _searchDefinitionManager;
        private readonly ISearchParameterOperations _searchParameterOperations;
        private readonly IQueueClient _queueClient;
        private readonly CancellationToken _cancellationToken;

        public ReindexOrchestratorJobTests()
        {
            // Configure cancellation token source with 1 minute timeout
            _cancellationTokenSource.CancelAfter(TimeSpan.FromMinutes(1));
            _cancellationToken = _cancellationTokenSource.Token;

            _searchDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
            _searchParameterStatusManager = Substitute.For<ISearchParameterStatusManager>();
            _searchParameterOperations = Substitute.For<ISearchParameterOperations>();
            _searchDefinitionManager.AllSearchParameters.Returns(new List<SearchParameterInfo>());
            _searchParameterStatusManager.GetAllSearchParameterStatuses(Arg.Any<CancellationToken>())
                .Returns(new List<ResourceSearchParameterStatus>());
            _searchParameterStatusManager.CheckCacheConsistencyAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                .Returns(new CacheConsistencyResult { IsConsistent = true, ActiveHosts = 1, ConvergedHosts = 1 });

            // Mock GetSearchParametersByUrlsAsync for cleanup logic - return empty dictionary by default
            // (meaning resources don't exist, so PendingDelete params should be marked Deleted)
            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new Dictionary<string, ITypedElement>()));

            // Mock DeleteSearchParameterResourceAsync to support PendingDelete -> Deleted flow
            _searchParameterOperations.DeleteSearchParameterResourceAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);

            _searchService.GetUsedResourceTypes(Arg.Any<CancellationToken>())
                .Returns(new List<string> { "Patient", "Observation", "Condition" });

            _searchDefinitionManager
                .GetDerivedResourceTypes(Arg.Any<IReadOnlyCollection<string>>())
                .Returns(callInfo =>
                {
                    var input = callInfo.ArgAt<IReadOnlyCollection<string>>(0);
                    return input?.ToList() ?? new List<string>();
                });

            // Initialize a fresh queue client for each test
            _queueClient = new TestQueueClient();
        }

        private void Dispose()
        {
            // Clean up the queue client if it's a TestQueueClient
            if (_queueClient is TestQueueClient testQueueClient)
            {
                testQueueClient.ClearJobs();
            }

            _cancellationTokenSource?.Dispose();
        }

        private ReindexOrchestratorJob CreateReindexOrchestratorJob(bool isSql = true)
        {
            IFhirRuntimeConfiguration runtimeConfig = isSql
                ? new AzureHealthDataServicesRuntimeConfiguration()
                : new AzureApiForFhirRuntimeConfiguration();

            var coreFeatureConfig = Substitute.For<IOptions<CoreFeatureConfiguration>>();
            coreFeatureConfig.Value.Returns(new CoreFeatureConfiguration { SearchParameterCacheRefreshIntervalSeconds = 1 });

            var operationsConfig = Substitute.For<IOptions<OperationsConfiguration>>();
            operationsConfig.Value.Returns(new OperationsConfiguration { Reindex = new ReindexJobConfiguration { CacheUpdateMaxWaitMultiplier = 1, JobsPollingIntervalSec = 1, CacheRefreshWaitMultiplier = 0 } });

            return new ReindexOrchestratorJob(
                _queueClient,
                _searchService.CreateMockScopeProvider(),
                _searchDefinitionManager,
                _searchParameterStatusManager,
                _searchParameterOperations,
                runtimeConfig,
                NullLoggerFactory.Instance,
                coreFeatureConfig,
                operationsConfig);
        }

        private async Task<JobInfo> CreateReindexJobRecord(int maxResourcePerQuery = 100)
        {
            var jobRecord = new ReindexJobRecord(maxResourcePerQuery);

            // Enqueue the orchestrator job through the queue client
            var orchestratorJobs = await _queueClient.EnqueueAsync(
                (byte)QueueType.Reindex,
                new[] { JsonConvert.SerializeObject(jobRecord) },
                groupId: 0,
                forceOneActiveJobGroup: false,
                _cancellationToken);

            // Return the enqueued job with Running status
            var jobInfo = orchestratorJobs.First();
            jobInfo.Status = JobStatus.Running;
            jobInfo.StartDate = DateTime.UtcNow;

            return jobInfo;
        }

        private SearchResult CreateSearchResult(
            int resourceCount = 1,
            string continuationToken = null,
            long startSurrogateId = 1,
            long endSurrogateId = 1000,
            string resourceType = "Patient")
        {
            var resultList = new List<SearchResultEntry>();

            for (var i = 0; i < resourceCount; i++)
            {
                var wrapper = Substitute.For<ResourceWrapper>();
                var propertyInfo = wrapper.GetType().GetProperty("ResourceTypeName");
                propertyInfo?.SetValue(wrapper, resourceType);

                var entry = new SearchResultEntry(wrapper);
                resultList.Add(entry);
            }

            var searchResult = new SearchResult(resultList, continuationToken, null, new List<Tuple<string, string>>());
            searchResult.MaxResourceSurrogateId = endSurrogateId;
            searchResult.TotalCount = resourceCount;
            searchResult.ReindexResult = new SearchResultReindex
            {
                Count = resourceCount,
                StartResourceSurrogateId = startSurrogateId,
                EndResourceSurrogateId = endSurrogateId,
            };
            return searchResult;
        }

        private SearchParameterInfo CreateSearchParameterInfo(
            string url = "http://hl7.org/fhir/SearchParameter/Patient-name",
            List<string> baseResourceTypes = null,
            string resourceType = "Patient")
        {
            baseResourceTypes ??= new List<string> { resourceType };

            return new SearchParameterInfo(
                resourceType,
                "name",
                ValueSets.SearchParamType.String,
                url: new Uri(url),
                baseResourceTypes: baseResourceTypes)
            {
                IsSearchable = true,
                SearchParameterStatus = SearchParameterStatus.Supported,
            };
        }

        /// <summary>
        /// Sets up the GetSurrogateIdRanges mock to return ranges only on the first call (when startId is less than or equal to rangeEnd).
        /// This simulates the batched behavior where subsequent calls with advanced startId return empty.
        /// </summary>
        private void SetupGetSurrogateIdRangesMock(long rangeStart = 1, long rangeEnd = 10, string resourceType = null, int count = 1)
        {
            if (resourceType != null)
            {
                _searchService.GetSurrogateIdRanges(
                    resourceType,
                    Arg.Any<long>(),
                    Arg.Any<long>(),
                    Arg.Any<int>(),
                    Arg.Any<int>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>())
                    .Returns(callInfo =>
                    {
                        var startId = callInfo.ArgAt<long>(1);
                        if (startId <= rangeEnd)
                        {
                            return Task.FromResult<IReadOnlyList<(long StartId, long EndId, int Count)>>(new List<(long StartId, long EndId, int Count)> { (rangeStart, rangeEnd, count) });
                        }

                        return Task.FromResult<IReadOnlyList<(long StartId, long EndId, int Count)>>(new List<(long StartId, long EndId, int Count)>());
                    });
            }
            else
            {
                _searchService.GetSurrogateIdRanges(
                    Arg.Any<string>(),
                    Arg.Any<long>(),
                    Arg.Any<long>(),
                    Arg.Any<int>(),
                    Arg.Any<int>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>())
                    .Returns(callInfo =>
                    {
                        var startId = callInfo.ArgAt<long>(1);
                        if (startId <= rangeEnd)
                        {
                            return Task.FromResult<IReadOnlyList<(long StartId, long EndId, int Count)>>(new List<(long StartId, long EndId, int Count)> { (rangeStart, rangeEnd, count) });
                        }

                        return Task.FromResult<IReadOnlyList<(long StartId, long EndId, int Count)>>(new List<(long StartId, long EndId, int Count)>());
                    });
            }
        }

        private async Task<List<JobInfo>> WaitForJobsAsync(long groupId, TimeSpan timeout, int expectedMinimumJobs = 1)
        {
            var startTime = DateTime.UtcNow;
            var pollInterval = TimeSpan.FromMilliseconds(100);

            while (DateTime.UtcNow - startTime < timeout)
            {
                var jobs = await _queueClient.GetJobByGroupIdAsync((byte)QueueType.Reindex, groupId, true, _cancellationToken);
                var processingJobs = jobs.Where(j => j.Id != groupId).ToList();

                if (processingJobs.Count >= expectedMinimumJobs)
                {
                    return processingJobs;
                }

                await Task.Delay(pollInterval, _cancellationToken);
            }

            // Return whatever jobs we have after timeout
            var finalJobs = await _queueClient.GetJobByGroupIdAsync((byte)QueueType.Reindex, groupId, true, _cancellationToken);
            return finalJobs.Where(j => j.Id != groupId).ToList();
        }

        [Fact]
        public async Task ExecuteAsync_WhenCacheIsNotSynced_ReturnsErrorResult()
        {
            _searchParameterStatusManager.CheckCacheConsistencyAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                .Returns(new CacheConsistencyResult { IsConsistent = false, ActiveHosts = 1, ConvergedHosts = 1 });

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => orchestrator.ExecuteAsync(jobInfo, CancellationToken.None));
            var jobResult = Assert.IsType<ReindexOrchestratorJobResult>(exception.Error);

            // Assert
            Assert.NotNull(jobResult);
            Assert.NotNull(jobResult.Error);
            Assert.Contains(jobResult.Error, e => e.Diagnostics.Contains("Unable to sync search parameter cache"));

            _searchParameterStatusManager.CheckCacheConsistencyAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                .Returns(new CacheConsistencyResult { IsConsistent = true, ActiveHosts = 1, ConvergedHosts = 1 });
        }

        [Fact]
        public async Task ExecuteAsync_WhenCancellationRequested_ThrowsOperationCanceledException()
        {
            // Arrange
            var cancellationTokenSource = new CancellationTokenSource();
            cancellationTokenSource.CancelAfter(10); // Cancel after short delay

            // Make CheckCacheConsistencyAsync block until cancellation, simulating a real wait
            _searchParameterStatusManager.CheckCacheConsistencyAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                .Returns(async callInfo =>
                {
                    var ct = callInfo.ArgAt<CancellationToken>(2);
                    await Task.Delay(Timeout.Infinite, ct);
                    return new CacheConsistencyResult { IsConsistent = true, ActiveHosts = 1, ConvergedHosts = 1 };
                });

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => orchestrator.ExecuteAsync(jobInfo, cancellationTokenSource.Token));

            _searchParameterStatusManager.CheckCacheConsistencyAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                .Returns(new CacheConsistencyResult { IsConsistent = true, ActiveHosts = 1, ConvergedHosts = 1 });
        }

        [Fact]
        public async Task GivenCmkFailure_WhenOrchestratorExecutes_ThenFailureIsCustomerCaused()
        {
            // Arrange
            var failure = new CustomerManagedKeyException("Customer managed key is inaccessible.");
            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(Task.FromException<IReadOnlyCollection<ResourceSearchParameterStatus>>(failure));
            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => orchestrator.ExecuteAsync(jobInfo, _cancellationToken));

            // Assert
            Assert.True(exception.IsCustomerCaused);
            Assert.Same(failure, exception.InnerException);
            var result = Assert.IsType<ReindexOrchestratorJobResult>(exception.Error);
            Assert.Contains(result.Error, issue => issue.Diagnostics == failure.Message);
        }

        [Fact]
        public async Task GivenCallerCancelsDuringSqlCommand_WhenOrchestratorExecutes_ThenJobIsCancelled()
        {
            // Arrange
            using var cancellationTokenSource = new CancellationTokenSource();
            var failure = new InvalidOperationException("Operation cancelled by user.");
            _searchParameterStatusManager.GetAllSearchParameterStatuses(Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    cancellationTokenSource.Cancel();
                    return Task.FromException<IReadOnlyCollection<ResourceSearchParameterStatus>>(failure);
                });
            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => orchestrator.ExecuteAsync(jobInfo, cancellationTokenSource.Token));

            // Assert
            Assert.Same(failure, exception.InnerException);
            Assert.Equal(cancellationTokenSource.Token, exception.CancellationToken);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        [InlineData(null)]
        public async Task GivenWorkerFailure_WhenOrchestratorProcessesResult_ThenClassificationIsPreserved(bool? isCustomerCaused)
        {
            // Arrange
            var parameter = CreateSearchParameterInfo();
            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus>
                {
                    new ResourceSearchParameterStatus { Uri = parameter.Url, Status = SearchParameterStatus.Supported },
                });
            _searchDefinitionManager.TryGetSearchParameter(parameter.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(call =>
                {
                    call[1] = parameter;
                    return true;
                });
            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, ITypedElement> { [parameter.Url.OriginalString] = Substitute.For<ITypedElement>() });
            SetupGetSurrogateIdRangesMock(count: 5, resourceType: "Patient");
            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();
            var execution = orchestrator.ExecuteAsync(jobInfo, _cancellationToken);
            var workers = await WaitForJobsAsync(jobInfo.GroupId, TimeSpan.FromSeconds(10));
            var worker = Assert.Single(workers);
            worker.Status = JobStatus.Failed;
            var workerResult = JObject.Parse("{\"SucceededResourceCount\":2,\"Error\":\"SQL connection failed.\"}");
            if (isCustomerCaused.HasValue)
            {
                workerResult["isCustomerCaused"] = isCustomerCaused.Value;
            }

            worker.Result = workerResult.ToString();
            await _queueClient.CompleteJobAsync(worker, false, _cancellationToken);

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => execution);

            // Assert
            Assert.Equal(isCustomerCaused ?? false, exception.IsCustomerCaused);
            var result = Assert.IsType<ReindexOrchestratorJobResult>(exception.Error);
            Assert.Equal(2, result.SucceededResources);
            Assert.Equal(3, result.FailedResources);
            Assert.Contains(result.Error, issue => issue.Diagnostics.Contains("SQL connection failed.", StringComparison.Ordinal));
        }

        [Fact]
        public async Task ExecuteAsync_WithExceptionInProcessing_ThrowsJobExecutionExceptionWithErrorResult()
        {
            // Arrange
            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(Task.FromException<IReadOnlyCollection<ResourceSearchParameterStatus>>(
                    new InvalidOperationException("Database error")));

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => orchestrator.ExecuteAsync(jobInfo, _cancellationToken));
            var jobResult = Assert.IsType<ReindexOrchestratorJobResult>(exception.Error);

            // Assert
            Assert.NotNull(jobResult);
            Assert.NotNull(jobResult.Error);
            Assert.Contains(jobResult.Error, e => e.Severity == OperationOutcomeConstants.IssueSeverity.Error);
            Assert.False(exception.IsCustomerCaused);
        }

        [Fact]
        public async Task ErrorResultisPresent()
        {
            // Arrange
            var emptyStatus = new ReadOnlyCollection<ResourceSearchParameterStatus>(
                new List<ResourceSearchParameterStatus>());

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(emptyStatus);

            _searchDefinitionManager.TryGetSearchParameter(Arg.Any<string>(), out Arg.Any<SearchParameterInfo>()).Returns(false);

            var jobInfo = await CreateReindexJobRecord();

            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var result = await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);
            var jobResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(result);

            // Assert
            Assert.NotNull(jobResult);
            Assert.True(jobResult.Error.Count == 1, "Should have one error)");
        }

        [Fact]
        public async Task GetDerivedResourceTypes_WithResourceBaseType_ReturnsAllResourceTypes()
        {
            // Arrange - Create a search parameter that applies to the base Resource type
            var searchParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Resource-id",
                baseResourceTypes: new List<string> { KnownResourceTypes.Resource },
                resourceType: KnownResourceTypes.Resource);

            var searchParamStatus = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus });

            _searchDefinitionManager.TryGetSearchParameter(searchParam.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = searchParam;
                    return true;
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var urls = callInfo.ArgAt<IReadOnlyCollection<string>>(0);
                    var result = new Dictionary<string, ITypedElement>();
                    foreach (var url in urls)
                    {
                        if (url == searchParam.Url.OriginalString)
                        {
                            result[url] = Substitute.For<ITypedElement>();
                        }
                    }

                    return Task.FromResult(result);
                });

            // Get all resource types from the model info provider
            var allResourceTypes = ModelInfoProvider.Instance.GetResourceTypeNames().ToList();

            _searchService.GetUsedResourceTypes(Arg.Any<CancellationToken>()).Returns(allResourceTypes);
            _searchDefinitionManager.GetDerivedResourceTypes(Arg.Any<IReadOnlyCollection<string>>()).Returns(allResourceTypes);

            // Set up search results to return data for all resource types
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(x =>
                {
                    // Parse the resource type from the query parameters
                    var queryParams = x.ArgAt<IReadOnlyList<Tuple<string, string>>>(0);
                    var resourceTypeParam = queryParams.FirstOrDefault(p => p.Item1 == KnownQueryParameterNames.Type);
                    var resourceType = resourceTypeParam?.Item2 ?? "Patient";

                    return CreateSearchResult(
                        resourceCount: 10,
                        resourceType: resourceType);
                });

            SetupGetSurrogateIdRangesMock(rangeStart: 1, rangeEnd: 10);

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            _ = orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            // Wait for processing jobs to be created - expect jobs for all resource types
            // Use longer timeout and wait for all types since dictionary iteration order is non-deterministic
            var processingJobs = await WaitForJobsAsync(
                jobInfo.GroupId,
                TimeSpan.FromSeconds(120),
                expectedMinimumJobs: allResourceTypes.Count); // Wait for all resource types

            // Assert
            Assert.True(processingJobs.Count > 0, "Processing jobs should have been created");

            // Get unique resource types from the processing jobs
            var resourceTypesInJobs = processingJobs
                .Select(j => JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(j.Definition))
                .Select(def => def.ResourceType)
                .Distinct()
                .ToList();

            // Verify that a significant number of resource types were included
            // Since Resource is the base type, we should have jobs for MANY resource types
            Assert.True(
                resourceTypesInJobs.Count >= 10,
                $"Should have jobs for at least 10 different resource types when base type is Resource. Found {resourceTypesInJobs.Count}: {string.Join(", ", resourceTypesInJobs)}");

            // Verify that both DomainResource types AND non-DomainResource types are included
            Assert.Contains("Patient", resourceTypesInJobs); // DomainResource descendant
            Assert.Contains("Observation", resourceTypesInJobs); // DomainResource descendant

            // These should be included since Resource is the base type (unlike DomainResource which excludes them)
            var hasAnyNonDomainResource = resourceTypesInJobs.Any(rt =>
                rt == "Binary" || rt == "Bundle" || rt == "Parameters");

            Assert.True(
                hasAnyNonDomainResource,
                $"When base type is Resource, should include non-DomainResource types (Binary, Bundle, Parameters). Found: {string.Join(", ", resourceTypesInJobs)}");

            // Log the actual resource types found
            var expectedResourceTypes = allResourceTypes.Count;
            var foundResourceTypes = resourceTypesInJobs.Count;
        }

        [Fact]
        public async Task GetDerivedResourceTypes_WithDomainResourceBaseType_ReturnsApplicableResourceTypes()
        {
            // Arrange - Create a search parameter that applies to DomainResource
            var searchParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/DomainResource-text",
                baseResourceTypes: new List<string> { KnownResourceTypes.DomainResource },
                resourceType: KnownResourceTypes.DomainResource);

            var searchParamStatus = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus });

            _searchDefinitionManager.TryGetSearchParameter(searchParam.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = searchParam;
                    return true;
                });

            // Mock SearchParameterHashMap for RefreshSearchParameterCache
            var paramHashMap = new Dictionary<string, string> { { "Patient", "patientHash" } };
            _searchDefinitionManager.SearchParameterHashMap
                .Returns(paramHashMap);

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var urls = callInfo.ArgAt<IReadOnlyCollection<string>>(0);
                    var result = new Dictionary<string, ITypedElement>();
                    foreach (var url in urls)
                    {
                        if (url == searchParam.Url.OriginalString)
                        {
                            result[url] = Substitute.For<ITypedElement>();
                        }
                    }

                    return Task.FromResult(result);
                });

            // Set up search results for various resource types
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(x =>
                {
                    // Parse the resource type from the query parameters
                    var queryParams = x.ArgAt<IReadOnlyList<Tuple<string, string>>>(0);
                    var resourceTypeParam = queryParams.FirstOrDefault(p => p.Item1 == KnownQueryParameterNames.Type);
                    var resourceType = resourceTypeParam?.Item2 ?? "Patient";

                    // Return count based on whether it's a DomainResource type
                    var isDomainResourceType = resourceType != "Binary" &&
                                                resourceType != "Bundle" &&
                                                resourceType != "Parameters";

                    return CreateSearchResult(
                        resourceCount: isDomainResourceType ? 10 : 0,
                        resourceType: resourceType);
                });

            SetupGetSurrogateIdRangesMock(rangeStart: 1, rangeEnd: 10);

            // Get the expected DomainResource types (excluding Binary, Bundle, Parameters)
            var allResourceTypes = ModelInfoProvider.Instance.GetResourceTypeNames().ToList();
            var domainResourceTypes = allResourceTypes.Where(rt => rt != "Binary" && rt != "Bundle" && rt != "Parameters").ToList();

            _searchService.GetUsedResourceTypes(Arg.Any<CancellationToken>()).Returns(domainResourceTypes);
            _searchDefinitionManager.GetDerivedResourceTypes(Arg.Any<IReadOnlyCollection<string>>()).Returns(domainResourceTypes);

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            _ = orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            // Wait for processing jobs to be created - wait for all DomainResource types
            // Use longer timeout since dictionary iteration order is non-deterministic
            var processingJobs = await WaitForJobsAsync(
                jobInfo.GroupId,
                TimeSpan.FromSeconds(120),
                expectedMinimumJobs: domainResourceTypes.Count);

            // Assert
            Assert.True(processingJobs.Count > 0, "Processing jobs should have been created");

            // Get unique resource types from the processing jobs
            var resourceTypesInJobs = processingJobs
                .Select(j => JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(j.Definition))
                .Select(def => def.ResourceType)
                .Distinct()
                .ToList();

            // Verify that many DomainResource types were included
            Assert.True(resourceTypesInJobs.Count >= domainResourceTypes.Count - 5, $"Should have jobs for most resource types derived from DomainResource. Found: {resourceTypesInJobs.Count}, Expected at least: {domainResourceTypes.Count - 5}");

            // Verify that non-DomainResource types were excluded
            Assert.DoesNotContain("Binary", resourceTypesInJobs);
            Assert.DoesNotContain("Bundle", resourceTypesInJobs);
            Assert.DoesNotContain("Parameters", resourceTypesInJobs);
        }

        [Fact]
        public async Task GetResourceCountForQueryAsync_WithValidQuery_UsesSurrogateIdRanges()
        {
            // Arrange
            var searchParam = CreateSearchParameterInfo();
            var searchParamStatus = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus });

            _searchDefinitionManager.TryGetSearchParameter(searchParam.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = searchParam;
                    return true;
                });

            _searchDefinitionManager.GetSearchParameters("Patient")
                .Returns(new List<SearchParameterInfo> { searchParam });

            _searchDefinitionManager.GetSearchParameter(searchParam.Url.OriginalString)
                .Returns(searchParam);

            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, ITypedElement> { [searchParam.Url.OriginalString] = Substitute.For<ITypedElement>() });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            // Mock SearchParameterHashMap for RefreshSearchParameterCache
            // IMPORTANT: Return a concrete Dictionary instance, not a mock
            var paramHashMap = new Dictionary<string, string>
            {
                { "Patient", "patientHash" },
                { "Observation", "observationHash" },
                { "Condition", "conditionHash" },
            };

            // Return the concrete dictionary as IReadOnlyDictionary
            _searchDefinitionManager.SearchParameterHashMap
                .Returns(paramHashMap);

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns(callInfo => paramHashMap.TryGetValue(callInfo.ArgAt<string>(0), out var h) ? h : null);

            // Create a search result with 100 resources
            var searchResult = CreateSearchResult(
                resourceCount: 100,
                startSurrogateId: 1,
                endSurrogateId: 100,
                resourceType: "Patient");

            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(searchResult);

            SetupGetSurrogateIdRangesMock(rangeStart: 1, rangeEnd: 100, resourceType: "Patient");

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            _ = orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            // Wait for processing jobs to be created
            var processingJobs = await WaitForJobsAsync(jobInfo.GroupId, TimeSpan.FromSeconds(30), expectedMinimumJobs: 1);

            // Assert - SQL path uses surrogate ID ranges and should not call SearchForReindexAsync for counts
            await _searchService.Received().GetSurrogateIdRanges(
                "Patient",
                Arg.Any<long>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>());

            // Assert - Verify processing jobs were created
            Assert.True(processingJobs.Count > 0, "Processing jobs should have been created based on search results");

            // Assert - Verify the job definitions contain the correct resource counts
            var firstJob = processingJobs.First();
            var jobDef = JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(firstJob.Definition);

            Assert.NotNull(jobDef);
            Assert.Equal("Patient", jobDef.ResourceType);
            Assert.NotNull(jobDef.ResourceCount);
            Assert.True(jobDef.ResourceCount.Count > 0, "Resource count should be greater than 0");
            Assert.Equal(1, jobDef.ResourceCount.StartResourceSurrogateId);
            Assert.Equal(100, jobDef.ResourceCount.EndResourceSurrogateId);

            // Assert - Verify search parameter hash is set
            Assert.NotNull(jobDef.SearchParameterHash);
            Assert.Equal("patientHash", jobDef.SearchParameterHash);
        }

        [Fact]
        public async Task EnqueueQueryProcessingJobsAsync_WithCosmos_CreatesOneProcessingJobPerResourceType()
        {
            var searchParam = CreateSearchParameterInfo();
            var searchParamStatus = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus });
            _searchDefinitionManager.TryGetSearchParameter(searchParam.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = searchParam;
                    return true;
                });
            _searchDefinitionManager.GetSearchParameters("Patient").Returns(new List<SearchParameterInfo> { searchParam });
            _searchDefinitionManager.GetSearchParameter(searchParam.Url.OriginalString).Returns(searchParam);
            _searchService.GetUsedResourceTypes(Arg.Any<CancellationToken>()).Returns(new List<string> { "Patient" });
            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, ITypedElement> { [searchParam.Url.OriginalString] = Substitute.For<ITypedElement>() });
            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>()).Returns("hash");
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(CreateSearchResult(resourceCount: 250));

            var jobInfo = await CreateReindexJobRecord(maxResourcePerQuery: 100);
            var orchestrator = CreateReindexOrchestratorJob(isSql: false);
            var executeTask = orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            var processingJobs = await WaitForJobsAsync(jobInfo.GroupId, TimeSpan.FromSeconds(30), expectedMinimumJobs: 1);
            Assert.Single(processingJobs);

            var processingDefinition = JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(processingJobs[0].Definition);
            Assert.NotNull(processingDefinition);
            Assert.Equal("Patient", processingDefinition.ResourceType);
            Assert.Equal(250, processingDefinition.ResourceCount.Count);
            Assert.Equal(0, processingDefinition.ResourceCount.StartResourceSurrogateId);
            Assert.Equal(0, processingDefinition.ResourceCount.EndResourceSurrogateId);

            processingJobs[0].Status = JobStatus.Completed;
            processingJobs[0].Result = JsonConvert.SerializeObject(new ReindexProcessingJobResult
            {
                SucceededResourceCount = processingDefinition.ResourceCount.Count,
            });
            await _queueClient.CompleteJobAsync(processingJobs[0], false, _cancellationToken);

            var result = await executeTask;
            var orchestratorResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(result);
            Assert.NotNull(orchestratorResult);
            Assert.Equal(250, orchestratorResult.SucceededResources);
            Assert.Equal(0, orchestratorResult.FailedResources);
        }

        [Fact]
        public async Task GivenAProcessingJobCompletedWithWarnings_WhenExecuted_ThenTheWarningsAreReportedWithoutFailingTheJob()
        {
            var searchParam = CreateSearchParameterInfo();
            var searchParamStatus = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus });
            _searchDefinitionManager.TryGetSearchParameter(searchParam.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = searchParam;
                    return true;
                });
            _searchDefinitionManager.GetSearchParameters("Patient").Returns(new List<SearchParameterInfo> { searchParam });
            _searchDefinitionManager.GetSearchParameter(searchParam.Url.OriginalString).Returns(searchParam);
            _searchService.GetUsedResourceTypes(Arg.Any<CancellationToken>()).Returns(new List<string> { "Patient" });
            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, ITypedElement> { [searchParam.Url.OriginalString] = Substitute.For<ITypedElement>() });
            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>()).Returns("hash");
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(CreateSearchResult(resourceCount: 250));

            var jobInfo = await CreateReindexJobRecord(maxResourcePerQuery: 100);
            var orchestrator = CreateReindexOrchestratorJob(isSql: false);
            var executeTask = orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            var processingJobs = await WaitForJobsAsync(jobInfo.GroupId, TimeSpan.FromSeconds(30), expectedMinimumJobs: 1);
            var processingJob = Assert.Single(processingJobs);
            processingJob.Status = JobStatus.Completed;
            processingJob.Result = JsonConvert.SerializeObject(new ReindexProcessingJobResult
            {
                SucceededResourceCount = 250,

                // 103 distinct warnings, two of them repeated: 100 are listed and the 3 other distinct ones are counted once.
                Warnings = Enumerable.Range(0, ReindexProcessingJobResult.MaxWarnings + 3).Select(i => $"warning {i}").Concat(new[] { "warning 0", "warning 102" }).ToList(),
            });
            await _queueClient.CompleteJobAsync(processingJob, false, _cancellationToken);

            var orchestratorResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(await executeTask);

            Assert.Equal(250, orchestratorResult.SucceededResources);
            Assert.Equal(0, orchestratorResult.FailedResources);
            Assert.All(orchestratorResult.Error, e => Assert.Equal(OperationOutcomeConstants.IssueSeverity.Warning, e.Severity));
            Assert.Equal(
                Enumerable.Range(0, ReindexProcessingJobResult.MaxWarnings).Select(i => $"warning {i}").Append(string.Format(Core.Resources.ReindexWarningsOmitted, 3)).OrderBy(d => d),
                orchestratorResult.Error.Select(e => e.Diagnostics).OrderBy(d => d));
        }

        [Fact]
        public async Task EnqueueQueryProcessingJobsAsync_WithCosmosExistingProcessingJob_ReusesJobWithoutCreatingDuplicate()
        {
            var searchParam = CreateSearchParameterInfo();
            var searchParamStatus = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus });
            _searchDefinitionManager.TryGetSearchParameter(searchParam.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = searchParam;
                    return true;
                });
            _searchDefinitionManager.GetSearchParameters("Patient").Returns(new List<SearchParameterInfo> { searchParam });
            _searchDefinitionManager.GetSearchParameter(searchParam.Url.OriginalString).Returns(searchParam);
            _searchService.GetUsedResourceTypes(Arg.Any<CancellationToken>()).Returns(new List<string> { "Patient" });
            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, ITypedElement> { [searchParam.Url.OriginalString] = Substitute.For<ITypedElement>() });
            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>()).Returns("hash");
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(CreateSearchResult(resourceCount: 250));

            var jobInfo = await CreateReindexJobRecord(maxResourcePerQuery: 100);

            var existingProcessingDefinition = new ReindexProcessingJobDefinition
            {
                TypeId = (int)JobType.ReindexProcessing,
                GroupId = jobInfo.GroupId,
                ResourceType = "Patient",
                SearchParameterHash = "hash",
                ResourceCount = new SearchResultReindex
                {
                    Count = 250,
                    StartResourceSurrogateId = 0,
                    EndResourceSurrogateId = 0,
                },
                MaximumNumberOfResourcesPerQuery = 100,
                MaximumNumberOfResourcesPerWrite = 100,
            };

            var existingJobs = await _queueClient.EnqueueAsync(
                (byte)QueueType.Reindex,
                new[] { JsonConvert.SerializeObject(existingProcessingDefinition) },
                jobInfo.GroupId,
                false,
                _cancellationToken);

            var existingProcessingJob = existingJobs.Single();
            existingProcessingJob.Status = JobStatus.Completed;
            existingProcessingJob.Result = JsonConvert.SerializeObject(new ReindexProcessingJobResult
            {
                SucceededResourceCount = 250,
            });
            await _queueClient.CompleteJobAsync(existingProcessingJob, false, _cancellationToken);

            var orchestrator = CreateReindexOrchestratorJob(isSql: false);
            var result = await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            var orchestratorResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(result);
            Assert.NotNull(orchestratorResult);
            Assert.Equal(250, orchestratorResult.SucceededResources);
            Assert.Equal(0, orchestratorResult.FailedResources);

            var jobsAfterExecute = await _queueClient.GetJobByGroupIdAsync((byte)QueueType.Reindex, jobInfo.GroupId, true, _cancellationToken);
            var processingJobs = jobsAfterExecute.Where(job => job.Id != jobInfo.GroupId).ToList();

            Assert.Single(processingJobs);
            Assert.Equal(existingProcessingJob.Id, processingJobs[0].Id);
        }

        [Fact]
        public async Task EnqueueQueryProcessingJobsAsync_WithValidSearchParameters_CreatesProcessingJobsAndResult()
        {
            var searchParam = CreateSearchParameterInfo();
            var searchParamStatus = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus });

            _searchDefinitionManager.TryGetSearchParameter(searchParam.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = searchParam;
                    return true;
                });

            _searchDefinitionManager.GetSearchParameters("Patient")
                .Returns(new List<SearchParameterInfo> { searchParam });

            _searchDefinitionManager.GetSearchParameter(searchParam.Url.OriginalString)
                .Returns(searchParam);

            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var urls = callInfo.ArgAt<IReadOnlyCollection<string>>(0);
                    var result = new Dictionary<string, ITypedElement>();
                    foreach (var url in urls)
                    {
                        if (url == searchParam.Url.OriginalString)
                        {
                            result[url] = Substitute.For<ITypedElement>();
                        }
                    }

                    return Task.FromResult(result);
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            var searchResultWithData = CreateSearchResult(resourceCount: 250);
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(searchResultWithData);

            SetupGetSurrogateIdRangesMock(rangeStart: 1, rangeEnd: 250, resourceType: "Patient", count: 250);

            var paramHashMap = new Dictionary<string, string> { { "Patient", "patientHash" } };
            _searchDefinitionManager.SearchParameterHashMap.Returns(paramHashMap);

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act: Fire off execute asynchronously and complete child jobs to drive result generation
            var executeTask = orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            // Assert: Check that processing jobs were created
            var processingJobs = await WaitForJobsAsync(jobInfo.GroupId, TimeSpan.FromSeconds(30), expectedMinimumJobs: 1);
            Assert.True(processingJobs.Count > 0, "Processing jobs should have been enqueued");

            long expectedSucceededResources = 0;
            foreach (var processingJob in processingJobs)
            {
                var processingDefinition = JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(processingJob.Definition);
                var succeededResourceCount = Math.Max(0, processingDefinition?.ResourceCount?.Count - 1 ?? 0);
                expectedSucceededResources += succeededResourceCount;
                processingJob.Status = JobStatus.Completed;
                processingJob.Result = JsonConvert.SerializeObject(new ReindexProcessingJobResult
                {
                    SucceededResourceCount = succeededResourceCount,
                });
                await _queueClient.CompleteJobAsync(processingJob, false, _cancellationToken);
            }

            var result = await executeTask;
            var orchestratorResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(result);
            Assert.NotNull(orchestratorResult);
            Assert.Equal(expectedSucceededResources, orchestratorResult.SucceededResources);
            Assert.True(orchestratorResult.FailedResources == 0);
        }

        [Fact]
        public async Task UpdateSearchParameterStatus_WithPendingDisableStatus_UpdatesToDisabled()
        {
            // Arrange
            var searchParam = CreateSearchParameterInfo();
            searchParam.SearchParameterStatus = SearchParameterStatus.PendingDisable;
            searchParam.IsSystemDefined = true;
            var searchParamStatus = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam.Url.OriginalString),
                Status = SearchParameterStatus.PendingDisable,
            };

            _searchDefinitionManager.AllSearchParameters.Returns(new List<SearchParameterInfo> { searchParam });

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus });

            _searchDefinitionManager.TryGetSearchParameter(searchParam.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = searchParam;
                    return true;
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            var emptySearchResult = new SearchResult(0, new List<Tuple<string, string>>());
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(emptySearchResult);

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var result = await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);
            var jobResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(result);

            // Assert
            Assert.NotNull(jobResult);
            await _searchParameterStatusManager.Received().UpdateSearchParameterStatusAsync(
                        Arg.Is<IReadOnlyCollection<string>>(l => l.Contains(searchParam.Url.ToString())),
                        SearchParameterStatus.Disabled,
                        Arg.Any<CancellationToken>(),
                        Arg.Any<long?>(),
                        Arg.Any<DateTimeOffset?>());
        }

        [Fact]
        public async Task GivenOrphanedCustomSearchParameters_WhenExecuted_ThenOrphansAreMarkedDeleted()
        {
            // Arrange
            var systemParam = CreateSearchParameterInfo(url: "http://hl7.org/fhir/SearchParameter/Patient-name");
            systemParam.IsSystemDefined = true;

            var customWithResource = CreateSearchParameterInfo(url: "http://test/custom-with-resource");
            var orphanCustom = CreateSearchParameterInfo(url: "http://test/custom-orphan");

            _searchDefinitionManager.AllSearchParameters.Returns(new List<SearchParameterInfo> { systemParam });

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(
                    new List<ResourceSearchParameterStatus>
                    {
                        new ResourceSearchParameterStatus { Uri = systemParam.Url, Status = SearchParameterStatus.Supported, LastUpdated = DateTime.UtcNow },
                        new ResourceSearchParameterStatus { Uri = customWithResource.Url, Status = SearchParameterStatus.Supported, LastUpdated = DateTime.UtcNow },
                        new ResourceSearchParameterStatus { Uri = orphanCustom.Url, Status = SearchParameterStatus.Supported, LastUpdated = DateTime.UtcNow },
                    },
                    new List<ResourceSearchParameterStatus>());

            _searchParameterOperations.GetSearchParametersByUrlsAsync(
                    Arg.Is<IReadOnlyCollection<string>>(urls =>
                        urls.Count == 2 &&
                        urls.Contains(customWithResource.Url.OriginalString) &&
                        urls.Contains(orphanCustom.Url.OriginalString)),
                    Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, ITypedElement>
                {
                    { customWithResource.Url.OriginalString, Substitute.For<ITypedElement>() },
                });

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            // Assert
            await _searchParameterStatusManager.Received(1).UpdateSearchParameterStatusAsync(
                Arg.Is<IReadOnlyCollection<string>>(urls =>
                    urls.Count == 1 &&
                    urls.Contains(orphanCustom.Url.OriginalString)),
                SearchParameterStatus.Deleted,
                Arg.Any<CancellationToken>(),
                Arg.Is<long?>(id => id == jobInfo.Id),
                Arg.Any<DateTimeOffset?>());
        }

        [Fact]
        public async Task GivenAllCustomSearchParametersHaveResources_WhenExecuted_ThenNoOrphansAreMarkedDeleted()
        {
            // Arrange
            var systemParam = CreateSearchParameterInfo(url: "http://hl7.org/fhir/SearchParameter/Patient-name");
            systemParam.IsSystemDefined = true;

            var customOne = CreateSearchParameterInfo(url: "http://test/custom-one");
            var customTwo = CreateSearchParameterInfo(url: "http://test/custom-two");

            _searchDefinitionManager.AllSearchParameters.Returns(new List<SearchParameterInfo> { systemParam });

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(
                    new List<ResourceSearchParameterStatus>
                    {
                        new ResourceSearchParameterStatus { Uri = systemParam.Url, Status = SearchParameterStatus.Supported, LastUpdated = DateTime.UtcNow },
                        new ResourceSearchParameterStatus { Uri = customOne.Url, Status = SearchParameterStatus.Supported, LastUpdated = DateTime.UtcNow },
                        new ResourceSearchParameterStatus { Uri = customTwo.Url, Status = SearchParameterStatus.Supported, LastUpdated = DateTime.UtcNow },
                    },
                    new List<ResourceSearchParameterStatus>());

            _searchParameterOperations.GetSearchParametersByUrlsAsync(
                    Arg.Is<IReadOnlyCollection<string>>(urls =>
                        urls.Count == 2 &&
                        urls.Contains(customOne.Url.OriginalString) &&
                        urls.Contains(customTwo.Url.OriginalString)),
                    Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, ITypedElement>
                {
                    { customOne.Url.OriginalString, Substitute.For<ITypedElement>() },
                    { customTwo.Url.OriginalString, Substitute.For<ITypedElement>() },
                });

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            // Assert
            await _searchParameterStatusManager.DidNotReceive().UpdateSearchParameterStatusAsync(
                Arg.Any<IReadOnlyCollection<string>>(),
                SearchParameterStatus.Deleted,
                Arg.Any<CancellationToken>(),
                Arg.Is<long?>(id => id == jobInfo.Id),
                Arg.Any<DateTimeOffset?>());
        }

        [Fact]
        public async Task GivenOnlySystemSearchParameters_WhenExecuted_ThenSystemSearchParametersAreNotMarkedDeletedAsOrphans()
        {
            // Arrange
            var systemParam = CreateSearchParameterInfo(url: "http://hl7.org/fhir/SearchParameter/Patient-name");
            systemParam.IsSystemDefined = true;

            _searchDefinitionManager.AllSearchParameters.Returns(new List<SearchParameterInfo> { systemParam });

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(
                    new List<ResourceSearchParameterStatus>
                    {
                        new ResourceSearchParameterStatus { Uri = systemParam.Url, Status = SearchParameterStatus.Supported, LastUpdated = DateTime.UtcNow },
                    },
                    new List<ResourceSearchParameterStatus>());

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            // Assert
            await _searchParameterOperations.Received(1).GetSearchParametersByUrlsAsync(
                Arg.Is<IReadOnlyCollection<string>>(urls => urls.Count == 0),
                Arg.Any<CancellationToken>());

            await _searchParameterStatusManager.DidNotReceive().UpdateSearchParameterStatusAsync(
                Arg.Any<IReadOnlyCollection<string>>(),
                SearchParameterStatus.Deleted,
                Arg.Any<CancellationToken>(),
                Arg.Is<long?>(id => id == jobInfo.Id),
                Arg.Any<DateTimeOffset?>());
        }

        [Fact]
        public async Task GivenSupportedLegacyVectorParameter_WhenReindexRuns_ThenNoJobsAreCreatedAndItsStoredStatusIsNotChanged()
        {
            var element = SearchParameterFixtureData.CreateStoredSpecialParameter().ToITypedElement(ModelInfoProvider.Instance);
            var parameter = new SearchParameterInfo(new SearchParameterWrapper(element));
            var url = parameter.Url.OriginalString;
            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new[] { new ResourceSearchParameterStatus { Uri = parameter.Url, Status = SearchParameterStatus.Supported } });
            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), _cancellationToken)
                .Returns(new Dictionary<string, ITypedElement> { [url] = element });
            _searchDefinitionManager.TryGetSearchParameter(url, out Arg.Any<SearchParameterInfo>())
                .Returns(call =>
                {
                    call[1] = parameter;
                    return true;
                });
            var job = await CreateReindexJobRecord();

            var serialized = await CreateReindexOrchestratorJob().ExecuteAsync(job, _cancellationToken);

            var result = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(serialized);
            Assert.Equal(0, result.CreatedJobs);
            Assert.Empty(result.SearchParameterUrls);
            await _searchParameterStatusManager.DidNotReceiveWithAnyArgs().UpdateSearchParameterStatusAsync(default, default, default);
        }

        [Fact]
        public async Task GivenNoSupportedParams_WhenExecuted_ThenJobCompletesWithNoWork()
        {
            // Arrange
            var searchParam = CreateSearchParameterInfo();
            var searchParamStatus = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam.Url.OriginalString),
                Status = SearchParameterStatus.PendingDelete,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus });

            _searchDefinitionManager.TryGetSearchParameter(searchParam.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = searchParam;
                    return true;
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            var emptySearchResult = new SearchResult(0, new List<Tuple<string, string>>());
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(emptySearchResult);

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var result = await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);
            var jobResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(result);

            // Assert
            Assert.NotNull(jobResult);
            await _searchParameterStatusManager.Received().UpdateSearchParameterStatusAsync(
                Arg.Is<List<string>>(l => l.Contains(searchParam.Url.ToString())),
                SearchParameterStatus.Deleted,
                Arg.Any<CancellationToken>(),
                Arg.Any<long?>());
        }

        [Fact]
        public async Task UpdateSearchParameterStatus_WithNullReadySearchParameters_ReturnsEarly()
        {
            // Arrange
            var emptyStatus = new ReadOnlyCollection<ResourceSearchParameterStatus>(
                new List<ResourceSearchParameterStatus>());

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(emptyStatus);

            _searchDefinitionManager.AllSearchParameters
                .Returns(new List<SearchParameterInfo>());

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var result = await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);
            var jobResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(result);

            // Assert
            Assert.NotNull(jobResult);
            await _searchParameterStatusManager.DidNotReceive().UpdateSearchParameterStatusAsync(
                Arg.Any<List<string>>(),
                Arg.Any<SearchParameterStatus>(),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GetValidSearchParameterUrlsForResourceType_WithValidParameters_ReturnsFilteredUrls()
        {
            // Arrange
            var patientNameParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Patient-name",
                baseResourceTypes: new List<string> { "Patient" },
                resourceType: "Patient");

            var patientBirthdateParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Patient-birthdate",
                baseResourceTypes: new List<string> { "Patient" },
                resourceType: "Patient");

            // Create a third parameter that should be filtered OUT
            // (not valid for Patient even though it's in the reindex job)
            var observationCodeParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Observation-code",
                baseResourceTypes: new List<string> { "Observation" },
                resourceType: "Observation");

            var searchParamStatus1 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(patientNameParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            var searchParamStatus2 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(patientBirthdateParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            var searchParamStatus3 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(observationCodeParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus1, searchParamStatus2, searchParamStatus3 });

            // ALL three parameters are in the reindex job
            _searchDefinitionManager.TryGetSearchParameter(Arg.Any<string>(), out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = new[] { patientNameParam, patientBirthdateParam, observationCodeParam }.First(_ => _.Url.OriginalString == (string)callInfo[0]);
                    return true;
                });

            // GetSearchParameters("Patient") returns ONLY the Patient parameters
            // This is the first level of filtering
            _searchDefinitionManager.GetSearchParameters("Patient")
                .Returns(new List<SearchParameterInfo> { patientNameParam, patientBirthdateParam });

            _searchService.GetUsedResourceTypes(Arg.Any<CancellationToken>())
                .Returns(new List<string> { "Patient" });

            _searchDefinitionManager.GetSearchParameter(Arg.Any<string>())
                .Returns(x => x[0] switch
                {
                    "http://hl7.org/fhir/SearchParameter/Patient-name" => patientNameParam,
                    "http://hl7.org/fhir/SearchParameter/Patient-birthdate" => patientBirthdateParam,
                    "http://hl7.org/fhir/SearchParameter/Observation-code" => observationCodeParam,
                    _ => throw new SearchParameterNotSupportedException("Not found"),
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var urls = callInfo.ArgAt<IReadOnlyCollection<string>>(0);
                    var result = new Dictionary<string, ITypedElement>();
                    foreach (var url in urls)
                    {
                        if (url == patientNameParam.Url.OriginalString || url == patientBirthdateParam.Url.OriginalString)
                        {
                            result[url] = Substitute.For<ITypedElement>();
                        }
                    }

                    return Task.FromResult(result);
                });

            var searchResult = CreateSearchResult(resourceCount: 10);
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(searchResult);

            SetupGetSurrogateIdRangesMock(rangeStart: 1, rangeEnd: 10, resourceType: "Patient");

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            _ = orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            // Wait for processing jobs to be created
            var processingJobs = await WaitForJobsAsync(jobInfo.GroupId, TimeSpan.FromSeconds(30), expectedMinimumJobs: 1);

            // Assert - Verify jobs were created
            Assert.True(processingJobs.Count > 0, "Processing jobs should have been created");

            var firstJob = processingJobs.First();
            var jobDef = JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(firstJob.Definition);

            // Assert - Verify the job is for Patient resource type
            Assert.Equal("Patient", jobDef.ResourceType);
        }

        [Fact]
        public async Task CheckJobRecordForAnyWork_WithZeroResources_ReturnsErrorIndicatingNoWork()
        {
            // Arrange
            var emptyStatus = new ReadOnlyCollection<ResourceSearchParameterStatus>(
                new List<ResourceSearchParameterStatus>());

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(emptyStatus);

            _searchDefinitionManager.TryGetSearchParameter(Arg.Any<string>(), out Arg.Any<SearchParameterInfo>()).Returns(false);

            var jobInfo = await CreateReindexJobRecord();

            // Modify the job record to have zero resources
            var jobRecord = JsonConvert.DeserializeObject<ReindexJobRecord>(jobInfo.Definition);
            jobRecord.Count = 0;
            jobRecord.ResourceCounts.Clear();
            jobInfo.Definition = JsonConvert.SerializeObject(jobRecord);

            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var result = await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);
            var jobResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(result);

            Assert.NotNull(jobResult);
            Assert.Equal(0, jobResult.CreatedJobs);
            Assert.Equal(0, jobResult.SucceededResources);
            Assert.NotNull(jobResult.Error);
            Assert.True(jobResult.Error.Count > 0, "Should have at least one error");
            var hasNoWorkError = jobResult.Error.Any(e => e.Diagnostics != null && e.Diagnostics.Contains("no search parameters to reindex", StringComparison.OrdinalIgnoreCase));
            Assert.True(hasNoWorkError, $"Expected error indicating no search parameters to run reindex. Actual errors: {string.Join(", ", jobResult.Error.Select(e => e.Diagnostics))}");
        }

        [Fact]
        public async Task ProcessCompletedJobs_WithFailedJobs_HandlesFailed()
        {
            // Arrange - Create multiple search parameters
            var patientNameParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Patient-name",
                resourceType: "Patient");

            var patientBirthdateParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Patient-birthdate",
                resourceType: "Patient");

            var observationCodeParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Observation-code",
                baseResourceTypes: new List<string> { "Observation" },
                resourceType: "Observation");

            var searchParamStatus1 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(patientNameParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            var searchParamStatus2 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(patientBirthdateParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            var searchParamStatus3 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(observationCodeParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus1, searchParamStatus2, searchParamStatus3 });

            _searchDefinitionManager.TryGetSearchParameter(Arg.Any<string>(), out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = new[] { patientNameParam, patientBirthdateParam, observationCodeParam }.First(_ => _.Url.OriginalString == (string)callInfo[0]);
                    return true;
                });

            _searchDefinitionManager.GetSearchParameters("Patient")
                .Returns(new List<SearchParameterInfo> { patientNameParam, patientBirthdateParam });

            _searchDefinitionManager.GetSearchParameters("Observation")
                .Returns(new List<SearchParameterInfo> { observationCodeParam });

            _searchDefinitionManager.GetSearchParameter(Arg.Any<string>())
                .Returns(x => x[0] switch
                {
                    "http://hl7.org/fhir/SearchParameter/Patient-name" => patientNameParam,
                    "http://hl7.org/fhir/SearchParameter/Patient-birthdate" => patientBirthdateParam,
                    "http://hl7.org/fhir/SearchParameter/Observation-code" => observationCodeParam,
                    _ => throw new SearchParameterNotSupportedException("Not found"),
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var urls = callInfo.ArgAt<IReadOnlyCollection<string>>(0);
                    var result = new Dictionary<string, ITypedElement>();
                    foreach (var url in urls)
                    {
                        if (url == patientNameParam.Url.OriginalString || url == patientBirthdateParam.Url.OriginalString || url == observationCodeParam.Url.OriginalString)
                        {
                            result[url] = Substitute.For<ITypedElement>();
                        }
                    }

                    return Task.FromResult(result);
                });

            // Return different results for different resource types
            _searchService.SearchForReindexAsync(
                Arg.Is<IReadOnlyList<Tuple<string, string>>>(l => l.Any(t => t.Item2 == "Patient")),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(CreateSearchResult(resourceCount: 100, resourceType: "Patient"));

            _searchService.SearchForReindexAsync(
                Arg.Is<IReadOnlyList<Tuple<string, string>>>(l => l.Any(t => t.Item2 == "Observation")),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(CreateSearchResult(resourceCount: 50, resourceType: "Observation"));

            SetupGetSurrogateIdRangesMock(rangeStart: 1, rangeEnd: 100, resourceType: "Patient");
            SetupGetSurrogateIdRangesMock(rangeStart: 1, rangeEnd: 50, resourceType: "Observation");

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act - Start the orchestrator
            _ = orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            // Wait for processing jobs to be created
            var processingJobs = await WaitForJobsAsync(jobInfo.GroupId, TimeSpan.FromSeconds(30), expectedMinimumJobs: 2);

            // Assert - Verify jobs were created
            Assert.True(processingJobs.Count > 0, "Processing jobs should have been created");

            // **SIMULATE JOB FAILURE** - Find and fail Patient jobs specifically
            var patientJobs = processingJobs
                .Where(j =>
                {
                    try
                    {
                        var jobDef = JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(j.Definition);
                        return jobDef.ResourceType == "Patient";
                    }
                    catch (JsonException)
                    {
                        // Skip jobs that can't be deserialized (e.g., orchestrator job)
                        return false;
                    }
                })
                .ToList();

            Assert.True(patientJobs.Count > 0, "Should have at least one Patient processing job to fail");

            var jobToFail = patientJobs.First();

            var jobDef = JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(jobToFail.Definition);

            // Create a failed result
            var failedResult = new ReindexProcessingJobResult
            {
                SucceededResourceCount = 1,
            };

            jobToFail.Status = JobStatus.Failed;
            jobToFail.Result = JsonConvert.SerializeObject(failedResult);

            // Update the job in the queue to mark it as failed
            await _queueClient.CompleteJobAsync(jobToFail, false, _cancellationToken);

            // Wait a bit for the orchestrator to process the failed jobs
            await Task.Delay(TimeSpan.FromSeconds(2), _cancellationToken);

            // Get the updated jobs
            var updatedJobs = await _queueClient.GetJobByGroupIdAsync((byte)QueueType.Reindex, jobInfo.GroupId, true, _cancellationToken);
            var failedJobs = updatedJobs.Where(j => j.Status == JobStatus.Failed && j.Id != jobInfo.Id).ToList();
            var succeededJobs = updatedJobs.Where(j => j.Status == JobStatus.Completed && j.Id != jobInfo.Id).ToList();

            // Assert - Verify failed jobs exist
            Assert.True(failedJobs.Count > 0, "Should have at least one failed job");

            // Assert - Verify the failed job is the one we failed
            var failedJobDef = JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(failedJobs.First().Definition);
            Assert.Equal("Patient", failedJobDef.ResourceType);

            // Assert - Verify search parameters from failed jobs should NOT be marked as ready
            // The orchestrator's ProcessCompletedJobs should:
            // 1. Remove Patient search parameters from the ready list (because Patient job failed)
            // 2. Keep Observation search parameters in the ready list (if Observation jobs succeeded)

            // Verify that Patient search parameters were NOT updated to Enabled
            await _searchParameterStatusManager.DidNotReceive().UpdateSearchParameterStatusAsync(
                Arg.Is<List<string>>(l => l.Contains(patientNameParam.Url.ToString())),
                SearchParameterStatus.Enabled,
                Arg.Any<CancellationToken>());

            await _searchParameterStatusManager.DidNotReceive().UpdateSearchParameterStatusAsync(
                Arg.Is<List<string>>(l => l.Contains(patientBirthdateParam.Url.ToString())),
                SearchParameterStatus.Enabled,
                Arg.Any<CancellationToken>());

            // If we have succeeded Observation jobs, those parameters should be updated
            if (succeededJobs.Any(j =>
            {
                var def = JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(j.Definition);
                return def.ResourceType == "Observation";
            }))
            {
                await _searchParameterStatusManager.Received().UpdateSearchParameterStatusAsync(
                    Arg.Is<List<string>>(l => l.Contains(observationCodeParam.Url.ToString())),
                    SearchParameterStatus.Enabled,
                    Arg.Any<CancellationToken>());
            }

            // Assert - Verify the orchestrator logged the failures
            // The result should contain error information about failed resources
            var orchestratorJob = updatedJobs.FirstOrDefault(j => j.Id == jobInfo.Id);
            if (orchestratorJob?.Result != null)
            {
                var orchestratorResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(orchestratorJob.Result);

                // Failed jobs should be counted in FailedResources
                Assert.Equal(jobDef.ResourceCount.Count - failedResult.SucceededResourceCount, orchestratorResult.FailedResources);

                // Error information should be present
                Assert.NotNull(orchestratorResult.Error);
                Assert.True(orchestratorResult.Error.Count > 0, "Should have error information about failed jobs");
            }
        }

        [Fact]
        public async Task CalculateTotalCount_WithMultipleResourceTypes_CountsAllResources()
        {
            // Create search parameters for multiple resource types
            var patientParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Patient-name",
                resourceType: "Patient");

            var observationParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Observation-code",
                baseResourceTypes: new List<string> { "Observation" },
                resourceType: "Observation");

            var conditionParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Condition-code",
                baseResourceTypes: new List<string> { "Condition" },
                resourceType: "Condition");

            var searchParamStatus1 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(patientParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            var searchParamStatus2 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(observationParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            var searchParamStatus3 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(conditionParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus1, searchParamStatus2, searchParamStatus3 });

            _searchDefinitionManager.TryGetSearchParameter(Arg.Any<string>(), out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = new[] { patientParam, observationParam, conditionParam }.First(_ => _.Url.OriginalString == (string)callInfo[0]);
                    return true;
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            // Return different counts for different resource types
            _searchService.SearchForReindexAsync(
                Arg.Is<IReadOnlyList<Tuple<string, string>>>(l =>
                    l.Any(t => t.Item2 == "Patient")),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(CreateSearchResult(resourceCount: 30, resourceType: "Patient"));

            _searchService.SearchForReindexAsync(
                Arg.Is<IReadOnlyList<Tuple<string, string>>>(l =>
                    l.Any(t => t.Item2 == "Observation")),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(CreateSearchResult(resourceCount: 25, resourceType: "Observation"));

            _searchService.SearchForReindexAsync(
                Arg.Is<IReadOnlyList<Tuple<string, string>>>(l =>
                    l.Any(t => t.Item2 == "Condition")),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(CreateSearchResult(resourceCount: 20, resourceType: "Condition"));

            SetupGetSurrogateIdRangesMock(rangeStart: 1, rangeEnd: 30, resourceType: "Patient", count: 30);
            SetupGetSurrogateIdRangesMock(rangeStart: 1, rangeEnd: 25, resourceType: "Observation", count: 25);
            SetupGetSurrogateIdRangesMock(rangeStart: 1, rangeEnd: 20, resourceType: "Condition", count: 20);

            // Arrange
            var jobRecord = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            _ = orchestrator.ExecuteAsync(jobRecord, _cancellationToken);

            // Assert - Verify the jobs created and their ResourceCount.Count
            var processingJobs = await WaitForJobsAsync(jobRecord.GroupId, TimeSpan.FromSeconds(60), expectedMinimumJobs: 3);

            // Verify processing jobs were created
            Assert.True(processingJobs.Count > 0, "Processing jobs should have been created");

            // Group jobs by resource type and verify counts
            var jobsByResourceType = processingJobs
                .Select(j => JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(j.Definition))
                .GroupBy(def => def.ResourceType)
                .ToDictionary(g => g.Key, g => g.Sum(def => (int)def.ResourceCount.Count));

            // Verify we have jobs for all three resource types
            Assert.True(jobsByResourceType.ContainsKey("Patient"), "Should have Patient jobs");
            Assert.True(jobsByResourceType.ContainsKey("Observation"), "Should have Observation jobs");
            Assert.True(jobsByResourceType.ContainsKey("Condition"), "Should have Condition jobs");

            // Verify each resource type has the correct total count
            Assert.Equal(30, jobsByResourceType["Patient"]);
            Assert.Equal(25, jobsByResourceType["Observation"]);
            Assert.Equal(20, jobsByResourceType["Condition"]);

            // Verify the total matches the sum of all resource types
            var totalFromJobs = jobsByResourceType.Values.Sum();
            Assert.Equal(75, totalFromJobs);
        }

        [Fact]
        public async Task ProcessCompletedJobsAndDetermineReadiness_WithReadyParameters_ReturnsReadyList()
        {
            // Arrange - Create search parameters for Patient
            var patientNameParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Patient-name",
                resourceType: "Patient");

            var patientBirthdateParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Patient-birthdate",
                resourceType: "Patient");

            var searchParamStatus1 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(patientNameParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            var searchParamStatus2 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(patientBirthdateParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus1, searchParamStatus2 });

            _searchDefinitionManager.TryGetSearchParameter(Arg.Any<string>(), out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = new[] { patientNameParam, patientBirthdateParam }.First(_ => _.Url.OriginalString == (string)callInfo[0]);
                    return true;
                });

            _searchDefinitionManager.GetSearchParameters("Patient")
                .Returns(new List<SearchParameterInfo> { patientNameParam, patientBirthdateParam });

            _searchDefinitionManager.GetSearchParameter(Arg.Any<string>())
                .Returns(x => x[0] switch
                {
                    "http://hl7.org/fhir/SearchParameter/Patient-name" => patientNameParam,
                    "http://hl7.org/fhir/SearchParameter/Patient-birthdate" => patientBirthdateParam,
                    _ => throw new SearchParameterNotSupportedException("Not found"),
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var urls = callInfo.ArgAt<IReadOnlyCollection<string>>(0);
                    var result = new Dictionary<string, ITypedElement>();
                    foreach (var url in urls)
                    {
                        if (url == patientNameParam.Url.OriginalString || url == patientBirthdateParam.Url.OriginalString)
                        {
                            result[url] = Substitute.For<ITypedElement>();
                        }
                    }

                    return Task.FromResult(result);
                });

            // Track whether jobs have been marked complete to change mock behavior
            bool jobsCompleted = false;

            // Create search results with actual resources to trigger job creation
            // BUT after jobs complete, return zero resources to simulate successful reindexing
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(callInfo =>
                {
                    // If jobs have been completed, return zero resources (successful reindex)
                    if (jobsCompleted)
                    {
                        return new SearchResult(0, new List<Tuple<string, string>>());
                    }

                    // Otherwise, return resources that need reindexing
                    return CreateSearchResult(resourceCount: 100, resourceType: "Patient");
                });

            SetupGetSurrogateIdRangesMock(rangeStart: 1, rangeEnd: 100, resourceType: "Patient");

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act - Start the orchestrator
            var executeTask = orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            // Wait for processing jobs to be created
            var processingJobs = await WaitForJobsAsync(jobInfo.GroupId, TimeSpan.FromSeconds(30), expectedMinimumJobs: 1);
            Assert.True(processingJobs.Count > 0, "Processing jobs should have been created");

            // Mark all jobs as completed to simulate successful reindexing
            foreach (var job in processingJobs)
            {
                var jobDef = JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(job.Definition);

                var succeededResult = new ReindexProcessingJobResult
                {
                    SucceededResourceCount = (int)jobDef.ResourceCount.Count,
                };

                job.Status = JobStatus.Completed;
                job.Result = JsonConvert.SerializeObject(succeededResult);

                await _queueClient.CompleteJobAsync(job, false, _cancellationToken);
            }

            // Now that jobs are completed, change mock to return zero resources
            // This simulates that reindexing was successful and no resources remain
            jobsCompleted = true;

            // Assert - Verify search parameters were marked as ready (updated to Enabled)
            // Retry every 1 second for up to 15 seconds until the method is called
            var retryCount = 0;
            var maxRetries = 15;
            var retryInterval = TimeSpan.FromSeconds(1);
            var receivedCall = false;

            while (retryCount < maxRetries && !receivedCall)
            {
                try
                {
                    await _searchParameterStatusManager.Received().UpdateSearchParameterStatusAsync(
                        Arg.Is<IReadOnlyCollection<string>>(l =>
                            l.Contains(patientNameParam.Url.ToString()) ||
                            l.Contains(patientBirthdateParam.Url.ToString())),
                        SearchParameterStatus.Enabled,
                        Arg.Any<CancellationToken>(),
                        Arg.Is<long?>(id => id == jobInfo.Id));

                    receivedCall = true;
                }
                catch (NSubstitute.Exceptions.ReceivedCallsException)
                {
                    retryCount++;
                    if (retryCount < maxRetries)
                    {
                        await Task.Delay(retryInterval, _cancellationToken);
                    }
                }
            }

            Assert.True(receivedCall, $"UpdateSearchParameterStatusAsync was not called after {maxRetries} retries over {maxRetries} seconds. The orchestrator may not have processed the completed jobs yet.");

            // Wait for execution to complete
            try
            {
                await executeTask;
            }
            catch (OperationCanceledException)
            {
                // Expected
            }

            // Assert - Verify all jobs completed successfully
            var allJobs = await _queueClient.GetJobByGroupIdAsync((byte)QueueType.Reindex, jobInfo.GroupId, true, _cancellationToken);
            var completedJobs = allJobs.Where(j => j.Status == JobStatus.Completed && j.Id != jobInfo.Id).ToList();

            Assert.True(completedJobs.Count > 0, "Should have completed jobs");
            Assert.All(completedJobs, job =>
            {
                var def = JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(job.Definition);
                var result = JsonConvert.DeserializeObject<ReindexProcessingJobResult>(job.Result);

                Assert.True(result.SucceededResourceCount > 0, "Job should have succeeded resources");
            });

            // Assert - Verify orchestrator result shows success
            var orchestratorJob = allJobs.FirstOrDefault(j => j.Id == jobInfo.Id);
            if (orchestratorJob?.Result != null)
            {
                var orchestratorResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(orchestratorJob.Result);

                Assert.True(orchestratorResult.SucceededResources > 0, "Should have succeeded resources");
                Assert.Equal(0, orchestratorResult.FailedResources);
            }
        }

        [Fact]
        public async Task HandleException_ThrowsJobExecutionExceptionWithError()
        {
            // Arrange
            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(Task.FromException<IReadOnlyCollection<ResourceSearchParameterStatus>>(
                    new SystemException("Critical error")));

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => orchestrator.ExecuteAsync(jobInfo, _cancellationToken));
            var jobResult = Assert.IsType<ReindexOrchestratorJobResult>(exception.Error);

            // Assert
            Assert.NotNull(jobResult);
            Assert.NotNull(jobResult.Error);
            Assert.True(jobResult.Error.Count > 0);
            Assert.Contains(jobResult.Error, e => e.Severity == OperationOutcomeConstants.IssueSeverity.Error);
        }

        [Fact]
        public async Task CreateReindexProcessingJobsAsync_IncludesAllMatchingResourceTypes()
        {
            // Arrange
            var patientParam = CreateSearchParameterInfo(resourceType: "Patient");
            var observationParam = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Observation-code",
                resourceType: "Observation");

            var searchParamStatus1 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(patientParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            var searchParamStatus2 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(observationParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus1, searchParamStatus2 });

            _searchDefinitionManager.TryGetSearchParameter(Arg.Any<string>(), out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = new[] { patientParam, observationParam }.First(_ => _.Url.OriginalString == (string)callInfo[0]);
                    return true;
                });

            _searchDefinitionManager.GetSearchParameters("Patient")
                .Returns(new List<SearchParameterInfo> { patientParam });

            _searchDefinitionManager.GetSearchParameters("Observation")
                .Returns(new List<SearchParameterInfo> { observationParam });

            _searchDefinitionManager.GetSearchParameter(patientParam.Url.OriginalString)
                .Returns(patientParam);

            _searchDefinitionManager.GetSearchParameter(observationParam.Url.OriginalString)
                .Returns(observationParam);

            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var urls = callInfo.ArgAt<IReadOnlyCollection<string>>(0);
                    var result = new Dictionary<string, ITypedElement>();
                    foreach (var url in urls)
                    {
                        if (url == patientParam.Url.OriginalString || url == observationParam.Url.OriginalString)
                        {
                            result[url] = Substitute.For<ITypedElement>();
                        }
                    }

                    return Task.FromResult(result);
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            var searchResultWithData = CreateSearchResult(resourceCount: 250);
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(searchResultWithData);

            var ranges = new List<(long, long, int)>
            {
                (1, 100, 100),
                (101, 200, 100),
                (201, 250, 50),
            };
            _searchService.GetSurrogateIdRanges(
                Arg.Any<string>(),
                Arg.Any<long>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(callInfo =>
                {
                    var startId = callInfo.ArgAt<long>(1);
                    if (startId <= 1)
                    {
                        return Task.FromResult<IReadOnlyList<(long StartId, long EndId, int Count)>>(ranges);
                    }

                    return Task.FromResult<IReadOnlyList<(long StartId, long EndId, int Count)>>(
                        new List<(long StartId, long EndId, int Count)>());
                });

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            _ = orchestrator.ExecuteAsync(jobInfo, _cancellationToken);
            var processingJobs = await WaitForJobsAsync(jobInfo.GroupId, TimeSpan.FromSeconds(30), expectedMinimumJobs: 2);

            foreach (var job in processingJobs)
            {
                var jobDef = JsonConvert.DeserializeObject<ReindexProcessingJobDefinition>(job.Definition);
                Assert.Contains(jobDef.ResourceType, new[] { "Patient", "Observation" });
            }
        }

        [Fact]
        public async Task CreateReindexOrchestratorJobAsync_WithResourceTypesWithZeroCount_MarksParametersAsEnabled()
        {
            // Arrange
            var searchParam = CreateSearchParameterInfo();
            var searchParamStatus = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus });

            _searchDefinitionManager.TryGetSearchParameter(searchParam.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = searchParam;
                    return true;
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            // Return zero count for the search result
            var emptySearchResult = new SearchResult(0, new List<Tuple<string, string>>());
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(emptySearchResult);

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var result = await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);
            var jobResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(result);

            // Assert
            Assert.NotNull(jobResult);

            await _searchParameterStatusManager.Received().UpdateSearchParameterStatusAsync(
                Arg.Any<IReadOnlyCollection<string>>(),
                SearchParameterStatus.Enabled,
                Arg.Any<CancellationToken>(),
                Arg.Is<long?>(id => id == jobInfo.Id));
        }

        [Fact]
        public async Task CreateReindexProcessingJobsAsync_WithCaseVariantSearchParameterUrls_ReturnsBothEntries()
        {
            // Arrange - Test case where we have case-variant SearchParameter URLs with same status
            // Create case-variant URLs (both should be treated separately with potential duplicates)
            var searchParamLowercase = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/searchparameter/patient-name",
                resourceType: "Patient");

            var searchParamMixedCase = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Patient-name",
                resourceType: "Patient");

            var searchParamStatus1 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParamLowercase.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            var searchParamStatus2 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParamMixedCase.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus1, searchParamStatus2 });

            _searchDefinitionManager.TryGetSearchParameter(Arg.Any<string>(), out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = new[] { searchParamLowercase, searchParamMixedCase }.First(_ => _.Url.OriginalString == (string)callInfo[0]);
                    return true;
                });

            _searchDefinitionManager.GetSearchParameters("Patient")
                .Returns(new List<SearchParameterInfo> { searchParamLowercase, searchParamMixedCase });

            _searchDefinitionManager.GetSearchParameter(Arg.Any<string>())
                .Returns(x => x[0] switch
                {
                    "http://hl7.org/fhir/searchparameter/patient-name" => searchParamLowercase,
                    "http://hl7.org/fhir/SearchParameter/Patient-name" => searchParamMixedCase,
                    _ => throw new SearchParameterNotSupportedException("Not found"),
                });

            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, ITypedElement>
                {
                    [searchParamLowercase.Url.OriginalString] = Substitute.For<ITypedElement>(),
                    [searchParamMixedCase.Url.OriginalString] = Substitute.For<ITypedElement>(),
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            var searchResult = CreateSearchResult(resourceCount: 10);
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(searchResult);

            SetupGetSurrogateIdRangesMock(rangeStart: 1, rangeEnd: 10, resourceType: "Patient");

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            _ = orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            var processingJobs = await WaitForJobsAsync(jobInfo.GroupId, TimeSpan.FromSeconds(30), expectedMinimumJobs: 1);

            Assert.True(processingJobs.Count > 0, "Should have created at least one processing job");
        }

        [Fact]
        public async Task CreateReindexProcessingJobsAsync_WithCaseVariantDifferentStatuses_ReturnsBothEntriesWithRespectiveStatuses()
        {
            // Arrange - Test case where we have case variant URLs with different statuses (Supported and PendingDelete)
            // Create case-variant URLs with different statuses
            var searchParamLowercase = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/searchparameter/patient-identifier",
                resourceType: "Patient");

            var searchParamMixedCase = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Patient-Identifier",
                resourceType: "Patient");

            searchParamLowercase.SearchParameterStatus = SearchParameterStatus.Supported;
            searchParamMixedCase.SearchParameterStatus = SearchParameterStatus.PendingDelete;

            var searchParamStatus1 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParamLowercase.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            var searchParamStatus2 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParamMixedCase.Url.OriginalString),
                Status = SearchParameterStatus.PendingDelete,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus1, searchParamStatus2 });

            _searchDefinitionManager.TryGetSearchParameter(Arg.Any<string>(), out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = new[] { searchParamLowercase, searchParamMixedCase }.First(_ => _.Url.OriginalString == (string)callInfo[0]);
                    return true;
                });

            _searchDefinitionManager.GetSearchParameters("Patient")
                .Returns(new List<SearchParameterInfo> { searchParamLowercase, searchParamMixedCase });

            _searchDefinitionManager.GetSearchParameter(Arg.Any<string>())
                .Returns(x => x[0] switch
                {
                    "http://hl7.org/fhir/searchparameter/patient-identifier" => searchParamLowercase,
                    "http://hl7.org/fhir/SearchParameter/Patient-Identifier" => searchParamMixedCase,
                    _ => throw new SearchParameterNotSupportedException("Not found"),
                });

            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, ITypedElement>
                {
                    [searchParamLowercase.Url.OriginalString] = Substitute.For<ITypedElement>(),
                    [searchParamMixedCase.Url.OriginalString] = Substitute.For<ITypedElement>(),
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            var searchResult = CreateSearchResult(resourceCount: 0);
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(searchResult);

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var result = await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);
            var jobResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(result);

            // Assert
            Assert.NotNull(jobResult);
            Assert.NotNull(jobResult.SearchParameterUrls);
            Assert.Contains(searchParamLowercase.Url.ToString(), jobResult.SearchParameterUrls);
            await _searchParameterStatusManager.Received().UpdateSearchParameterStatusAsync(
                        Arg.Is<IReadOnlyCollection<string>>(l => l.Contains(searchParamLowercase.Url.ToString())),
                        SearchParameterStatus.Enabled,
                        Arg.Any<CancellationToken>(),
                        Arg.Is<long?>(id => id == jobInfo.Id));
            await _searchParameterStatusManager.Received().UpdateSearchParameterStatusAsync(
                        Arg.Is<IReadOnlyCollection<string>>(l => l.Contains(searchParamMixedCase.Url.ToString())),
                        SearchParameterStatus.Deleted,
                        Arg.Any<CancellationToken>(),
                        Arg.Is<long?>(id => id == jobInfo.Id));
        }

        [Fact]
        public async Task CreateReindexProcessingJobsAsync_WithMultipleCaseVariantsAndPendingDisable_MaintainsAllVariants()
        {
            // Arrange - Test with PendingDisable status
            var searchParam1 = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/searchparameter/patient-birthdate",
                resourceType: "Patient");

            var searchParam2 = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Patient-BirthDate",
                resourceType: "Patient");

            searchParam1.SearchParameterStatus = SearchParameterStatus.PendingDisable;
            searchParam2.SearchParameterStatus = SearchParameterStatus.PendingDisable;

            var searchParamStatus1 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam1.Url.OriginalString),
                Status = SearchParameterStatus.PendingDisable,
            };

            var searchParamStatus2 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam2.Url.OriginalString),
                Status = SearchParameterStatus.PendingDisable,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus1, searchParamStatus2 });

            _searchDefinitionManager.TryGetSearchParameter(Arg.Any<string>(), out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = new[] { searchParam1, searchParam2 }.First(_ => _.Url.OriginalString == (string)callInfo[0]);
                    return true;
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, ITypedElement>
                {
                    [searchParam1.Url.OriginalString] = Substitute.For<ITypedElement>(),
                    [searchParam2.Url.OriginalString] = Substitute.For<ITypedElement>(),
                });

            var emptySearchResult = new SearchResult(0, new List<Tuple<string, string>>());
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(emptySearchResult);

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var result = await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);
            var jobResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(result);

            // Assert
            Assert.NotNull(jobResult);
            await _searchParameterStatusManager.Received().UpdateSearchParameterStatusAsync(
                        Arg.Is<IReadOnlyCollection<string>>(l => l.Contains(searchParam1.Url.ToString())),
                        SearchParameterStatus.Disabled,
                        Arg.Any<CancellationToken>(),
                        Arg.Is<long?>(id => id == jobInfo.Id));

            await _searchParameterStatusManager.Received().UpdateSearchParameterStatusAsync(
                        Arg.Is<IReadOnlyCollection<string>>(l => l.Contains(searchParam2.Url.ToString())),
                        SearchParameterStatus.Disabled,
                        Arg.Any<CancellationToken>(),
                        Arg.Is<long?>(id => id == jobInfo.Id));
        }

        [Fact]
        public async Task CheckForCompletionAsync_WithCaseVariantUrls_MaintainsBothVariants()
        {
            // Arrange - Simulate completion checking with case variant URLs
            var searchParam1 = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/searchparameter/observation-code",
                resourceType: "Observation");

            var searchParam2 = CreateSearchParameterInfo(
                url: "http://hl7.org/fhir/SearchParameter/Observation-Code",
                resourceType: "Observation");

            var searchParamStatus1 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam1.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            var searchParamStatus2 = new ResourceSearchParameterStatus
            {
                LastUpdated = DateTime.UtcNow,
                Uri = new Uri(searchParam2.Url.OriginalString),
                Status = SearchParameterStatus.Supported,
            };

            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus> { searchParamStatus1, searchParamStatus2 });

            _searchDefinitionManager.AllSearchParameters
                .Returns(new List<SearchParameterInfo> { searchParam1, searchParam2 });

            _searchDefinitionManager.GetSearchParameters("Observation")
                .Returns(new List<SearchParameterInfo> { searchParam1, searchParam2 });

            _searchDefinitionManager.TryGetSearchParameter(searchParam1.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = searchParam1;
                    return true;
                });

            _searchDefinitionManager.TryGetSearchParameter(searchParam2.Url.OriginalString, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[1] = searchParam2;
                    return true;
                });

            _searchParameterOperations.GetSearchParametersByUrlsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, ITypedElement>
                {
                    [searchParam1.Url.OriginalString] = Substitute.For<ITypedElement>(),
                    [searchParam2.Url.OriginalString] = Substitute.For<ITypedElement>(),
                });

            _searchParameterOperations.GetSearchParameterHash(Arg.Any<string>())
                .Returns("hash");

            var searchResult = CreateSearchResult(resourceCount: 100);
            _searchService.SearchForReindexAsync(
                Arg.Any<IReadOnlyList<Tuple<string, string>>>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(searchResult);

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var result = await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);
            var jobResult = JsonConvert.DeserializeObject<ReindexOrchestratorJobResult>(result);

            // Assert
            Assert.NotNull(jobResult);
        }

        [Fact]
        public async Task RefreshSearchParameterCache_WaitsForConfiguredNumberOfCacheRefreshCycles()
        {
            var emptyStatus = new List<ResourceSearchParameterStatus>();
            _searchParameterStatusManager.GetAllSearchParameterStatuses(Arg.Any<CancellationToken>())
                .Returns(emptyStatus);

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            // Act
            var result = await orchestrator.ExecuteAsync(jobInfo, _cancellationToken);

            // Assert - CheckCacheConsistencyAsync should have been called twice (Start and End) with the configured multiplier
            await _searchParameterStatusManager.Received(2).CheckCacheConsistencyAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task CreateReindexProcessingJobsAsync_WhenStatusExistsButDefinitionMissing_ThrowsJobExecutionException()
        {
            var missingUrl = "http://example.org/fhir/SearchParameter/missing-sp";
            _searchParameterStatusManager.GetAllSearchParameterStatuses(_cancellationToken)
                .Returns(new List<ResourceSearchParameterStatus>
                {
                    new ResourceSearchParameterStatus
                    {
                        LastUpdated = DateTime.UtcNow,
                        Uri = new Uri(missingUrl),
                        Status = SearchParameterStatus.Supported,
                    },
                });

            _searchDefinitionManager.TryGetSearchParameter(missingUrl, out Arg.Any<SearchParameterInfo>())
                .Returns(false);

            var jobInfo = await CreateReindexJobRecord();
            var orchestrator = CreateReindexOrchestratorJob();

            var ex = await Assert.ThrowsAsync<JobExecutionException>(() => orchestrator.ExecuteAsync(jobInfo, _cancellationToken));
            var expectedMessage = $"Reindex.GetDefinitionFromCache: url=[{missingUrl}] not found in cache.";

            Assert.Contains(expectedMessage, ex.Message);
            var result = Assert.IsType<ReindexOrchestratorJobResult>(ex.Error);
            Assert.Contains(result.Error, e => e.Diagnostics.Contains(expectedMessage, StringComparison.Ordinal));
        }
    }
}
