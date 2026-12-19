// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure;
using Medino;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Audit;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.SqlServer.Features.Operations.Import;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.JobManagement;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Operations.Import
{
    [Trait(Traits.OwningTeam, OwningTeam.FhirImport)]
    [Trait(Traits.Category, Categories.Import)]
    public class ImportProcessingJobTests
    {
        [Fact]
        public void GivenCompactResource_WhenSelectingShard_ThenOnlyOwnerReceivesItsId()
        {
            const string id = "patient-123";
            const string json = "{\"resourceType\":\"Patient\",\"id\":\"patient-123\"}";
            const int count = 32;
            int owner = SqlStoreClient.GetShardletId(id) % count;

            for (int shard = 0; shard < count; shard++)
            {
                Assert.Equal(shard == owner ? id : null, ImportProcessingJob.SelectResourceId(json, shard, count));
            }
        }

        [Fact]
        public void GivenMissingCompactId_WhenSelectingShard_ThenOnlyCentralReportsError()
        {
            const string json = "{\"resourceType\":\"Patient\"}";

            Assert.Throws<ArgumentException>(() => ImportProcessingJob.SelectResourceId(json, 0, 32));
            Assert.Null(ImportProcessingJob.SelectResourceId(json, 1, 32));
        }

        [Fact]
        public void GivenTextWithDifferentEndOfLines_WhenAccessingByOffsets_AllLinesAreRead()
        {
            var input = $"A123456789{"\n"}B123456789{"\r\n"}C123456789{"\n"}D123456789{"\r\n"}E123456789{"\n"}F123456789{"\r\n"}";
            var blobLength = input.Length;
            for (var bytesToRead = 1; bytesToRead < 100; bytesToRead++)
            {
                var outputLines = 0;
                var outputString = new StringBuilder();
                foreach (var offset in ImportOrchestratorJob.GetOffsets(blobLength, bytesToRead))
                {
                    using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(input)));
                    reader.BaseStream.Position = offset;
                    foreach (var line in ImportResourceLoader.ReadLines(offset, bytesToRead, reader))
                    {
                        outputLines++;
                        outputString.Append(line.Line);
                    }
                }

                Assert.Equal(input.Replace("\r\n", string.Empty).Replace("\n", string.Empty), outputString.ToString());
                Assert.Equal(6, outputLines);
            }
        }

        [Fact]
        public void GivenText_WhenAccessingByOffsets_AllLinesAreRead()
        {
            foreach (var endOfLine in new[] { "\n", "\r\n" })
            {
                // this will also check that empty lines are not read
                var input = $"A123456789{endOfLine}B123456789{endOfLine}C123456789{endOfLine}D123456789{endOfLine}{endOfLine}E123456789{endOfLine}";
                var blobLength = 50L + (5 * endOfLine.Length);
                for (var bytesToRead = 1; bytesToRead < 100; bytesToRead++)
                {
                    var outputLines = 0;
                    var outputString = new StringBuilder();
                    foreach (var offset in ImportOrchestratorJob.GetOffsets(blobLength, bytesToRead))
                    {
                        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(input)));
                        reader.BaseStream.Position = offset;
                        foreach (var line in ImportResourceLoader.ReadLines(offset, bytesToRead, reader))
                        {
                            outputLines++;
                            outputString.Append(line.Line);
                        }
                    }

                    Assert.Equal(input.Replace(endOfLine, string.Empty), outputString.ToString());
                    Assert.Equal(5, outputLines);
                }
            }
        }

        [Fact]
        public async Task GivenImportInput_WhenStartFromClean_ThenAllResoruceShouldBeImported()
        {
            ImportProcessingJobDefinition inputData = GetInputData();
            inputData.ResourceIdSuffix = "-copy1";
            ImportProcessingJobResult result = new ImportProcessingJobResult();
            await VerifyCommonImportAsync(inputData, result);
        }

        [Fact]
        public async Task GivenImportInput_WhenExceptionThrowForLoad_ThenJobExecutionExceptionShouldBeThrown()
        {
            ImportProcessingJobDefinition inputData = GetInputData();
            ImportProcessingJobResult result = new ImportProcessingJobResult();

            IImportResourceLoader loader = Substitute.For<IImportResourceLoader>();
            IImporter importer = Substitute.For<IImporter>();
            IImportErrorStore importErrorStore = Substitute.For<IImportErrorStore>();
            IImportErrorStoreFactory importErrorStoreFactory = Substitute.For<IImportErrorStoreFactory>();
            RequestContextAccessor<IFhirRequestContext> contextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            ILoggerFactory loggerFactory = new NullLoggerFactory();
            IMediator mediator = Substitute.For<IMediator>();
            IAuditLogger auditLogger = Substitute.For<IAuditLogger>();
            IQueueClient queueClient = Substitute.For<IQueueClient>();

            loader.LoadResources(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<ImportMode>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    Channel<ImportResource> resourceChannel = Channel.CreateUnbounded<ImportResource>();

                    Task loadTask = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(1));
                            throw new InvalidOperationException();
                        }
                        finally
                        {
                            resourceChannel.Writer.Complete();
                        }
                    });

                    return (resourceChannel, loadTask);
                });

            importer.Import(Arg.Any<Channel<ImportResource>>(), Arg.Any<IImportErrorStore>(), Arg.Any<ImportMode>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    return new ImportProcessingProgress();
                });

            ImportProcessingJob job = new ImportProcessingJob(
                                    mediator,
                                    queueClient,
                                    loader,
                                    importer,
                                    importErrorStoreFactory,
                                    contextAccessor,
                                    loggerFactory,
                                    auditLogger);

            await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(GetJobInfo(inputData, result), queueClient, CancellationToken.None));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenUnrelatedCancellation_WhenProcessingExecutes_ThenFailureIsSystemCaused(bool fromLoadTask)
        {
            // Arrange
            var canceled = new OperationCanceledException(CancellationToken.None);
            var loader = Substitute.For<IImportResourceLoader>();
            loader.LoadResources(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<ImportMode>(), Arg.Any<CancellationToken>())
                .Returns((Channel.CreateUnbounded<ImportResource>(), fromLoadTask ? Task.FromException(canceled) : Task.CompletedTask));
            var importer = Substitute.For<IImporter>();
            importer.Import(Arg.Any<Channel<ImportResource>>(), Arg.Any<IImportErrorStore>(), Arg.Any<ImportMode>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(_ => fromLoadTask ? Task.FromResult(new ImportProcessingProgress()) : Task.FromException<ImportProcessingProgress>(canceled));
            var job = CreateProcessingJob(loader, importer);

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(GetJobInfo(GetInputData(), null), Substitute.For<IQueueClient>(), CancellationToken.None));

            // Assert
            Assert.False(exception.IsCustomerCaused);
            Assert.Same(canceled, exception.InnerException);
            Assert.IsType<ImportJobErrorResult>(exception.Error);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not a blob URI")]
        public async Task GivenMissingOrInvalidBlobUri_WhenProcessingExecutes_ThenFailureIsCustomerCaused(string resourceLocation)
        {
            // Arrange
            var input = GetInputData();
            input.ResourceLocation = resourceLocation;
            var job = CreateProcessingJob();

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(GetJobInfo(input, null), Substitute.For<IQueueClient>(), CancellationToken.None));

            // Assert
            Assert.True(exception.IsCustomerCaused);
            Assert.Equal(HttpStatusCode.BadRequest, Assert.IsType<ImportJobErrorResult>(exception.Error).HttpStatusCode);
        }

        [Theory]
        [InlineData(SqlErrorCodes.Conflict, "duplicate resource keys")]
        [InlineData(FhirSqlErrorCodes.SurrogateIdCollision, "lastUpdated")]
        public async Task GivenDuplicateResourceConflict_WhenProcessingExecutes_ThenFailureIsCustomerCaused(int errorCode, string expectedGuidance)
        {
            // Arrange
            var importer = Substitute.For<IImporter>();
            var conflict = SqlExceptionFactory.GetSqlException(errorCode, "Duplicate resource keys.");
            importer.Import(Arg.Any<Channel<ImportResource>>(), Arg.Any<IImportErrorStore>(), Arg.Any<ImportMode>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns<Task<ImportProcessingProgress>>(_ => throw conflict);
            var job = CreateProcessingJob(importer: importer);

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(GetJobInfo(GetInputData(), null), Substitute.For<IQueueClient>(), CancellationToken.None));

            // Assert
            Assert.True(exception.IsCustomerCaused);
            Assert.Same(conflict, exception.InnerException);
            var error = Assert.IsType<ImportJobErrorResult>(exception.Error);
            Assert.Equal(HttpStatusCode.BadRequest, error.HttpStatusCode);
            Assert.Contains(expectedGuidance, error.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GivenCancellation_WhenProcessingExecutes_ThenCancellationIsPropagated(bool cancelBeforeExecution)
        {
            // Arrange
            using var cancellationSource = new CancellationTokenSource();
            var loader = Substitute.For<IImportResourceLoader>();
            var canceled = new OperationCanceledException(cancellationSource.Token);
            loader.LoadResources(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<ImportMode>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                    {
                        cancellationSource.Cancel();
                        return (Channel.CreateUnbounded<ImportResource>(), Task.FromException(canceled));
                    });
            var job = CreateProcessingJob(loader);
            if (cancelBeforeExecution)
            {
                cancellationSource.Cancel();
            }

            // Act
            var exception = await Assert.ThrowsAsync<OperationCanceledException>(() => job.ExecuteAsync(GetJobInfo(GetInputData(), null), Substitute.For<IQueueClient>(), cancellationSource.Token));

            // Assert
            Assert.Equal(cancellationSource.Token, exception.CancellationToken);
        }

        [Theory]
        [MemberData(nameof(JobFailureTestData.ClassificationCases), MemberType = typeof(JobFailureTestData))]
        public async Task GivenImporterFailure_WhenProcessingExecutes_ThenUnderlyingErrorsDetermineClassification(string scenario, bool expectedCustomerCaused)
        {
            // Arrange
            var failure = JobFailureTestData.CreateException(scenario);
            var importer = Substitute.For<IImporter>();
            importer.Import(Arg.Any<Channel<ImportResource>>(), Arg.Any<IImportErrorStore>(), Arg.Any<ImportMode>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns<Task<ImportProcessingProgress>>(_ => throw failure);
            var job = CreateProcessingJob(importer: importer);

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(GetJobInfo(GetInputData(), null), Substitute.For<IQueueClient>(), CancellationToken.None));

            // Assert
            Assert.Equal(expectedCustomerCaused, exception.IsCustomerCaused);
            Assert.Same(failure, exception.InnerException);
            Assert.Contains(failure.Message, Assert.IsType<ImportJobErrorResult>(exception.Error).ErrorDetails);
        }

        [Theory]
        [MemberData(nameof(JobFailureTestData.ClassificationCases), MemberType = typeof(JobFailureTestData))]
        public async Task GivenLoaderFailure_WhenProcessingExecutes_ThenUnderlyingErrorsDetermineClassification(string scenario, bool expectedCustomerCaused)
        {
            // Arrange
            var failure = JobFailureTestData.CreateException(scenario);
            var loader = Substitute.For<IImportResourceLoader>();
            loader.LoadResources(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<ImportMode>(), Arg.Any<CancellationToken>())
                .Returns((Channel.CreateUnbounded<ImportResource>(), Task.FromException(failure)));
            var job = CreateProcessingJob(loader);

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(GetJobInfo(GetInputData(), null), Substitute.For<IQueueClient>(), CancellationToken.None));

            // Assert
            Assert.Equal(expectedCustomerCaused, exception.IsCustomerCaused);
            Assert.Same(failure, exception.InnerException);
        }

        [Theory]
        [MemberData(nameof(JobFailureTestData.FailureStatusCases), MemberType = typeof(JobFailureTestData))]
        public async Task GivenProcessingFailure_WhenExecuted_ThenCustomerErrorsKeepTheirMessageAndAreNotLoggedAsErrors(string scenario, HttpStatusCode expectedStatus)
        {
            foreach (bool fromLoadTask in new[] { false, true })
            {
                // Arrange
                var failure = JobFailureTestData.CreateException(scenario);
                var loader = Substitute.For<IImportResourceLoader>();
                loader.LoadResources(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<ImportMode>(), Arg.Any<CancellationToken>())
                    .Returns((Channel.CreateUnbounded<ImportResource>(), fromLoadTask ? Task.FromException(failure) : Task.CompletedTask));
                var importer = Substitute.For<IImporter>();
                importer.Import(Arg.Any<Channel<ImportResource>>(), Arg.Any<IImportErrorStore>(), Arg.Any<ImportMode>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                    .Returns(_ => fromLoadTask ? Task.FromResult(new ImportProcessingProgress()) : Task.FromException<ImportProcessingProgress>(failure));
                var logger = Substitute.For<ILogger>();
                var loggerFactory = Substitute.For<ILoggerFactory>();
                loggerFactory.CreateLogger(Arg.Any<string>()).Returns(logger);
                var job = CreateProcessingJob(loader, importer, loggerFactory);

                // Act
                var exception = await Assert.ThrowsAsync<JobExecutionException>(() => job.ExecuteAsync(GetJobInfo(GetInputData(), null), Substitute.For<IQueueClient>(), CancellationToken.None));

                // Assert
                var error = Assert.IsType<ImportJobErrorResult>(exception.Error);
                Assert.Equal(expectedStatus, error.HttpStatusCode);
                var errorLogs = logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log) && (LogLevel)call.GetArguments()[0] == LogLevel.Error);
                if (expectedStatus != HttpStatusCode.InternalServerError)
                {
                    Assert.Equal(failure.Message, error.ErrorMessage);
                    Assert.Empty(errorLogs);
                    Assert.Contains(logger.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ILogger.Log) && (LogLevel)call.GetArguments()[0] == LogLevel.Warning);
                }
                else
                {
                    Assert.NotEmpty(errorLogs);
                }
            }
        }

        private static ImportProcessingJob CreateProcessingJob(IImportResourceLoader loader = null, IImporter importer = null, ILoggerFactory loggerFactory = null)
        {
            var errorStoreFactory = Substitute.For<IImportErrorStoreFactory>();
            errorStoreFactory.InitializeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Substitute.For<IImportErrorStore>());
            if (importer == null)
            {
                importer = Substitute.For<IImporter>();
                importer.Import(Arg.Any<Channel<ImportResource>>(), Arg.Any<IImportErrorStore>(), Arg.Any<ImportMode>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                    .Returns(new ImportProcessingProgress());
            }

            return new ImportProcessingJob(
                Substitute.For<IMediator>(),
                Substitute.For<IQueueClient>(),
                loader ?? Substitute.For<IImportResourceLoader>(),
                importer,
                errorStoreFactory,
                Substitute.For<RequestContextAccessor<IFhirRequestContext>>(),
                loggerFactory ?? NullLoggerFactory.Instance,
                Substitute.For<IAuditLogger>());
        }

        [Fact]
        public async Task GivenImportInput_WhenImporterThrowsBadRequestException_ThenJobShouldFailWithBadRequest()
        {
            // Arrange
            var badRequestException = new BadRequestException("Invalid import input.");
            var inputData = GetInputData();
            var loader = Substitute.For<IImportResourceLoader>();
            var importer = Substitute.For<IImporter>();
            var importErrorStore = Substitute.For<IImportErrorStore>();
            var importErrorStoreFactory = Substitute.For<IImportErrorStoreFactory>();
            var resourceChannel = Channel.CreateUnbounded<ImportResource>();
            resourceChannel.Writer.Complete();

            loader.LoadResources(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<ImportMode>(), Arg.Any<CancellationToken>())
                .Returns((resourceChannel, Task.CompletedTask));
            importErrorStoreFactory.InitializeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(importErrorStore);
            importer.Import(Arg.Any<Channel<ImportResource>>(), Arg.Any<IImportErrorStore>(), Arg.Any<ImportMode>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<ImportProcessingProgress>(badRequestException));

            var job = new ImportProcessingJob(
                Substitute.For<IMediator>(),
                Substitute.For<IQueueClient>(),
                loader,
                importer,
                importErrorStoreFactory,
                Substitute.For<RequestContextAccessor<IFhirRequestContext>>(),
                NullLoggerFactory.Instance,
                Substitute.For<IAuditLogger>());

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(
                () => job.ExecuteAsync(GetJobInfo(inputData, null), Substitute.For<IQueueClient>(), CancellationToken.None));

            // Assert
            var error = Assert.IsType<ImportJobErrorResult>(exception.Error);
            Assert.Equal(HttpStatusCode.BadRequest, error.HttpStatusCode);
            Assert.Same(badRequestException, exception.InnerException);
        }

        [Fact]
        public async Task GivenErrorContainerRejectedByStore_WhenExecuted_ThenJobShouldFailWithBadRequest()
        {
            // Arrange
            ImportProcessingJobDefinition inputData = GetInputData();
            inputData.ErrorContainerName = "public-container";
            var storeException = new IntegrationDataStoreException("The error container allows public access.", HttpStatusCode.BadRequest);
            var importErrorStoreFactory = Substitute.For<IImportErrorStoreFactory>();
            importErrorStoreFactory.InitializeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<IImportErrorStore>(storeException));

            var job = new ImportProcessingJob(
                Substitute.For<IMediator>(),
                Substitute.For<IQueueClient>(),
                Substitute.For<IImportResourceLoader>(),
                Substitute.For<IImporter>(),
                importErrorStoreFactory,
                Substitute.For<RequestContextAccessor<IFhirRequestContext>>(),
                NullLoggerFactory.Instance,
                Substitute.For<IAuditLogger>());

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(
                () => job.ExecuteAsync(GetJobInfo(inputData, null), CancellationToken.None));

            // Assert
            var error = Assert.IsType<ImportJobErrorResult>(exception.Error);
            Assert.Equal(HttpStatusCode.BadRequest, error.HttpStatusCode);
            Assert.Equal(storeException.Message, error.ErrorMessage);
            Assert.True(exception.IsCustomerCaused);
            Assert.Same(storeException, exception.InnerException);
        }

        [Fact]
        public async Task GivenStorageBadRequestWrappedByStore_WhenExecuted_ThenJobShouldFailWithInternalServerError()
        {
            // Arrange
            ImportProcessingJobDefinition inputData = GetInputData();
            inputData.ErrorContainerName = "private-container";
            var storeException = new IntegrationDataStoreException(new RequestFailedException(400, "Raw storage error."), HttpStatusCode.BadRequest);
            var importErrorStoreFactory = Substitute.For<IImportErrorStoreFactory>();
            importErrorStoreFactory.InitializeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<IImportErrorStore>(storeException));

            var job = new ImportProcessingJob(
                Substitute.For<IMediator>(),
                Substitute.For<IQueueClient>(),
                Substitute.For<IImportResourceLoader>(),
                Substitute.For<IImporter>(),
                importErrorStoreFactory,
                Substitute.For<RequestContextAccessor<IFhirRequestContext>>(),
                NullLoggerFactory.Instance,
                Substitute.For<IAuditLogger>());

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(
                () => job.ExecuteAsync(GetJobInfo(inputData, null), CancellationToken.None));

            // Assert
            var error = Assert.IsType<ImportJobErrorResult>(exception.Error);
            Assert.Equal(HttpStatusCode.InternalServerError, error.HttpStatusCode);
            Assert.False(exception.IsCustomerCaused);
            Assert.Same(storeException, exception.InnerException);
        }

        [Fact]
        public async Task GivenErrorContainerAccessDenied_WhenExecuted_ThenFailureIsCustomerCaused()
        {
            // Arrange
            ImportProcessingJobDefinition inputData = GetInputData();
            inputData.ErrorContainerName = "private-container";
            var storeException = new IntegrationDataStoreException(
                new InsufficientAccessException("Failed to create container for fhirlogs:Patient1_2.ndjson", new RequestFailedException(403, "AuthorizationFailure")),
                HttpStatusCode.Forbidden);
            var importErrorStoreFactory = Substitute.For<IImportErrorStoreFactory>();
            importErrorStoreFactory.InitializeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<IImportErrorStore>(storeException));

            var job = new ImportProcessingJob(
                Substitute.For<IMediator>(),
                Substitute.For<IQueueClient>(),
                Substitute.For<IImportResourceLoader>(),
                Substitute.For<IImporter>(),
                importErrorStoreFactory,
                Substitute.For<RequestContextAccessor<IFhirRequestContext>>(),
                NullLoggerFactory.Instance,
                Substitute.For<IAuditLogger>());

            // Act
            var exception = await Assert.ThrowsAsync<JobExecutionException>(
                () => job.ExecuteAsync(GetJobInfo(inputData, null), CancellationToken.None));

            // Assert
            var error = Assert.IsType<ImportJobErrorResult>(exception.Error);
            Assert.Equal(HttpStatusCode.BadRequest, error.HttpStatusCode);
            Assert.True(exception.IsCustomerCaused);
            Assert.Same(storeException, exception.InnerException);
        }

        [Fact]
        public async Task GivenImportInputWithErrorContainerName_WhenExecuted_ThenErrorContainerNameShouldBeUsed()
        {
            // Arrange
            ImportProcessingJobDefinition inputData = GetInputData();
            inputData.ErrorContainerName = "custom-error-container";
            ImportProcessingJobResult result = new ImportProcessingJobResult();

            IImportResourceLoader loader = Substitute.For<IImportResourceLoader>();
            IImporter importer = Substitute.For<IImporter>();
            IImportErrorStore importErrorStore = Substitute.For<IImportErrorStore>();
            IImportErrorStoreFactory importErrorStoreFactory = Substitute.For<IImportErrorStoreFactory>();
            RequestContextAccessor<IFhirRequestContext> contextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            ILoggerFactory loggerFactory = new NullLoggerFactory();
            IMediator mediator = Substitute.For<IMediator>();
            IAuditLogger auditLogger = Substitute.For<IAuditLogger>();
            IQueueClient queueClient = Substitute.For<IQueueClient>();

            // Setup the mock loader to return a channel and task
            loader.LoadResources(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<ImportMode>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    Channel<ImportResource> resourceChannel = Channel.CreateUnbounded<ImportResource>();
                    Task loadTask = Task.CompletedTask;
                    resourceChannel.Writer.Complete();
                    return (resourceChannel, loadTask);
                });

            // Setup the import error store
            importErrorStore.ErrorFileLocation.Returns("error-location");

            // Setup the error store factory with custom container
            importErrorStoreFactory.InitializeAsync(
                Arg.Is<string>(container => container == "custom-error-container"),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
                .Returns(importErrorStore);

            importer.Import(Arg.Any<Channel<ImportResource>>(), Arg.Any<IImportErrorStore>(), Arg.Any<ImportMode>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new ImportProcessingProgress());

            var job = new ImportProcessingJob(
                mediator,
                queueClient,
                loader,
                importer,
                importErrorStoreFactory,
                contextAccessor,
                loggerFactory,
                auditLogger);

            // Act
            await job.ExecuteAsync(GetJobInfo(inputData, result), queueClient, CancellationToken.None);

            // Assert
            await importErrorStoreFactory.Received(1).InitializeAsync(
                Arg.Is<string>(container => container == "custom-error-container"),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenImportInputWithoutErrorContainerName_WhenExecuted_ThenDefaultErrorContainerShouldBeUsed()
        {
            // Arrange
            ImportProcessingJobDefinition inputData = GetInputData();
            inputData.ErrorContainerName = null; // No custom error container name
            ImportProcessingJobResult result = new ImportProcessingJobResult();

            IImportResourceLoader loader = Substitute.For<IImportResourceLoader>();
            IImporter importer = Substitute.For<IImporter>();
            IImportErrorStore importErrorStore = Substitute.For<IImportErrorStore>();
            IImportErrorStoreFactory importErrorStoreFactory = Substitute.For<IImportErrorStoreFactory>();
            RequestContextAccessor<IFhirRequestContext> contextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            ILoggerFactory loggerFactory = new NullLoggerFactory();
            IMediator mediator = Substitute.For<IMediator>();
            IAuditLogger auditLogger = Substitute.For<IAuditLogger>();
            IQueueClient queueClient = Substitute.For<IQueueClient>();

            // Setup the mock loader to return a channel and task
            loader.LoadResources(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<ImportMode>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    Channel<ImportResource> resourceChannel = Channel.CreateUnbounded<ImportResource>();
                    Task loadTask = Task.CompletedTask;
                    resourceChannel.Writer.Complete();
                    return (resourceChannel, loadTask);
                });

            // Setup the import error store
            importErrorStore.ErrorFileLocation.Returns("error-location");

            // Setup the error store factory without custom container (default method)
            importErrorStoreFactory.InitializeAsync(
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
                .Returns(importErrorStore);

            importer.Import(Arg.Any<Channel<ImportResource>>(), Arg.Any<IImportErrorStore>(), Arg.Any<ImportMode>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new ImportProcessingProgress());

            var job = new ImportProcessingJob(
                mediator,
                queueClient,
                loader,
                importer,
                importErrorStoreFactory,
                contextAccessor,
                loggerFactory,
                auditLogger);

            // Act
            await job.ExecuteAsync(GetJobInfo(inputData, result), queueClient, CancellationToken.None);

            // Assert
            await importErrorStoreFactory.Received(1).InitializeAsync(
                Arg.Any<string>(),
                Arg.Any<CancellationToken>());

            // And verify the overload with container name was NOT called
            await importErrorStoreFactory.DidNotReceive().InitializeAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>());
        }

        private static async Task VerifyCommonImportAsync(ImportProcessingJobDefinition inputData, ImportProcessingJobResult currentResult)
        {
            long succeedCountFromProgress = currentResult.SucceededResources;
            long failedCountFromProgress = currentResult.FailedResources;

            IImportResourceLoader loader = Substitute.For<IImportResourceLoader>();
            IImporter importer = Substitute.For<IImporter>();
            IImportErrorStore importErrorStore = Substitute.For<IImportErrorStore>();
            IImportErrorStoreFactory importErrorStoreFactory = Substitute.For<IImportErrorStoreFactory>();
            RequestContextAccessor<IFhirRequestContext> contextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            ILoggerFactory loggerFactory = new NullLoggerFactory();
            IMediator mediator = Substitute.For<IMediator>();
            IAuditLogger auditLogger = Substitute.For<IAuditLogger>();
            IQueueClient queueClient = Substitute.For<IQueueClient>();

            loader.LoadResources(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<ImportMode>(), Arg.Any<CancellationToken>(), Arg.Any<Func<string, string>>(), Arg.Any<string>(), Arg.Any<Uri>())
                .Returns(callInfo =>
                {
                    Channel<ImportResource> resourceChannel = Channel.CreateUnbounded<ImportResource>();

                    Task loadTask = Task.Run(async () =>
                    {
                        var resourceWrapper = new ResourceWrapper(
                            Guid.NewGuid().ToString(),
                            "0",
                            "Patient",
                            new RawResource(Guid.NewGuid().ToString(), Fhir.Core.Models.FhirResourceFormat.Json, true),
                            new ResourceRequest("POST"),
                            DateTimeOffset.UtcNow,
                            false,
                            null,
                            null,
                            null,
                            "SearchParam");

                        await resourceChannel.Writer.WriteAsync(new ImportResource(0, 0, 0, false, false, false, resourceWrapper));
                        await resourceChannel.Writer.WriteAsync(new ImportResource(1, 0, "Error"));
                        resourceChannel.Writer.Complete();
                    });

                    return (resourceChannel, loadTask);
                });

            importer.Import(Arg.Any<Channel<ImportResource>>(), Arg.Any<IImportErrorStore>(), Arg.Any<ImportMode>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(async callInfo =>
                {
                    Channel<ImportResource> resourceChannel = (Channel<ImportResource>)callInfo[0];
                    var progress = new ImportProcessingProgress
                    {
                        DatabaseMilliseconds = 303,
                    };
                    await foreach (var resource in resourceChannel.Reader.ReadAllAsync())
                    {
                        if (string.IsNullOrEmpty(resource.ImportError))
                        {
                            progress.SucceededResources++;
                        }
                        else
                        {
                            progress.FailedResources++;
                        }
                    }

                    return progress;
                });

            var job = new ImportProcessingJob(mediator, queueClient, loader, importer, importErrorStoreFactory, contextAccessor, loggerFactory, auditLogger);

            string resultString = await job.ExecuteAsync(GetJobInfo(inputData, currentResult), queueClient, CancellationToken.None);
            ImportProcessingJobResult result = JsonConvert.DeserializeObject<ImportProcessingJobResult>(resultString);
            Assert.Equal(1 + failedCountFromProgress, result.FailedResources);
            Assert.Equal(1 + succeedCountFromProgress, result.SucceededResources);
            Assert.True(result.ClockMilliseconds >= 0);
            Assert.Equal(303, result.DatabaseMilliseconds);
            loader.Received(1).LoadResources(
                Arg.Any<string>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<ImportMode>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<Func<string, string>>(),
                "-copy1",
                new Uri("http://dummy"));
        }

        private ImportProcessingJobDefinition GetInputData()
        {
            var inputData = new ImportProcessingJobDefinition();
            inputData.BaseUriString = "http://dummy";
            inputData.ResourceLocation = "http://dummy";
            inputData.ResourceType = "Patient";
            inputData.UriString = "http://dummy";

            return inputData;
        }

        private static JobInfo GetJobInfo(ImportProcessingJobDefinition data, ImportProcessingJobResult result)
        {
            var jobInfo = new JobInfo
            {
                Definition = JsonConvert.SerializeObject(data),
                Result = result != null ? JsonConvert.SerializeObject(result) : null,
            };

            return jobInfo;
        }
    }
}
