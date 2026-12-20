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
using Medino;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Audit;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Audit;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Operations.Import.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Operations.Import;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.JobManagement;
using Microsoft.Health.JobManagement.UnitTests;
using Microsoft.Health.Test.Utilities;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Operations.Import
{
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Import)]
    public class ImportOrchestratorJobTests
    {
        [Fact]
        public void GivenNoShardQueue_WhenExecutingOrchestrator_ThenThrows()
        {
            var job = CreateOrchestratorJob(Substitute.For<IIntegrationDataStoreClient>(), Substitute.For<IQueueClient>());

            var exception = Assert.Throws<InvalidOperationException>(() => { _ = job.ExecuteAsync(new JobInfo(), CancellationToken.None); });

            Assert.Equal("Import orchestrator jobs must be executed with the shard-specific queue client.", exception.Message);
        }

        [InlineData(ImportMode.InitialLoad)]
        [InlineData(ImportMode.IncrementalLoad)]
        [Theory]
        public async Task GivenAnOrchestratorJobAndWrongEtag_WhenOrchestratorJobStart_ThenJobShouldFailWithDetails(ImportMode importMode)
        {
            RequestContextAccessor<IFhirRequestContext> contextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            ILoggerFactory loggerFactory = new NullLoggerFactory();
            IIntegrationDataStoreClient integrationDataStoreClient = Substitute.For<IIntegrationDataStoreClient>();
            ImportOrchestratorJobDefinition importOrchestratorInputData = new ImportOrchestratorJobDefinition();
            IAuditLogger auditLogger = Substitute.For<IAuditLogger>();

            IMediator mediator = Substitute.For<IMediator>();

            importOrchestratorInputData.BaseUri = new Uri("http://dummy");
            var inputs = new List<InputResource>();
            inputs.Add(new InputResource() { Type = "Resource", Url = new Uri("http://dummy"), Etag = "dummy" });
            importOrchestratorInputData.Input = inputs;
            importOrchestratorInputData.InputFormat = "ndjson";
            importOrchestratorInputData.InputSource = new Uri("http://dummy");
            importOrchestratorInputData.RequestUri = new Uri("http://dummy");
            importOrchestratorInputData.ImportMode = importMode;

            integrationDataStoreClient.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    Dictionary<string, object> properties = new Dictionary<string, object>();
                    properties[IntegrationDataStoreClientConstants.BlobPropertyETag] = "test";
                    properties[IntegrationDataStoreClientConstants.BlobPropertyLength] = 1000L;
                    return properties;
                });
            TestQueueClient testQueueClient = new TestQueueClient();
            JobInfo orchestratorJobInfo = (await testQueueClient.EnqueueAsync(0, new string[] { JsonConvert.SerializeObject(importOrchestratorInputData) }, 1, false, CancellationToken.None)).First();

            ImportOrchestratorJob orchestratorJob = new ImportOrchestratorJob(
                mediator,
                contextAccessor,
                integrationDataStoreClient,
                testQueueClient,
                Options.Create(new ImportJobConfiguration()),
                loggerFactory,
                auditLogger);

            JobExecutionException jobExecutionException = await Assert.ThrowsAsync<JobExecutionException>(async () => await orchestratorJob.ExecuteAsync(orchestratorJobInfo, testQueueClient, CancellationToken.None));
            ImportJobErrorResult resultDetails = (ImportJobErrorResult)jobExecutionException.Error;

            Assert.Equal(HttpStatusCode.BadRequest, resultDetails.HttpStatusCode);
            Assert.NotEmpty(resultDetails.ErrorMessage);
            Assert.True(jobExecutionException.IsCustomerCaused);

            _ = mediator.Received().PublishAsync(
                Arg.Is<ImportJobMetricsNotification>(
                    notification => notification.Id == orchestratorJobInfo.Id.ToString() &&
                    notification.Status == JobStatus.Failed.ToString() &&
                    notification.CreateTime == orchestratorJobInfo.CreateDate &&
                    notification.DataSize == 0 &&
                    notification.SucceededCount == 0 &&
                    notification.FailedCount == 0),
                Arg.Any<CancellationToken>());

            if (importMode == ImportMode.IncrementalLoad)
            {
                var incrementalImportProperties = new Dictionary<string, string>();
                incrementalImportProperties["JobId"] = orchestratorJobInfo.Id.ToString();
                incrementalImportProperties["SucceededResources"] = "0";
                incrementalImportProperties["FailedResources"] = "0";

                auditLogger.Received(1);
                auditLogger.Received().LogAudit(
                    auditAction: Arg.Any<AuditAction>(),
                    operation: Arg.Any<string>(),
                    resourceType: Arg.Any<string>(),
                    requestUri: Arg.Any<Uri>(),
                    statusCode: Arg.Any<HttpStatusCode?>(),
                    correlationId: Arg.Any<string>(),
                    callerIpAddress: Arg.Any<string>(),
                    callerClaims: Arg.Any<IReadOnlyCollection<KeyValuePair<string, string>>>(),
                    customHeaders: Arg.Any<IReadOnlyDictionary<string, string>>(),
                    operationType: Arg.Any<string>(),
                    callerAgent: Arg.Any<string>(),
                    additionalProperties: Arg.Is<IReadOnlyDictionary<string, string>>(dict =>
                                        dict.ContainsKey("JobId") && dict["JobId"].Equals(orchestratorJobInfo.Id.ToString()) &&
                                        dict.ContainsKey("SucceededResources") && dict["SucceededResources"].Equals("0") &&
                                        dict.ContainsKey("FailedResources") && dict["FailedResources"].Equals("0")));
            }
            else if (importMode == ImportMode.InitialLoad)
            {
                auditLogger.DidNotReceiveWithAnyArgs().LogAudit(
                               auditAction: default,
                               operation: default,
                               resourceType: default,
                               requestUri: default,
                               statusCode: default,
                               correlationId: default,
                               callerIpAddress: default,
                               callerClaims: default);
            }
        }

        [Theory]
        [InlineData(0, 1)]
        [InlineData(0, 3)]
        [InlineData(2, 3)]
        public async Task GivenShardedImport_WhenOrchestratorExecutes_ThenEnqueuesLocalProcessingJobsAndShardZeroReplicates(int shardId, byte numberOfShards)
        {
            // Arrange
            const long groupId = 42;
            var definition = CreateInput();
            definition.TypeId = (int)JobType.ImportOrchestrator;
            definition.ProcessingUnitBytesToRead = 5;
            var jobInfo = new JobInfo { Id = groupId, GroupId = groupId, QueueType = (byte)QueueType.Import, Definition = JsonConvert.SerializeObject(definition) };
            var storage = Substitute.For<IIntegrationDataStoreClient>();
            storage.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, object> { [IntegrationDataStoreClientConstants.BlobPropertyLength] = 13L });
            var localQueue = Substitute.For<IQueueClient>();
            localQueue.NumberOfShards.Returns(numberOfShards);
            localQueue.ShardId.Returns(shardId);
            string[] processingDefinitions = null;
            localQueue.EnqueueAsync(Arg.Any<byte>(), Arg.Any<string[]>(), Arg.Any<long?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    processingDefinitions = call.ArgAt<string[]>(1);
                    return Task.FromResult<IReadOnlyList<JobInfo>>(processingDefinitions.Select((_, index) => new JobInfo { Id = index + 1 }).ToList());
                });
            var remoteQueues = new List<IQueueClient>();
            for (int i = 1; i < numberOfShards; i++)
            {
                var remote = Substitute.For<IQueueClient>();
                localQueue.ForShard(i).Returns(remote);
                remoteQueues.Add(remote);
            }

            var defaultQueue = Substitute.For<IQueueClient>();
            var job = CreateOrchestratorJob(storage, defaultQueue);

            // Act
            var result = JsonConvert.DeserializeObject<ImportOrchestratorJobResult>(await job.ExecuteAsync(jobInfo, localQueue, CancellationToken.None));

            // Assert
            await localQueue.Received(1).EnqueueAsync((byte)QueueType.Import, Arg.Any<string[]>(), groupId, false, CancellationToken.None);
            Assert.Equal(3, result.CreatedJobs);
            var processingJobs = processingDefinitions.Select(JsonConvert.DeserializeObject<ImportProcessingJobDefinition>).OrderBy(x => x.Offset).ToList();
            Assert.Equal(new long[] { 0, 5, 10 }, processingJobs.Select(x => x.Offset));
            Assert.All(processingJobs, x =>
            {
                Assert.Equal((int)JobType.ImportProcessing, x.TypeId);
                Assert.Equal(groupId, x.GroupId);
                Assert.Equal(definition.Input[0].Url.ToString(), x.ResourceLocation);
            });
            foreach (var remote in remoteQueues)
            {
                if (shardId == 0)
                {
                    await remote.Received(1).EnqueueAsync((byte)QueueType.Import, Arg.Is<string[]>(x => x.Length == 1 && x[0] == jobInfo.Definition), groupId, false, CancellationToken.None);
                }
                else
                {
                    await remote.DidNotReceiveWithAnyArgs().EnqueueAsync(default, default, default, default, default);
                }
            }

            await defaultQueue.DidNotReceiveWithAnyArgs().EnqueueAsync(default, default, default, default, default);
        }

        [Fact]
        public async Task GivenRewriteSuffixes_WhenOrchestratorExecutes_ThenOneJobCarriesAllSuffixes()
        {
            const long groupId = 42;
            var definition = CreateInput();
            definition.RewriteContainerName = "big-data";
            definition.ResourceIdSuffixes = new[] { 0, 1, 2 };
            definition.ProcessingUnitBytesToRead = 5;
            var jobInfo = new JobInfo { Id = groupId, GroupId = groupId, QueueType = (byte)QueueType.Import, Definition = JsonConvert.SerializeObject(definition) };
            var storage = Substitute.For<IIntegrationDataStoreClient>();
            storage.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, object>
            {
                [IntegrationDataStoreClientConstants.BlobPropertyLength] = 100L,
                [IntegrationDataStoreClientConstants.BlobPropertyETag] = "etag",
            });
            var queue = Substitute.For<IQueueClient>();
            queue.NumberOfShards.Returns((byte)1);
            string[] definitions = null;
            queue.EnqueueAsync(Arg.Any<byte>(), Arg.Any<string[]>(), Arg.Any<long?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    definitions = call.ArgAt<string[]>(1);
                    return Task.FromResult<IReadOnlyList<JobInfo>>(definitions.Select((_, index) => new JobInfo { Id = index + 1 }).ToList());
                });

            await CreateOrchestratorJob(storage, queue).ExecuteAsync(jobInfo, queue, CancellationToken.None);

            var processing = JsonConvert.DeserializeObject<ImportProcessingJobDefinition>(Assert.Single(definitions));
            Assert.Equal(definition.ResourceIdSuffixes, processing.ResourceIdSuffixes);
            Assert.Equal(definition.Input[0].Url.ToString(), processing.ResourceLocation);
            Assert.Equal(0, processing.Offset);
            Assert.Equal(0, processing.BytesToRead);
        }

        [Fact]
        public async Task GivenReplicaEnqueueFailure_WhenOrchestratorExecutes_ThenFailureIsReportedBeforeLocalJobsAreEnqueued()
        {
            // Arrange
            var storage = Substitute.For<IIntegrationDataStoreClient>();
            storage.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, object> { [IntegrationDataStoreClientConstants.BlobPropertyLength] = 1L });
            var localQueue = Substitute.For<IQueueClient>();
            localQueue.NumberOfShards.Returns((byte)2);
            localQueue.ShardId.Returns(0);
            var remoteQueue = Substitute.For<IQueueClient>();
            localQueue.ForShard(1).Returns(remoteQueue);
            remoteQueue.EnqueueAsync(Arg.Any<byte>(), Arg.Any<string[]>(), Arg.Any<long?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns<Task<IReadOnlyList<JobInfo>>>(_ => throw new InvalidOperationException("replica enqueue failed"));
            var job = CreateOrchestratorJob(storage, localQueue);
            var jobInfo = new JobInfo { Id = 42, GroupId = 42, QueueType = (byte)QueueType.Import, Definition = JsonConvert.SerializeObject(CreateInput()) };

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(jobInfo, localQueue, CancellationToken.None));

            // Assert
            Assert.Contains("replica enqueue failed", Assert.IsType<ImportJobErrorResult>(exception.Error).ErrorMessage);
            await localQueue.DidNotReceiveWithAnyArgs().EnqueueAsync(default, default, default, default, default);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("relative-blob")]
        public async Task GivenMissingOrInvalidBlobUri_WhenOrchestratorExecutes_ThenFailureIsCustomerCaused(string blobUri)
        {
            // Arrange
            var input = CreateInput();
            input.Input[0].Url = blobUri == null ? null : new Uri(blobUri, UriKind.Relative);
            var queue = Substitute.For<IQueueClient>();
            var job = CreateOrchestratorJob(Substitute.For<IIntegrationDataStoreClient>(), queue);
            var jobInfo = new JobInfo { Definition = JsonConvert.SerializeObject(input) };

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(jobInfo, queue, CancellationToken.None));

            // Assert
            Assert.True(exception.IsCustomerCaused);
            Assert.Equal(HttpStatusCode.BadRequest, Assert.IsType<ImportJobErrorResult>(exception.Error).HttpStatusCode);
        }

        [Theory]
        [InlineData("before")]
        [InlineData("validation")]
        [InlineData("enqueue")]
        public async Task GivenCancellation_WhenOrchestratorExecutes_ThenCancellationIsPropagated(string cancellationStage)
        {
            // Arrange
            using var cancellationSource = new CancellationTokenSource();
            var canceled = new OperationCanceledException(cancellationSource.Token);
            var client = Substitute.For<IIntegrationDataStoreClient>();
            client.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                    {
                        if (cancellationStage == "validation")
                        {
                            cancellationSource.Cancel();
                        }

                        return cancellationStage == "validation"
                            ? Task.FromException<Dictionary<string, object>>(canceled)
                            : Task.FromResult(new Dictionary<string, object> { [IntegrationDataStoreClientConstants.BlobPropertyLength] = 1L });
                    });
            var queue = Substitute.For<IQueueClient>();
            queue.EnqueueAsync(Arg.Any<byte>(), Arg.Any<string[]>(), Arg.Any<long?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns<Task<IReadOnlyList<JobInfo>>>(_ =>
                    {
                        cancellationSource.Cancel();
                        throw canceled;
                    });
            var job = CreateOrchestratorJob(client, queue);
            var jobInfo = new JobInfo { Definition = JsonConvert.SerializeObject(CreateInput()) };
            if (cancellationStage == "before")
            {
                cancellationSource.Cancel();
            }

            // Act
            var exception = await Assert.ThrowsAsync<OperationCanceledException>(() => job.ExecuteAsync(jobInfo, queue, cancellationSource.Token));

            // Assert
            Assert.Equal(cancellationSource.Token, exception.CancellationToken);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GivenJobExecutionException_WhenOrchestratorExecutes_ThenFailureClassificationIsPreserved(bool isCustomerCaused)
        {
            // Arrange
            var client = Substitute.For<IIntegrationDataStoreClient>();
            var error = new ImportJobErrorResult { ErrorMessage = "Input failure.", HttpStatusCode = HttpStatusCode.BadRequest };
            client.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns<Task<Dictionary<string, object>>>(_ => throw new JobExecutionException(error.ErrorMessage, error, isCustomerCaused));
            var queue = Substitute.For<IQueueClient>();
            var job = CreateOrchestratorJob(client, queue);
            var jobInfo = new JobInfo { Definition = JsonConvert.SerializeObject(CreateInput()) };

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(jobInfo, queue, CancellationToken.None));

            // Assert
            Assert.Equal(isCustomerCaused, exception.IsCustomerCaused);
            Assert.Same(error, exception.Error);
        }

        [Fact]
        public async Task GivenUnrelatedCancellationDuringEnqueue_WhenOrchestratorExecutes_ThenFailureIsSystemCaused()
        {
            // Arrange
            var canceled = new OperationCanceledException(CancellationToken.None);
            var client = Substitute.For<IIntegrationDataStoreClient>();
            client.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, object> { [IntegrationDataStoreClientConstants.BlobPropertyLength] = 1L });
            var queue = Substitute.For<IQueueClient>();
            queue.EnqueueAsync(Arg.Any<byte>(), Arg.Any<string[]>(), Arg.Any<long?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns<Task<IReadOnlyList<JobInfo>>>(_ => throw canceled);
            var mediator = Substitute.For<IMediator>();
            var job = CreateOrchestratorJob(client, queue, mediator);
            var jobInfo = new JobInfo { Definition = JsonConvert.SerializeObject(CreateInput()) };

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(jobInfo, queue, CancellationToken.None));

            // Assert
            Assert.False(exception.IsCustomerCaused);
            var error = Assert.IsType<ImportJobErrorResult>(exception.Error);
            Assert.Equal(HttpStatusCode.InternalServerError, error.HttpStatusCode);
            Assert.Equal(canceled.Message, error.ErrorMessage);
            await mediator.Received(1).PublishAsync(
                Arg.Is<ImportJobMetricsNotification>(notification => notification.Status == JobStatus.Failed.ToString()),
                CancellationToken.None);
            await mediator.DidNotReceive().PublishAsync(
                Arg.Is<ImportJobMetricsNotification>(notification => notification.Status == JobStatus.Cancelled.ToString()),
                CancellationToken.None);
        }

        [Theory]
        [MemberData(nameof(JobFailureTestData.ClassificationCases), MemberType = typeof(JobFailureTestData))]
        public async Task GivenValidationFailure_WhenOrchestratorExecutes_ThenUnderlyingErrorsDetermineClassification(string scenario, bool expectedCustomerCaused)
        {
            // Arrange
            var failure = JobFailureTestData.CreateException(scenario);
            var client = Substitute.For<IIntegrationDataStoreClient>();
            client.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns<Task<Dictionary<string, object>>>(_ => throw failure);
            var queue = Substitute.For<IQueueClient>();
            var job = CreateOrchestratorJob(client, queue);
            var jobInfo = new JobInfo { Definition = JsonConvert.SerializeObject(CreateInput()) };

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(jobInfo, queue, CancellationToken.None));

            // Assert
            Assert.Equal(expectedCustomerCaused, exception.IsCustomerCaused);
            var error = Assert.IsType<ImportJobErrorResult>(exception.Error);
            Assert.Contains(failure.Message, error.ErrorDetails ?? error.ErrorMessage);
        }

        [Theory]
        [MemberData(nameof(JobFailureTestData.ClassificationCases), MemberType = typeof(JobFailureTestData))]
        public async Task GivenEnqueueFailure_WhenOrchestratorExecutes_ThenUnderlyingErrorsDetermineClassification(string scenario, bool expectedCustomerCaused)
        {
            // Arrange
            var failure = JobFailureTestData.CreateException(scenario);
            var client = Substitute.For<IIntegrationDataStoreClient>();
            client.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, object> { [IntegrationDataStoreClientConstants.BlobPropertyLength] = 1L });
            var queue = Substitute.For<IQueueClient>();
            queue.EnqueueAsync(Arg.Any<byte>(), Arg.Any<string[]>(), Arg.Any<long?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns<Task<IReadOnlyList<JobInfo>>>(_ => throw failure);
            var job = CreateOrchestratorJob(client, queue);
            var jobInfo = new JobInfo { Definition = JsonConvert.SerializeObject(CreateInput()) };

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(jobInfo, queue, CancellationToken.None));

            // Assert
            Assert.Equal(expectedCustomerCaused, exception.IsCustomerCaused);
            Assert.Contains(failure.Message, Assert.IsType<ImportJobErrorResult>(exception.Error).ErrorDetails);
        }

        [Theory]
        [MemberData(nameof(JobFailureTestData.FailureStatusCases), MemberType = typeof(JobFailureTestData))]
        public async Task GivenOrchestrationFailure_WhenExecuted_ThenStatusMatchesApi(string scenario, HttpStatusCode expectedStatus)
        {
            foreach (bool duringEnqueue in new[] { false, true })
            {
                // Arrange
                var failure = JobFailureTestData.CreateException(scenario);
                var client = Substitute.For<IIntegrationDataStoreClient>();
                client.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                    .Returns(_ => duringEnqueue
                        ? Task.FromResult(new Dictionary<string, object> { [IntegrationDataStoreClientConstants.BlobPropertyLength] = 1L })
                        : Task.FromException<Dictionary<string, object>>(failure));
                var queue = Substitute.For<IQueueClient>();
                queue.EnqueueAsync(Arg.Any<byte>(), Arg.Any<string[]>(), Arg.Any<long?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                    .Returns<Task<IReadOnlyList<JobInfo>>>(_ => throw failure);
                var job = CreateOrchestratorJob(client, queue);
                var jobInfo = new JobInfo { Definition = JsonConvert.SerializeObject(CreateInput()) };

                // Act
                var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(jobInfo, queue, CancellationToken.None));

                // Assert
                Assert.Equal(expectedStatus, Assert.IsType<ImportJobErrorResult>(exception.Error).HttpStatusCode);
                Assert.Equal(expectedStatus != HttpStatusCode.InternalServerError, exception.IsCustomerCaused);
            }
        }

        private static ImportOrchestratorJobDefinition CreateInput()
        {
            return new ImportOrchestratorJobDefinition
            {
                BaseUri = new Uri("http://dummy"),
                RequestUri = new Uri("http://dummy"),
                Input = new List<InputResource> { new InputResource { Type = "Patient", Url = new Uri("http://dummy") } },
            };
        }

        private static ImportOrchestratorJob CreateOrchestratorJob(IIntegrationDataStoreClient client, IQueueClient queue, IMediator mediator = null)
        {
            return new ImportOrchestratorJob(
                mediator ?? Substitute.For<IMediator>(),
                Substitute.For<RequestContextAccessor<IFhirRequestContext>>(),
                client,
                queue,
                Options.Create(new ImportJobConfiguration()),
                NullLoggerFactory.Instance,
                Substitute.For<IAuditLogger>());
        }

        [InlineData(ImportMode.InitialLoad)]
        [InlineData(ImportMode.IncrementalLoad)]
        [Theory]
        public async Task GivenAnOrchestratorJob_WhenIntegrationExceptionThrown_ThenJobShouldFailWithDetails(ImportMode importMode)
        {
            RequestContextAccessor<IFhirRequestContext> contextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            ILoggerFactory loggerFactory = new NullLoggerFactory();
            IIntegrationDataStoreClient integrationDataStoreClient = Substitute.For<IIntegrationDataStoreClient>();
            ImportOrchestratorJobDefinition importOrchestratorJobInputData = new ImportOrchestratorJobDefinition();
            IMediator mediator = Substitute.For<IMediator>();
            IAuditLogger auditLogger = Substitute.For<IAuditLogger>();

            importOrchestratorJobInputData.BaseUri = new Uri("http://dummy");
            var inputs = new List<InputResource>();
            inputs.Add(new InputResource() { Type = "Resource", Url = new Uri("http://dummy"), Etag = "dummy" });
            importOrchestratorJobInputData.Input = inputs;
            importOrchestratorJobInputData.InputFormat = "ndjson";
            importOrchestratorJobInputData.InputSource = new Uri("http://dummy");
            importOrchestratorJobInputData.RequestUri = new Uri("http://dummy");
            importOrchestratorJobInputData.ImportMode = importMode;

            integrationDataStoreClient.GetPropertiesAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns<Task<Dictionary<string, object>>>(_ =>
                {
                    throw new IntegrationDataStoreException("dummy", HttpStatusCode.Unauthorized);
                });
            TestQueueClient testQueueClient = new TestQueueClient();
            JobInfo orchestratorJobInfo = (await testQueueClient.EnqueueAsync(0, new string[] { JsonConvert.SerializeObject(importOrchestratorJobInputData) }, 1, false, CancellationToken.None)).First();

            ImportOrchestratorJob orchestratorJob = new ImportOrchestratorJob(
                mediator,
                contextAccessor,
                integrationDataStoreClient,
                testQueueClient,
                Options.Create(new ImportJobConfiguration()),
                loggerFactory,
                auditLogger);

            JobExecutionException jobExecutionException = await Assert.ThrowsAsync<JobExecutionException>(async () => await orchestratorJob.ExecuteAsync(orchestratorJobInfo, testQueueClient, CancellationToken.None));
            ImportJobErrorResult resultDetails = (ImportJobErrorResult)jobExecutionException.Error;

            Assert.Equal(HttpStatusCode.Unauthorized, resultDetails.HttpStatusCode);
            Assert.NotEmpty(resultDetails.ErrorMessage);

            _ = mediator.Received().PublishAsync(
                Arg.Is<ImportJobMetricsNotification>(
                    notification => notification.Id == orchestratorJobInfo.Id.ToString() &&
                    notification.Status == JobStatus.Failed.ToString() &&
                    notification.CreateTime == orchestratorJobInfo.CreateDate &&
                    notification.DataSize == 0 &&
                    notification.SucceededCount == 0 &&
                    notification.FailedCount == 0),
                Arg.Any<CancellationToken>());

            if (importMode == ImportMode.IncrementalLoad)
            {
                var incrementalImportProperties = new Dictionary<string, string>();
                incrementalImportProperties["JobId"] = orchestratorJobInfo.Id.ToString();
                incrementalImportProperties["SucceededResources"] = "0";
                incrementalImportProperties["FailedResources"] = "0";

                auditLogger.Received(1);
                auditLogger.Received().LogAudit(
                    auditAction: Arg.Any<AuditAction>(),
                    operation: Arg.Any<string>(),
                    resourceType: Arg.Any<string>(),
                    requestUri: Arg.Any<Uri>(),
                    statusCode: Arg.Any<HttpStatusCode?>(),
                    correlationId: Arg.Any<string>(),
                    callerIpAddress: Arg.Any<string>(),
                    callerClaims: Arg.Any<IReadOnlyCollection<KeyValuePair<string, string>>>(),
                    customHeaders: Arg.Any<IReadOnlyDictionary<string, string>>(),
                    operationType: Arg.Any<string>(),
                    callerAgent: Arg.Any<string>(),
                    additionalProperties: Arg.Is<IReadOnlyDictionary<string, string>>(dict =>
                                        dict.ContainsKey("JobId") && dict["JobId"].Equals(orchestratorJobInfo.Id.ToString()) &&
                                        dict.ContainsKey("SucceededResources") && dict["SucceededResources"].Equals("0") &&
                                        dict.ContainsKey("FailedResources") && dict["FailedResources"].Equals("0")));
            }
            else if (importMode == ImportMode.InitialLoad)
            {
                auditLogger.DidNotReceiveWithAnyArgs().LogAudit(
                               auditAction: default,
                               operation: default,
                               resourceType: default,
                               requestUri: default,
                               statusCode: default,
                               correlationId: default,
                               callerIpAddress: default,
                               callerClaims: default);
            }
        }
    }
}
