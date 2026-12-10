// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Medino;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Export;
using Microsoft.Health.Fhir.Core.Features.Operations.Export.Models;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Extensions;
using Microsoft.Health.Fhir.Scoping;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.JobManagement;
using Microsoft.Health.JobManagement.UnitTests;
using Microsoft.Health.Test.Utilities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Operations.Export
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Export)]
    public class ExportProcessingJobTests
    {
        private readonly string _progressToken = "progress token";

        private static IScopeProvider<ISearchService> CreateMockSearchServiceFactory()
        {
            var searchService = Substitute.For<ISearchService>();
            var scoped = Substitute.For<IScoped<ISearchService>>();
            scoped.Value.Returns(searchService);
            return scoped.CreateMockScopeProviderFromScoped();
        }

        [Fact]
        public async Task GivenAnExportJob_WhenItSucceeds_ThenOutputsAreInTheResult()
        {
            var expectedResults = GenerateJobRecord(OperationStatus.Completed);

            var processingJob = new ExportProcessingJob(MakeMockJob, CreateMockSearchServiceFactory(), new TestQueueClient(), Substitute.For<IMediator>(), new NullLogger<ExportProcessingJob>());
            var taskResult = await processingJob.ExecuteAsync(GenerateJobInfo(expectedResults), CancellationToken.None);
            Assert.Equal(expectedResults, taskResult);
        }

        [Fact]
        public async Task GivenAnExportJob_WhenItFails_ThenAnExceptionIsThrown()
        {
            var exceptionMessage = "Test job failed";
            var expectedResults = GenerateJobRecord(OperationStatus.Failed, exceptionMessage);

            var processingJob = new ExportProcessingJob(new Func<IExportJobTask>(MakeMockJob), CreateMockSearchServiceFactory(), new TestQueueClient(), Substitute.For<IMediator>(), new NullLogger<ExportProcessingJob>());
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => processingJob.ExecuteAsync(GenerateJobInfo(expectedResults), CancellationToken.None));
            Assert.Equal(exceptionMessage, exception.Message);
        }

        [Fact]
        public async Task GivenAnExportJob_WhenItIsCancelled_ThenAnExceptionIsThrown()
        {
            var expectedResults = GenerateJobRecord(OperationStatus.Canceled);

            var processingJob = new ExportProcessingJob(new Func<IExportJobTask>(MakeMockJob), CreateMockSearchServiceFactory(), new TestQueueClient(), Substitute.For<IMediator>(), new NullLogger<ExportProcessingJob>());
            await Assert.ThrowsAsync<OperationCanceledException>(() => processingJob.ExecuteAsync(GenerateJobInfo(expectedResults), CancellationToken.None));
        }

        [Theory]
        [InlineData(null)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenSerializedFailureDetails_WhenExportProcessingExecutes_ThenFailureClassificationIsPreserved(bool? isCustomerCaused)
        {
            // Arrange
            var record = JObject.Parse(GenerateJobRecord(OperationStatus.Failed, "Export failed."));
            if (isCustomerCaused.HasValue)
            {
                record["failureDetails"]["isCustomerCaused"] = isCustomerCaused.Value;
            }

            var processingJob = new ExportProcessingJob(MakeMockJob, CreateMockSearchServiceFactory(), new TestQueueClient(), Substitute.For<IMediator>(), NullLogger<ExportProcessingJob>.Instance);

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => processingJob.ExecuteAsync(GenerateJobInfo(record.ToString()), CancellationToken.None));

            // Assert
            Assert.Equal(isCustomerCaused ?? false, exception.IsCustomerCaused);
            var serializedResult = JObject.Parse(JsonConvert.SerializeObject(exception.Error));
            if (isCustomerCaused == true)
            {
                Assert.True(serializedResult["failureDetails"]["isCustomerCaused"].Value<bool>());
            }
            else
            {
                Assert.Null(serializedResult["failureDetails"]["isCustomerCaused"]);
            }
        }

        [Theory]
        [InlineData(OperationStatus.Queued)]
        [InlineData(OperationStatus.Running)]
        public async Task GivenAnExportJob_WhenItFinishesInANonTerminalState_ThenAnExceptionIsThrown(OperationStatus status)
        {
            var expectedResults = GenerateJobRecord(status);

            var processingJob = new ExportProcessingJob(new Func<IExportJobTask>(MakeMockJobThatReturnsImmediately), CreateMockSearchServiceFactory(), new TestQueueClient(), Substitute.For<IMediator>(), new NullLogger<ExportProcessingJob>());
            await Assert.ThrowsAsync<JobExecutionException>(() => processingJob.ExecuteAsync(GenerateJobInfo(expectedResults), CancellationToken.None));
        }

        [Fact]
        public async Task GivenAnExportJob_WhenItFinishesAPageOfResults_ThenANewProgressJobIsQueued()
        {
            var expectedResults = GenerateJobRecord(OperationStatus.Running);

            var queueClient = new TestQueueClient();
            var processingJob = new ExportProcessingJob(MakeMockJobWithProgressUpdate, CreateMockSearchServiceFactory(), queueClient, Substitute.For<IMediator>(), new NullLogger<ExportProcessingJob>());
            await processingJob.ExecuteAsync(GenerateJobInfo(expectedResults), CancellationToken.None);

            Assert.Single(queueClient.JobInfos);
            Assert.Contains(_progressToken, queueClient.JobInfos[0].Definition);
        }

        [Fact]
        public async Task GivenAnExportJob_WhenItFinishesAPageOfResultsAndAFollowupJobExists_ThenANewProgressJobIsNotQueued()
        {
            var expectedResults = GenerateJobRecord(OperationStatus.Running);

            var queueClient = new TestQueueClient();
            var processingJob = new ExportProcessingJob(MakeMockJobWithProgressUpdate, CreateMockSearchServiceFactory(), queueClient, Substitute.For<IMediator>(), new NullLogger<ExportProcessingJob>());

            var runningJob = GenerateJobInfo(expectedResults);
            var followUpJob = GenerateJobInfo(expectedResults);
            followUpJob.Id = runningJob.Id + 1;
            queueClient.JobInfos.Add(followUpJob);

            await processingJob.ExecuteAsync(runningJob, CancellationToken.None);

            Assert.Single(queueClient.JobInfos);
            Assert.DoesNotContain(_progressToken, queueClient.JobInfos[0].Definition);
            Assert.Equal(followUpJob, queueClient.JobInfos[0]);
        }

        [Theory]
        [InlineData("Patient", "Observation", null, null)]
        [InlineData(null, null, "range1", "range2")]
        public async Task GivenAnExportJob_WhenItFinishesAPageAndNewerParallelJobExists_ThenANewProgressJobIsQueued(string testRunningJobResourceType, string laterParallelJobResourceType, string testRunningJobFeedRange, string laterParallelJobFeedRange)
        {
            var queueClient = new TestQueueClient();
            var processingJob = new ExportProcessingJob(MakeMockJobWithProgressUpdate, CreateMockSearchServiceFactory(), queueClient, Substitute.For<IMediator>(), new NullLogger<ExportProcessingJob>());

            // Note: Feed ranges are different which means testRunningJob should queue the next job even though.
            var testRunningJob = GenerateJobInfo(GenerateJobRecord(OperationStatus.Running, resourceType: testRunningJobResourceType, feedRange: testRunningJobFeedRange));
            var laterParallelRunningJob = GenerateJobInfo(GenerateJobRecord(OperationStatus.Running, resourceType: laterParallelJobResourceType, feedRange: laterParallelJobFeedRange));

            testRunningJob.Id = 1;
            laterParallelRunningJob.Id = 2;
            queueClient.JobInfos.Add(laterParallelRunningJob);

            await processingJob.ExecuteAsync(testRunningJob, CancellationToken.None);

            Assert.True(queueClient.JobInfos.Count == 2); // laterParallelRunningJob + follow up job for testRunningJob.
            Assert.Equal(laterParallelRunningJob, queueClient.JobInfos[0]);

            var followUpJobDefinition = queueClient.JobInfos[1].DeserializeDefinition<ExportJobRecord>();

            Assert.Equal(testRunningJobResourceType, followUpJobDefinition.ResourceType);
            Assert.Equal(testRunningJobFeedRange, followUpJobDefinition.FeedRange);
            Assert.Contains(_progressToken, queueClient.JobInfos[1].Definition); // This is a follow up job, not our orig testRunningJob.
        }

        [Theory]
        [InlineData(JobStatus.Cancelled, false)]
        [InlineData(JobStatus.Running, true)]
        public async Task GivenAnExportJob_WhenItFinishesAPageOfResultAndCanceledGroupJobInQueue_ThenANewProgressJobIsNotQueued(JobStatus existingJobStatus, bool cancellationRequested)
        {
            var queueClient = new TestQueueClient();
            var processingJob = new ExportProcessingJob(MakeMockJobWithProgressUpdate, CreateMockSearchServiceFactory(), queueClient, Substitute.For<IMediator>(), new NullLogger<ExportProcessingJob>());

            var runningJob = GenerateJobInfo(GenerateJobRecord(OperationStatus.Running));

            var existingCanceledJob = GenerateJobInfo(GenerateJobRecord(OperationStatus.Running));
            existingCanceledJob.Id = runningJob.Id - 1;
            existingCanceledJob.Status = existingJobStatus;
            existingCanceledJob.CancelRequested = cancellationRequested;
            queueClient.JobInfos.Add(existingCanceledJob);

            await processingJob.ExecuteAsync(runningJob, CancellationToken.None);

            Assert.True(queueClient.JobInfos.Count == 1);
            Assert.DoesNotContain(_progressToken, queueClient.JobInfos[0].Definition);
            Assert.Equal(existingCanceledJob, queueClient.JobInfos[0]);
        }

        private string GenerateJobRecord(OperationStatus status, string failureReason = null, string resourceType = null, string feedRange = null, string startSurrogateId = null, string endSurrogateId = null, ExportJobType exportJobType = ExportJobType.All, string groupId = null, uint maximumNumberOfResourcesPerQuery = 100)
        {
            var record = new ExportJobRecord(
                requestUri: new Uri("https://localhost/ExportJob/"),
                exportType: exportJobType,
                exportFormat: ExportFormatTags.ResourceName,
                resourceType: resourceType,
                filters: null,
                hash: "hash",
                rollingFileSizeInMB: 0,
                feedRange: feedRange,
                groupId: groupId,
                maximumNumberOfResourcesPerQuery: maximumNumberOfResourcesPerQuery);
            record.Status = status;
            if (failureReason != null)
            {
                record.FailureDetails = new JobFailureDetails(failureReason, HttpStatusCode.InternalServerError);
            }

            if (startSurrogateId != null)
            {
                record.StartSurrogateId = startSurrogateId;
            }

            if (endSurrogateId != null)
            {
                record.EndSurrogateId = endSurrogateId;
            }

            record.Id = string.Empty;
            return JsonConvert.SerializeObject(record);
        }

        private JobInfo GenerateJobInfo(string record)
        {
            var info = new JobInfo();
            info.Id = RandomNumberGenerator.GetInt32(int.MaxValue);
            info.Definition = record;
            return info;
        }

        private IExportJobTask MakeMockJob()
        {
            var mockJob = Substitute.For<IExportJobTask>();
            mockJob.ExecuteAsync(Arg.Any<ExportJobRecord>(), Arg.Any<WeakETag>(), Arg.Any<CancellationToken>()).Returns(x =>
            {
                return mockJob.UpdateExportJob(x.ArgAt<ExportJobRecord>(0), x.ArgAt<WeakETag>(1), x.ArgAt<CancellationToken>(2));
            });

            return mockJob;
        }

        private IExportJobTask MakeMockJobThatReturnsImmediately()
        {
            var mockJob = Substitute.For<IExportJobTask>();
            mockJob.ExecuteAsync(Arg.Any<ExportJobRecord>(), Arg.Any<WeakETag>(), Arg.Any<CancellationToken>()).Returns(x =>
            {
                return Task.FromResult(new ExportJobOutcome(x.ArgAt<ExportJobRecord>(0), x.ArgAt<WeakETag>(1)));
            });

            return mockJob;
        }

        private IExportJobTask MakeMockJobWithProgressUpdate()
        {
            var mockJob = Substitute.For<IExportJobTask>();
            mockJob.ExecuteAsync(Arg.Any<ExportJobRecord>(), Arg.Any<WeakETag>(), Arg.Any<CancellationToken>()).Returns(async x =>
            {
                var record = x.ArgAt<ExportJobRecord>(0);
                record.Progress = new ExportJobProgress(_progressToken, 1);
                try
                {
                    await mockJob.UpdateExportJob(record, x.ArgAt<WeakETag>(1), x.ArgAt<CancellationToken>(2));
                }
                catch (JobSegmentCompletedException)
                {
                    record.Status = OperationStatus.Completed;
                    await mockJob.UpdateExportJob(record, x.ArgAt<WeakETag>(1), x.ArgAt<CancellationToken>(2));
                }
            });

            return mockJob;
        }

        [Theory]
        [InlineData(null, null, 100u)]
        [InlineData("100", "200", 100u)]
        [InlineData(null, null, 10000u)] // Large batch: verifies reductionCount fires before batch reaches minimum
        public async Task GivenExportJob_WhenOomExceedsMaxReductions_ThenThrows(string startSurrogateId, string endSurrogateId, uint maxCount)
        {
            IExportJobTask MakeMockJobThatAlwaysOoms()
            {
                var mockJob = Substitute.For<IExportJobTask>();
                mockJob.ExecuteAsync(Arg.Any<ExportJobRecord>(), Arg.Any<WeakETag>(), Arg.Any<CancellationToken>()).Returns<Task>(x =>
                {
                    throw new OutOfMemoryException("Persistent OOM");
                });

                return mockJob;
            }

            var searchService = Substitute.For<ISearchService>();
            searchService.GetSurrogateIdRanges(
                Arg.Any<string>(),
                Arg.Any<long>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>()).Returns(new List<(long StartId, long EndId, int Count)>
                {
                    (100, 150, 50),
                    (150, 200, 50),
                });

            var scoped = Substitute.For<IScoped<ISearchService>>();
            scoped.Value.Returns(searchService);
            IScopeProvider<ISearchService> factory = scoped.CreateMockScopeProviderFromScoped();

            var processingJob = new ExportProcessingJob(MakeMockJobThatAlwaysOoms, factory, new TestQueueClient(), Substitute.For<IMediator>(), new NullLogger<ExportProcessingJob>());
            var jobRecord = GenerateJobRecord(OperationStatus.Completed, resourceType: "Patient", startSurrogateId: startSurrogateId, endSurrogateId: endSurrogateId, maximumNumberOfResourcesPerQuery: maxCount);
            var jobInfo = GenerateJobInfo(jobRecord);

            var ex = await Assert.ThrowsAsync<JobExecutionException>(() => processingJob.ExecuteAsync(jobInfo, CancellationToken.None));
            var failedRecord = (ExportJobRecord)ex.Error;
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, failedRecord.FailureDetails.FailureStatusCode);

            // The failure message should contain the final (reduced) batch size
            Assert.Contains(failedRecord.MaximumNumberOfResourcesPerQuery.ToString(), failedRecord.FailureDetails.FailureReason);

            // For large batch sizes, with 4 reductions (10000->1000->100->10->1), batch reaches minimum of 1
            if (maxCount == 10000u)
            {
                Assert.Equal(1u, failedRecord.MaximumNumberOfResourcesPerQuery);
            }
        }

        [Theory]
        [InlineData(null, null)]
        [InlineData("100", "200")]
        public async Task GivenExportJob_WhenOomOccurs_ThenBatchSizeIsReduced(string startSurrogateId, string endSurrogateId)
        {
            uint capturedBatchSize = 0;
            int callCount = 0;
            IExportJobTask MakeMockJobCapturingBatchSize()
            {
                var mockJob = Substitute.For<IExportJobTask>();
                mockJob.ExecuteAsync(Arg.Any<ExportJobRecord>(), Arg.Any<WeakETag>(), Arg.Any<CancellationToken>()).Returns(async x =>
                {
                    callCount++;
                    var record = x.ArgAt<ExportJobRecord>(0);

                    if (callCount == 1)
                    {
                        throw new OutOfMemoryException("Simulated OOM");
                    }

                    capturedBatchSize = record.MaximumNumberOfResourcesPerQuery;
                    record.Status = OperationStatus.Completed;
                    await mockJob.UpdateExportJob(record, x.ArgAt<WeakETag>(1), x.ArgAt<CancellationToken>(2));
                });

                return mockJob;
            }

            var searchService = Substitute.For<ISearchService>();
            searchService.GetSurrogateIdRanges(
                Arg.Any<string>(),
                Arg.Any<long>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>()).Returns(new List<(long StartId, long EndId, int Count)>
                {
                    (100, 200, 100),
                });

            var scoped = Substitute.For<IScoped<ISearchService>>();
            scoped.Value.Returns(searchService);
            IScopeProvider<ISearchService> factory = scoped.CreateMockScopeProviderFromScoped();

            var processingJob = new ExportProcessingJob(MakeMockJobCapturingBatchSize, factory, new TestQueueClient(), Substitute.For<IMediator>(), new NullLogger<ExportProcessingJob>());
            var jobRecord = GenerateJobRecord(OperationStatus.Completed, resourceType: "Patient", startSurrogateId: startSurrogateId, endSurrogateId: endSurrogateId);
            var jobInfo = GenerateJobInfo(jobRecord);

            await processingJob.ExecuteAsync(jobInfo, CancellationToken.None);

            // Default MaximumNumberOfResourcesPerQuery is 100, reduced by factor of 10 = 10
            Assert.Equal(10u, capturedBatchSize);
        }

        [Theory]
        [InlineData(ExportJobType.Patient, null)]
        [InlineData(ExportJobType.Group, "group")]
        [InlineData(ExportJobType.All, null)]
        public async Task GivenExportJobOfAnyType_WhenOomOccurs_ThenReducesBatchSizeAndRetries(ExportJobType exportJobType, string groupId)
        {
            int callCount = 0;
            IExportJobTask MakeMockJobWithOomThenSuccess()
            {
                var mockJob = Substitute.For<IExportJobTask>();
                mockJob.ExecuteAsync(Arg.Any<ExportJobRecord>(), Arg.Any<WeakETag>(), Arg.Any<CancellationToken>()).Returns(async x =>
                {
                    callCount++;
                    var record = x.ArgAt<ExportJobRecord>(0);

                    if (callCount == 1)
                    {
                        throw new OutOfMemoryException("Simulated OOM");
                    }

                    record.Status = OperationStatus.Completed;
                    await mockJob.UpdateExportJob(record, x.ArgAt<WeakETag>(1), x.ArgAt<CancellationToken>(2));
                });

                return mockJob;
            }

            var processingJob = new ExportProcessingJob(MakeMockJobWithOomThenSuccess, CreateMockSearchServiceFactory(), new TestQueueClient(), Substitute.For<IMediator>(), new NullLogger<ExportProcessingJob>());
            var jobInfo = GenerateJobInfo(GenerateJobRecord(OperationStatus.Completed, exportJobType: exportJobType, groupId: groupId));

            var result = await processingJob.ExecuteAsync(jobInfo, CancellationToken.None);

            Assert.Equal(2, callCount);
            Assert.NotNull(result);
        }

        [Theory]
        [InlineData(ExportJobType.Patient, "Condition,Observation", "Patient", "100", "200")] // Patient export: _type filter is Condition,Observation but GetSurrogateIdRanges should use "Patient"
        [InlineData(ExportJobType.All, "Observation", "Observation", "500", "1000")] // All export: single resource type from orchestrator
        public async Task GivenSqlExportJobOfAnyType_WhenOomOccurs_ThenSplitsRangeAndRetriesWithReducedBatchSize(ExportJobType exportJobType, string resourceType, string expectedRangeResourceType, string startId, string endId)
        {
            var capturedStartIds = new List<string>();
            var capturedEndIds = new List<string>();
            uint capturedBatchSize = 0;
            int callCount = 0;
            IExportJobTask MakeMockJobWithOomOnFirstRange()
            {
                var mockJob = Substitute.For<IExportJobTask>();
                mockJob.ExecuteAsync(Arg.Any<ExportJobRecord>(), Arg.Any<WeakETag>(), Arg.Any<CancellationToken>()).Returns(async x =>
                {
                    callCount++;
                    var record = x.ArgAt<ExportJobRecord>(0);

                    if (callCount == 1)
                    {
                        throw new OutOfMemoryException("Simulated OOM on SQL path");
                    }

                    // Capture the sub-range parameters passed to each retry
                    capturedStartIds.Add(record.StartSurrogateId);
                    capturedEndIds.Add(record.EndSurrogateId);
                    capturedBatchSize = record.MaximumNumberOfResourcesPerQuery;

                    record.Status = OperationStatus.Completed;
                    await mockJob.UpdateExportJob(record, x.ArgAt<WeakETag>(1), x.ArgAt<CancellationToken>(2));
                });

                return mockJob;
            }

            long parsedStartId = long.Parse(startId);
            long parsedEndId = long.Parse(endId);

            var searchService = Substitute.For<ISearchService>();
            searchService.GetSurrogateIdRanges(
                Arg.Any<string>(),
                Arg.Any<long>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>()).Returns(new List<(long StartId, long EndId, int Count)>
                {
                    (parsedStartId, parsedEndId, 50),
                });

            var scoped = Substitute.For<IScoped<ISearchService>>();
            scoped.Value.Returns(searchService);
            IScopeProvider<ISearchService> factory = scoped.CreateMockScopeProviderFromScoped();

            var processingJob = new ExportProcessingJob(MakeMockJobWithOomOnFirstRange, factory, new TestQueueClient(), Substitute.For<IMediator>(), new NullLogger<ExportProcessingJob>());
            var jobRecord = GenerateJobRecord(OperationStatus.Completed, exportJobType: exportJobType, resourceType: resourceType, startSurrogateId: startId, endSurrogateId: endId);
            var jobInfo = GenerateJobInfo(jobRecord);

            var result = await processingJob.ExecuteAsync(jobInfo, CancellationToken.None);

            Assert.True(callCount > 1);
            Assert.NotNull(result);

            // Verify GetSurrogateIdRanges was called with correct resource type and range
            await searchService.Received(1).GetSurrogateIdRanges(
                expectedRangeResourceType,
                parsedStartId,
                parsedEndId,
                Arg.Any<int>(),
                Arg.Any<int>(),
                true,
                Arg.Any<CancellationToken>(),
                false);

            // Verify sub-ranges were processed with reduced batch size (100 / 10 = 10)
            Assert.Single(capturedStartIds);
            Assert.Equal(startId, capturedStartIds[0]);
            Assert.Equal(endId, capturedEndIds[0]);
            Assert.Equal(10u, capturedBatchSize);
        }

        [Fact]
        public async Task GivenSqlExportJob_WhenOomSplitsRange_ThenSubRangesStartCleanAndOneNotificationReportsTheManifest()
        {
            // Arrange
            var runs = new List<SubRangeRun>();
            var mediator = Substitute.For<IMediator>();
            var processingJob = CreateSplitTestProcessingJob(runs, mediator, subRange => OperationStatus.Completed, null, null, (100, 133, 10), (134, 166, 10), (167, 200, 10));

            // Act
            string result = await processingJob.ExecuteAsync(GenerateJobInfo(GenerateSplitTestJobRecord()), CancellationToken.None);

            // Assert
            Assert.Equal(3, runs.Count);
            Assert.All(runs, run => Assert.Null(run.Progress));
            Assert.All(runs, run => Assert.True(run.SuppressMetricsNotification));
            Assert.Equal(new long[] { 0, 10, 30 }, runs.Select(run => run.DataSizeAtStart));
            Assert.Equal(60, GetTotalBytes(JsonConvert.DeserializeObject<ExportJobRecord>(result)));
            await mediator.Received(1).PublishAsync(Arg.Any<ExportTaskMetricsNotification>(), Arg.Any<CancellationToken>());
            await mediator.Received(1).PublishAsync(
                Arg.Is<ExportTaskMetricsNotification>(n => n.Status == nameof(OperationStatus.Completed) && n.DataSize == 60),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenSqlExportJob_WhenSubRangeFailsAfterOomSplit_ThenJobFailsAndLaterSubRangesDoNotRun()
        {
            // Arrange
            var runs = new List<SubRangeRun>();
            var mediator = Substitute.For<IMediator>();
            var processingJob = CreateSplitTestProcessingJob(
                runs,
                mediator,
                subRange => subRange == 2 ? OperationStatus.Failed : OperationStatus.Completed,
                null,
                null,
                (100, 133, 10),
                (134, 166, 10),
                (167, 200, 10));

            // Act
            await Assert.ThrowsAsync<JobExecutionException>(() => processingJob.ExecuteAsync(GenerateJobInfo(GenerateSplitTestJobRecord()), CancellationToken.None));

            // Assert
            Assert.Equal(2, runs.Count);
            await mediator.Received(1).PublishAsync(Arg.Any<ExportTaskMetricsNotification>(), Arg.Any<CancellationToken>());
            await mediator.Received(1).PublishAsync(
                Arg.Is<ExportTaskMetricsNotification>(n => n.Status == nameof(OperationStatus.Failed)),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenSqlExportJob_WhenCanceledBetweenSubRanges_ThenJobIsCanceled()
        {
            // Arrange
            using var cancellationTokenSource = new CancellationTokenSource();
            var runs = new List<SubRangeRun>();
            var mediator = Substitute.For<IMediator>();
            var processingJob = CreateSplitTestProcessingJob(
                runs,
                mediator,
                subRange => OperationStatus.Completed,
                subRange =>
                {
                    if (subRange == 1)
                    {
                        cancellationTokenSource.Cancel();
                    }
                },
                null,
                (100, 133, 10),
                (134, 166, 10),
                (167, 200, 10));

            // Act
            await Assert.ThrowsAsync<OperationCanceledException>(() => processingJob.ExecuteAsync(GenerateJobInfo(GenerateSplitTestJobRecord()), cancellationTokenSource.Token));

            // Assert
            Assert.Single(runs);
            await mediator.Received(1).PublishAsync(
                Arg.Is<ExportTaskMetricsNotification>(n => n.Status == nameof(OperationStatus.Canceled)),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenSqlExportJob_WhenCanceledRightAfterTheSplit_ThenJobIsCanceledAndReportedOnce()
        {
            // Arrange
            using var cancellationTokenSource = new CancellationTokenSource();
            var runs = new List<SubRangeRun>();
            var mediator = Substitute.For<IMediator>();
            var processingJob = CreateSplitTestProcessingJob(
                runs,
                mediator,
                subRange => OperationStatus.Completed,
                subRange =>
                {
                    if (subRange == 0)
                    {
                        cancellationTokenSource.Cancel();
                    }
                },
                null,
                (100, 133, 10),
                (134, 200, 10));

            // Act
            await Assert.ThrowsAsync<OperationCanceledException>(() => processingJob.ExecuteAsync(GenerateJobInfo(GenerateSplitTestJobRecord()), cancellationTokenSource.Token));

            // Assert
            Assert.Empty(runs);
            await mediator.Received(1).PublishAsync(Arg.Any<ExportTaskMetricsNotification>(), Arg.Any<CancellationToken>());
            await mediator.Received(1).PublishAsync(
                Arg.Is<ExportTaskMetricsNotification>(n => n.Status == nameof(OperationStatus.Canceled)),
                Arg.Any<CancellationToken>());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenSqlExportJob_WhenCanceledDuringANestedSplit_ThenJobIsCanceledAndReportedOnce(bool publishFails)
        {
            // Arrange
            using var cancellationTokenSource = new CancellationTokenSource();
            var runs = new List<SubRangeRun>();
            var mediator = CreateMediator(publishFails);

            // Sub-range 2 is canceled, then runs out of memory, so the second split query throws on the canceled token.
            var processingJob = CreateSplitTestProcessingJob(
                runs,
                mediator,
                subRange => OperationStatus.Completed,
                subRange =>
                {
                    if (subRange == 2)
                    {
                        cancellationTokenSource.Cancel();
                    }
                },
                subRange => subRange == 2,
                true,
                (100, 133, 10),
                (134, 166, 10),
                (167, 200, 10));

            // Act
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processingJob.ExecuteAsync(GenerateJobInfo(GenerateSplitTestJobRecord()), cancellationTokenSource.Token));

            // Assert
            Assert.Equal(2, runs.Count);
            await mediator.Received(1).PublishAsync(Arg.Any<ExportTaskMetricsNotification>(), Arg.Any<CancellationToken>());
            await mediator.Received(1).PublishAsync(
                Arg.Is<ExportTaskMetricsNotification>(n => n.Status == nameof(OperationStatus.Canceled) && n.DataSize == 10),
                Arg.Any<CancellationToken>());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenSqlExportJob_WhenOomRecoveryIsExhaustedAfterASplit_ThenJobFailsAndIsReportedOnce(bool publishFails)
        {
            // Arrange
            var runs = new List<SubRangeRun>();
            var mediator = CreateMediator(publishFails);

            // Sub-range 2 runs out of memory and is split with batch size 1. Its retry (sub-range 4) runs out of memory again,
            // and the batch size can't be reduced further, so the job fails.
            var processingJob = CreateSplitTestProcessingJob(
                runs,
                mediator,
                subRange => OperationStatus.Completed,
                null,
                subRange => subRange == 2 || subRange == 4,
                (100, 133, 10),
                (134, 166, 10),
                (167, 200, 10));

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => processingJob.ExecuteAsync(GenerateJobInfo(GenerateSplitTestJobRecord()), CancellationToken.None));

            // Assert
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, ((ExportJobRecord)exception.Error).FailureDetails.FailureStatusCode);
            Assert.Equal(4, runs.Count);
            await mediator.Received(1).PublishAsync(Arg.Any<ExportTaskMetricsNotification>(), Arg.Any<CancellationToken>());
            await mediator.Received(1).PublishAsync(
                Arg.Is<ExportTaskMetricsNotification>(n => n.Status == nameof(OperationStatus.Failed) && n.DataSize == 10 + 30),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenSqlExportJob_WhenSplitRangesHaveGaps_ThenSubRangesCoverTheWholeFailedRange()
        {
            // Arrange
            var runs = new List<SubRangeRun>();
            var processingJob = CreateSplitTestProcessingJob(runs, Substitute.For<IMediator>(), subRange => OperationStatus.Completed, null, null, (150, 180, 10), (110, 130, 10));

            // Act
            await processingJob.ExecuteAsync(GenerateJobInfo(GenerateSplitTestJobRecord()), CancellationToken.None);

            // Assert
            Assert.Equal(new[] { ("100", "130"), ("131", "200") }, runs.Select(run => (run.StartSurrogateId, run.EndSurrogateId)));
        }

        [Fact]
        public async Task GivenSqlExportJob_WhenALaterSubRangeOomsAgain_ThenEarlierOutputIsKeptAndTheFailedAttemptIsDropped()
        {
            // Arrange
            var runs = new List<SubRangeRun>();
            var mediator = Substitute.For<IMediator>();
            var processingJob = CreateSplitTestProcessingJob(
                runs,
                mediator,
                subRange => OperationStatus.Completed,
                null,
                subRange => subRange == 2,
                (100, 133, 10),
                (134, 150, 10),
                (151, 166, 10),
                (167, 200, 10));

            // Act
            string result = await processingJob.ExecuteAsync(GenerateJobInfo(GenerateSplitTestJobRecord()), CancellationToken.None);

            // Assert
            // Sub-range 2 writes 500 bytes and runs out of memory, then is retried last as sub-range 5.
            Assert.Equal(("134", "150"), (runs[^1].StartSurrogateId, runs[^1].EndSurrogateId));
            Assert.Equal(10 + 30 + 40, runs[^1].DataSizeAtStart);

            var resultRecord = JsonConvert.DeserializeObject<ExportJobRecord>(result);
            Assert.Equal(4, resultRecord.Output[KnownResourceTypes.Patient].Count);
            Assert.Equal(10 + 30 + 40 + 50, GetTotalBytes(resultRecord));
            await mediator.Received(1).PublishAsync(
                Arg.Is<ExportTaskMetricsNotification>(n => n.Status == nameof(OperationStatus.Completed) && n.DataSize == 130),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenSqlExportJob_WhenAnEarlierSubRangeOomsAgain_ThenQueuedSubRangesKeepTheirOwnBatchSize()
        {
            // Arrange
            var runs = new List<SubRangeRun>();
            var processingJob = CreateSplitTestProcessingJob(
                runs,
                Substitute.For<IMediator>(),
                subRange => OperationStatus.Completed,
                null,
                subRange => subRange == 1,
                (100, 133, 10),
                (134, 166, 10),
                (167, 200, 10));

            // Act
            await processingJob.ExecuteAsync(GenerateJobInfo(GenerateSplitTestJobRecord()), CancellationToken.None);

            // Assert
            // The first split lowers the batch size from 100 to 10. Sub-range 1 then runs out of memory and is split again with
            // batch size 1, but sub-ranges 2 and 3 were created for batch size 10 and must still be queried with it.
            Assert.Equal(
                new[] { ("100", "133", 10u), ("134", "166", 10u), ("167", "200", 10u), ("100", "133", 1u) },
                runs.Select(run => (run.StartSurrogateId, run.EndSurrogateId, run.BatchSize)));
        }

        [Fact]
        public async Task GivenSqlExportJob_WhenNoOomOccurs_ThenTheTaskPublishesMetricsAsBefore()
        {
            // Arrange
            bool? suppressed = null;
            var mediator = Substitute.For<IMediator>();

            IExportJobTask MakeMockJobThatCompletes()
            {
                var mockJob = Substitute.For<IExportJobTask>();
                mockJob.ExecuteAsync(Arg.Any<ExportJobRecord>(), Arg.Any<WeakETag>(), Arg.Any<CancellationToken>()).Returns(x =>
                {
                    suppressed = mockJob.SuppressMetricsNotification;
                    var record = x.ArgAt<ExportJobRecord>(0);
                    record.Status = OperationStatus.Completed;
                    return mockJob.UpdateExportJob(record, x.ArgAt<WeakETag>(1), x.ArgAt<CancellationToken>(2));
                });

                return mockJob;
            }

            var processingJob = new ExportProcessingJob(MakeMockJobThatCompletes, CreateMockSearchServiceFactory(), new TestQueueClient(), mediator, new NullLogger<ExportProcessingJob>());

            // Act
            await processingJob.ExecuteAsync(GenerateJobInfo(GenerateSplitTestJobRecord()), CancellationToken.None);

            // Assert
            Assert.False(suppressed);
            await mediator.DidNotReceive().PublishAsync(Arg.Any<ExportTaskMetricsNotification>(), Arg.Any<CancellationToken>());
        }

        private string GenerateSplitTestJobRecord()
        {
            return GenerateJobRecord(OperationStatus.Completed, exportJobType: ExportJobType.Patient, startSurrogateId: "100", endSurrogateId: "200");
        }

        private static IMediator CreateMediator(bool publishFails)
        {
            var mediator = Substitute.For<IMediator>();
            if (publishFails)
            {
                mediator
                    .When(x => x.PublishAsync(Arg.Any<ExportTaskMetricsNotification>(), Arg.Any<CancellationToken>()))
                    .Do(_ => throw new InvalidOperationException("Publish failed."));
            }

            return mediator;
        }

        /// <summary>
        /// Creates a processing job whose first task writes data, leaves a progress bookmark, and then throws OOM.
        /// Each sub-range task after the split writes 10 bytes times its 1-based index. A sub-range selected by
        /// <paramref name="oomOnSubRange"/> writes 500 bytes and then throws OOM instead.
        /// </summary>
        private static ExportProcessingJob CreateSplitTestProcessingJob(
            List<SubRangeRun> runs,
            IMediator mediator,
            Func<int, OperationStatus> statusForSubRange,
            Action<int> onSubRange,
            Func<int, bool> oomOnSubRange,
            params (long StartId, long EndId, int Count)[] splitRanges)
        {
            return CreateSplitTestProcessingJob(runs, mediator, statusForSubRange, onSubRange, oomOnSubRange, false, splitRanges);
        }

        private static ExportProcessingJob CreateSplitTestProcessingJob(
            List<SubRangeRun> runs,
            IMediator mediator,
            Func<int, OperationStatus> statusForSubRange,
            Action<int> onSubRange,
            Func<int, bool> oomOnSubRange,
            bool splitQueryHonorsCancellation,
            params (long StartId, long EndId, int Count)[] splitRanges)
        {
            int callCount = 0;

            IExportJobTask MakeMockJob()
            {
                var mockJob = Substitute.For<IExportJobTask>();
                mockJob.ExecuteAsync(Arg.Any<ExportJobRecord>(), Arg.Any<WeakETag>(), Arg.Any<CancellationToken>()).Returns(async x =>
                {
                    callCount++;
                    var record = x.ArgAt<ExportJobRecord>(0);

                    if (callCount == 1)
                    {
                        AddOutputBytes(record, 1000);
                        record.Progress = new ExportJobProgress(null, 0);
                        record.Progress.NewSubSearch("patient-in-progress");
                        onSubRange?.Invoke(0);
                        throw new OutOfMemoryException("Simulated OOM after writing data");
                    }

                    int subRange = callCount - 1;
                    runs.Add(new SubRangeRun(record.StartSurrogateId, record.EndSurrogateId, record.Progress, GetTotalBytes(record), mockJob.SuppressMetricsNotification, record.MaximumNumberOfResourcesPerQuery));
                    onSubRange?.Invoke(subRange);

                    if (oomOnSubRange?.Invoke(subRange) == true)
                    {
                        AddOutputBytes(record, 500);
                        throw new OutOfMemoryException("Simulated OOM in a sub-range");
                    }

                    AddOutputBytes(record, subRange * 10);
                    record.Progress = new ExportJobProgress(null, 1);
                    record.Status = statusForSubRange(subRange);
                    if (record.Status == OperationStatus.Failed)
                    {
                        record.FailureDetails = new JobFailureDetails("Sub-range failed.", HttpStatusCode.InternalServerError);
                    }

                    await mockJob.UpdateExportJob(record, x.ArgAt<WeakETag>(1), x.ArgAt<CancellationToken>(2));
                });

                return mockJob;
            }

            var searchService = Substitute.For<ISearchService>();
            searchService.GetSurrogateIdRanges(
                Arg.Any<string>(),
                Arg.Any<long>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>()).Returns(x =>
                {
                    if (splitQueryHonorsCancellation)
                    {
                        x.ArgAt<CancellationToken>(6).ThrowIfCancellationRequested();
                    }

                    return (IReadOnlyList<(long StartId, long EndId, int Count)>)splitRanges
                        .Where(range => range.EndId >= x.ArgAt<long>(1) && range.StartId <= x.ArgAt<long>(2))
                        .ToList();
                });

            var scoped = Substitute.For<IScoped<ISearchService>>();
            scoped.Value.Returns(searchService);

            return new ExportProcessingJob(MakeMockJob, scoped.CreateMockScopeProviderFromScoped(), new TestQueueClient(), mediator, new NullLogger<ExportProcessingJob>());
        }

        private static long GetTotalBytes(ExportJobRecord record)
        {
            return record.Output.Values.Sum(files => files.Sum(file => file.CommittedBytes));
        }

        private static void AddOutputBytes(ExportJobRecord record, int numberOfBytes)
        {
            if (!record.Output.TryGetValue(KnownResourceTypes.Patient, out List<ExportFileInfo> files))
            {
                files = new List<ExportFileInfo>();
                record.Output.Add(KnownResourceTypes.Patient, files);
            }

            var file = new ExportFileInfo(KnownResourceTypes.Patient, new Uri($"Patient-{files.Count + 1}.ndjson", UriKind.Relative), files.Count + 1);
            file.IncrementCount(numberOfBytes);
            files.Add(file);
        }

        private sealed record SubRangeRun(string StartSurrogateId, string EndSurrogateId, ExportJobProgress Progress, long DataSizeAtStart, bool SuppressMetricsNotification, uint BatchSize);
    }
}
