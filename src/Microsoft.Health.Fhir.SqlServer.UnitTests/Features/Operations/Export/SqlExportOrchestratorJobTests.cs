// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Castle.Core.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Extensions;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Export;
using Microsoft.Health.Fhir.Core.Features.Operations.Export.Models;
using Microsoft.Health.Fhir.Core.Features.Partitions;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Operations.Export;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.JobManagement;
using Microsoft.Health.Test.Utilities;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Operations.Export
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Export)]
    public class SqlExportOrchestratorJobTests
    {
        private ILogger<SqlExportOrchestratorJob> _logger = Substitute.For<ILogger<SqlExportOrchestratorJob>>();
        private ISearchService _mockSearchService = Substitute.For<ISearchService>();
        private IQueueClient _mockQueueClient = Substitute.For<IQueueClient>();
        private IOptions<ExportJobConfiguration> _exportJobConfiguration = Options.Create(new ExportJobConfiguration());

        public SqlExportOrchestratorJobTests()
        {
            _mockSearchService.IsValidResourceType(Arg.Any<string>()).Returns(true);
        }

        [Fact]
        public async Task GivenPartitionedExport_WhenOrchestrating_ThenQueueSeesThePartition()
        {
            // Arrange
            const long groupId = 10000;
            var partition = Substitute.For<IPartitionInfo>();
            partition.Id.Returns("partition-a");
            var context = Substitute.For<IFhirRequestContext>();
            context.Partition.Returns(partition);
            var accessor = new FhirRequestContextAccessor { RequestContext = context };
            var observed = new List<IPartitionInfo>();
            var coordinator = GetJobInfoArray(0, groupId, false, groupId, isParallel: false).First();
            _mockQueueClient.GetJobByGroupIdAsync(Arg.Any<byte>(), groupId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    observed.Add(accessor.RequestContext?.Partition);
                    return new[] { coordinator };
                });
            _mockQueueClient.EnqueueAsync(Arg.Any<byte>(), Arg.Any<string[]>(), groupId, false, Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    observed.Add(accessor.RequestContext?.Partition);
                    return Array.Empty<JobInfo>();
                });
            var job = new SqlExportOrchestratorJob(_mockQueueClient, _mockSearchService, _exportJobConfiguration, _logger);

            // Act
            await job.ExecuteAsync(coordinator, CancellationToken.None);

            // Assert
            Assert.Equal(2, observed.Count);
            Assert.All(observed, value => Assert.Same(partition, value));
        }

        [Theory]
        [MemberData(nameof(JobFailureTestData.OrchestratorFailureCases), MemberType = typeof(JobFailureTestData))]
        public async Task GivenOrchestrationFailure_WhenExecuted_ThenClassificationIsPreserved(string scenario, bool expectedCustomerCaused, string stage)
        {
            // Arrange
            var failure = JobFailureTestData.CreateException(scenario);
            _mockSearchService.GetUsedResourceTypes(Arg.Any<CancellationToken>())
                .Returns(_ => stage == "discovery" ? Task.FromException<IReadOnlyList<string>>(failure) : Task.FromResult<IReadOnlyList<string>>(new[] { "Patient" }));
            _mockSearchService.GetSurrogateIdRanges(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(_ => stage == "search"
                    ? Task.FromException<IReadOnlyList<(long, long, int)>>(failure)
                    : Task.FromResult<IReadOnlyList<(long, long, int)>>(new[] { (1L, 2L, 2) }));
            _mockQueueClient.EnqueueAsync(Arg.Any<byte>(), Arg.Any<string[]>(), Arg.Any<long?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns<Task<IReadOnlyList<JobInfo>>>(_ => throw failure);
            var jobInfo = GetJobInfoArray(0, 10000, false, 10000, isParallel: true).First();
            var job = new SqlExportOrchestratorJob(_mockQueueClient, _mockSearchService, _exportJobConfiguration, _logger);

            // Act
            var exception = await Record.ExceptionAsync(() => job.ExecuteAsync(jobInfo, CancellationToken.None));

            // Assert
            if (expectedCustomerCaused)
            {
                var jobException = Assert.IsType<JobExecutionException>(exception);
                Assert.True(jobException.IsCustomerCaused);
                Assert.Same(failure, jobException.InnerException);
                var record = Assert.IsType<ExportJobRecord>(jobException.Error);
                Assert.Equal(OperationStatus.Failed, record.Status);
                Assert.True(record.FailureDetails.IsCustomerCaused);
                Assert.Contains(failure.Message, record.FailureDetails.FailureReason);
            }
            else
            {
                Assert.Same(failure, exception);
            }
        }

        [Theory]
        [MemberData(nameof(JobFailureTestData.FailureStatusCases), MemberType = typeof(JobFailureTestData))]
        public async Task GivenOrchestrationFailure_WhenCustomerCaused_ThenStatusMatchesApi(string scenario, HttpStatusCode expectedStatus)
        {
            // Arrange
            var failure = JobFailureTestData.CreateException(scenario);
            _mockSearchService.GetUsedResourceTypes(Arg.Any<CancellationToken>())
                .Returns<Task<IReadOnlyList<string>>>(_ => throw failure);
            var jobInfo = GetJobInfoArray(0, 10000, false, 10000, isParallel: true).First();
            var job = new SqlExportOrchestratorJob(_mockQueueClient, _mockSearchService, _exportJobConfiguration, _logger);

            // Act
            var exception = await Record.ExceptionAsync(() => job.ExecuteAsync(jobInfo, CancellationToken.None));

            // Assert
            if (expectedStatus != HttpStatusCode.InternalServerError)
            {
                Assert.Equal(expectedStatus, Assert.IsType<ExportJobRecord>(Assert.IsType<JobExecutionException>(exception).Error).FailureDetails.FailureStatusCode);
            }
            else
            {
                Assert.Same(failure, exception);
            }
        }

        [Theory]
        [InlineData(ExportJobType.Patient, 100, 100)]
        [InlineData(ExportJobType.Group, 1, 1)]
        public async Task GivenANonSystemLevelExportJob_WhenRun_ThenOneProcessingJobShouldBeCreated(ExportJobType exportJobType, int expectedEnqueueCalls, int expectedJobCount)
        {
            long orchestratorJobId = 10000;

            SetupMockQueue(1, orchestratorJobId);

            var orchestratorJob = GetJobInfoArray(0, orchestratorJobId, false, orchestratorJobId, isParallel: true, exportJobType: exportJobType)[0];
            var exportOrchestratorJob = new SqlExportOrchestratorJob(_mockQueueClient, _mockSearchService, _exportJobConfiguration, _logger);
            await exportOrchestratorJob.ExecuteAsync(orchestratorJob, CancellationToken.None);

            CheckJobsQueued(expectedEnqueueCalls, expectedJobCount);
        }

        [Fact]
        public async Task GivenAnExportJobWithIsParallelSetToFalse_WhenRun_ThenOneProcessingJobShouldBeCreated()
        {
            int numExpectedJobs = 1;
            long orchestratorJobId = 10000;

            SetupMockQueue(numExpectedJobs, orchestratorJobId);

            var orchestratorJob = GetJobInfoArray(0, orchestratorJobId, false, orchestratorJobId, isParallel: false).First();
            var exportOrchestratorJob = new SqlExportOrchestratorJob(_mockQueueClient, _mockSearchService, _exportJobConfiguration, _logger);
            var result = await exportOrchestratorJob.ExecuteAsync(orchestratorJob, CancellationToken.None);
            var jobResult = JsonConvert.DeserializeObject<ExportJobRecord>(result);
            Assert.Equal(OperationStatus.Completed, jobResult.Status);

            CheckJobsQueued(1, numExpectedJobs);
        }

        [Fact]
        public async Task GivenAnExportJobWithNoTypeRestriction_WhenRun_ThenMultipleProcessingJobsShouldBeCreated()
        {
            int numExpectedJobsPerResourceType = 100;
            long orchestratorJobId = 10000;

            SetupMockQueue(numExpectedJobsPerResourceType, orchestratorJobId);

            var orchestratorJob = GetJobInfoArray(0, orchestratorJobId, false, orchestratorJobId, isParallel: true).First();
            var exportOrchestratorJob = new SqlExportOrchestratorJob(_mockQueueClient, _mockSearchService, _exportJobConfiguration, _logger);
            var result = await exportOrchestratorJob.ExecuteAsync(orchestratorJob, CancellationToken.None);
            var jobResult = JsonConvert.DeserializeObject<ExportJobRecord>(result);
            Assert.Equal(OperationStatus.Completed, jobResult.Status);

            CheckJobsQueued(3, numExpectedJobsPerResourceType * 3);
        }

        [Theory]
        [InlineData("Patient,Observation", "Observation", "Patient")]
        [InlineData("Patient, ServiceRequest", "Patient", "ServiceRequest")]
        [InlineData(" Patient , ServiceRequest ", "Patient", "ServiceRequest")]
        public async Task GivenAnExportJobWithTypeRestrictions_WhenRun_ThenProcessingJobsShouldBeCreatedPerResourceType(
            string typeFilter,
            string firstExpectedResourceType,
            string secondExpectedResourceType)
        {
            int numExpectedJobs = 100;
            long orchestratorJobId = 10000;

            SetupMockQueue(numExpectedJobs, orchestratorJobId);

            JobInfo orchestratorJob = GetJobInfoArray(0, orchestratorJobId, false, orchestratorJobId, isParallel: true, typeFilter: typeFilter).First();
            var exportOrchestratorJob = new SqlExportOrchestratorJob(_mockQueueClient, _mockSearchService, _exportJobConfiguration, _logger);
            string result = await exportOrchestratorJob.ExecuteAsync(orchestratorJob, CancellationToken.None);
            ExportJobRecord jobResult = JsonConvert.DeserializeObject<ExportJobRecord>(result);
            Assert.Equal(OperationStatus.Completed, jobResult.Status);

            CheckJobsQueued(2, numExpectedJobs * 2);

            var searchedResourceTypes = _mockSearchService.ReceivedCalls()
                .Where(call => call.GetMethodInfo().Name.Equals("GetSurrogateIdRanges"))
                .Select(call => (string)call.GetOriginalArguments()[0])
                .Distinct()
                .OrderBy(resourceType => resourceType);
            var queuedResourceTypes = _mockQueueClient.ReceivedCalls()
                .Where(call => call.GetMethodInfo().Name.Equals("EnqueueAsync"))
                .SelectMany(call => (string[])call.GetOriginalArguments()[1])
                .Select(definition => JsonConvert.DeserializeObject<ExportJobRecord>(definition).ResourceType)
                .Distinct()
                .OrderBy(resourceType => resourceType);

            Assert.Equal(new[] { firstExpectedResourceType, secondExpectedResourceType }, searchedResourceTypes);
            Assert.Equal(new[] { firstExpectedResourceType, secondExpectedResourceType }, queuedResourceTypes);
        }

        [Theory]
        [InlineData(ExportJobType.All, false, false)]
        [InlineData(ExportJobType.Patient, true, false)]
        [InlineData(ExportJobType.Group, true, false)]
        [InlineData(ExportJobType.All, true, true)]
        public async Task GivenAnExportJobThatInheritsWhitespacePaddedTypeRestrictions_WhenRun_ThenQueuedJobsUseNormalizedResourceTypes(
            ExportJobType exportJobType,
            bool isParallel,
            bool hasFilter)
        {
            const long orchestratorJobId = 10000;

            SetupMockQueue(1, orchestratorJobId);

            JobInfo orchestratorJob = GetJobInfoArray(
                0,
                orchestratorJobId,
                false,
                orchestratorJobId,
                isParallel: isParallel,
                typeFilter: " Patient , ServiceRequest ",
                exportJobType: exportJobType,
                hasFilter: hasFilter).First();
            var exportOrchestratorJob = new SqlExportOrchestratorJob(_mockQueueClient, _mockSearchService, _exportJobConfiguration, _logger);

            await exportOrchestratorJob.ExecuteAsync(orchestratorJob, CancellationToken.None);

            var queuedResourceTypes = _mockQueueClient.ReceivedCalls()
                .Where(call => call.GetMethodInfo().Name.Equals("EnqueueAsync"))
                .SelectMany(call => (string[])call.GetOriginalArguments()[1])
                .Select(definition => JsonConvert.DeserializeObject<ExportJobRecord>(definition).ResourceType);

            Assert.Equal(new[] { "Patient,ServiceRequest" }, queuedResourceTypes.Distinct());
        }

        [Theory]
        [InlineData("Patient,InvalidType", "InvalidType")]
        [InlineData("Patient,,Observation", "<empty>")]
        [InlineData("Patient, ,Observation", "<empty>")]
        [InlineData(" ", "<empty>")]
        public async Task GivenAnExportJobWithInvalidResourceType_WhenRun_ThenJobExecutionExceptionIsThrown(
            string typeFilter,
            string invalidResourceType)
        {
            long orchestratorJobId = 10000;

            _mockSearchService.IsValidResourceType("InvalidType").Returns(false);
            SetupMockQueue(1, orchestratorJobId);

            var orchestratorJob = GetJobInfoArray(0, orchestratorJobId, false, orchestratorJobId, isParallel: true, typeFilter: typeFilter).First();
            var exportOrchestratorJob = new SqlExportOrchestratorJob(_mockQueueClient, _mockSearchService, _exportJobConfiguration, _logger);
            var ex = await Assert.ThrowsAsync<JobExecutionException>(() => exportOrchestratorJob.ExecuteAsync(orchestratorJob, CancellationToken.None));
            var failedRecord = Assert.IsType<ExportJobRecord>(ex.Error);

            Assert.Contains(invalidResourceType, ex.Message);
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, failedRecord.FailureDetails.FailureStatusCode);
            CheckJobsQueued(0, 0);
        }

        private IReadOnlyList<JobInfo> GetJobInfoArray(
            int numJobInfos,
            long groupId,
            bool areAllCompleted,
            long orchestratorJobId = -1,
            bool isParallel = false,
            string typeFilter = null,
            ExportJobType exportJobType = ExportJobType.All,
            bool hasFilter = false,
            bool failure = false)
        {
            var jobInfoArray = new List<JobInfo>();
            List<ExportJobFilter> filters = hasFilter ? [new(KnownResourceTypes.Patient, [])] : null;

            if (orchestratorJobId != -1)
            {
                var orchestratorRecord = new ExportJobRecord(
                                new Uri("https://localhost/ExportJob/"),
                                exportJobType,
                                ExportFormatTags.ResourceName,
                                typeFilter,
                                filters,
                                "hash",
                                0,
                                groupId: $"{groupId}",
                                isParallel: isParallel,
                                since: new PartialDateTime(new DateTimeOffset(2020, 1, 1, 1, 1, 1, TimeSpan.Zero)),
                                till: new PartialDateTime(new DateTimeOffset(2021, 1, 1, 1, 1, 1, TimeSpan.Zero)))
                {
                    Id = $"{orchestratorJobId}",
                };

                var orchestratorJob = new JobInfo()
                {
                    Id = orchestratorJobId,
                    GroupId = groupId,
                    Status = JobStatus.Running,
                    Definition = JsonConvert.SerializeObject(orchestratorRecord),
                };

                jobInfoArray.Add(orchestratorJob);
            }

            for (int i = 0; i < numJobInfos; i++)
            {
                var patientList = new List<ExportFileInfo>();
                patientList.Add(new ExportFileInfo("Patient", new Uri("https://test"), 0));

                var processingRecord = new ExportJobRecord(
                                new Uri("https://localhost/ExportJob/"),
                                ExportJobType.All,
                                ExportFormatTags.ResourceName,
                                null,
                                null,
                                "hash",
                                0,
                                groupId: $"{groupId}",
                                isParallel: isParallel,
                                typeId: (int)JobType.ExportProcessing)
                {
                    Id = $"{i}",
                    Status = areAllCompleted ? (failure ? OperationStatus.Failed : OperationStatus.Completed) : OperationStatus.Running,
                };

                processingRecord.Output.Add("Patient", patientList);

                if (failure)
                {
                    processingRecord.FailureDetails = new JobFailureDetails("Job failed.", System.Net.HttpStatusCode.UnavailableForLegalReasons);
                }

                var processingJob = new JobInfo()
                {
                    Id = i,
                    GroupId = groupId,
                    Status = areAllCompleted ? (failure ? JobStatus.Failed : JobStatus.Completed) : JobStatus.Running,
                    Definition = JsonConvert.SerializeObject(processingRecord),
                    Result = JsonConvert.SerializeObject(processingRecord),
                };

                jobInfoArray.Add(processingJob);
            }

            return jobInfoArray;
        }

        private void SetupMockQueue(int numExpectedJobsPerResourceType, long orchestratorJobId, bool failure = false)
        {
            _mockSearchService.GetSurrogateIdRanges(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(x =>
            {
                int numRanges = x.ArgAt<int>(4);
                var ranges = new List<(long StartId, long EndId, int Count)>();
                if (x.ArgAt<long>(1) <= x.ArgAt<long>(2)) // start <= end to break internal loop
                {
                    for (int i = 0; i < numRanges; i++)
                    {
                        ranges.Add((long.MaxValue - 1, long.MaxValue - 1, int.MaxValue - 1));
                    }
                }

                return Task.FromResult<IReadOnlyList<(long StartId, long EndId, int Count)>>(ranges);
            });

            _mockSearchService.GetUsedResourceTypes(Arg.Any<CancellationToken>()).Returns(x =>
            {
                var list = new List<string>
                {
                    "Patient",
                    "Observation",
                    "Encounter",
                };
                return list;
            });

            _mockQueueClient.EnqueueAsync(Arg.Any<byte>(), Arg.Any<string[]>(), orchestratorJobId, false, Arg.Any<CancellationToken>()).Returns(x =>
            {
                string[] definitions = x.ArgAt<string[]>(1);
                Assert.Equal(numExpectedJobsPerResourceType, definitions.Length);
                return GetJobInfoArray(numExpectedJobsPerResourceType, orchestratorJobId, false, failure: failure);
            });

            _mockQueueClient.GetJobByGroupIdAsync(Arg.Any<byte>(), orchestratorJobId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(x =>
            {
                return GetJobInfoArray(0, orchestratorJobId, true, orchestratorJobId, failure: failure);
            });
        }

        private void CheckJobsQueued(int expectedCalls, int expectedQueuedJobs)
        {
            var calls = _mockQueueClient.ReceivedCalls().Where(call =>
            {
                return call.GetMethodInfo().Name.Equals("EnqueueAsync");
            });

            Assert.Equal(expectedCalls, calls.Count());
            var numJobsMade = calls.Aggregate(0, (sum, call) =>
            {
                return sum + ((string[])call.GetOriginalArguments()[1]).Length;
            });

            Assert.Equal(expectedQueuedJobs, numJobsMade);
        }
    }
}
