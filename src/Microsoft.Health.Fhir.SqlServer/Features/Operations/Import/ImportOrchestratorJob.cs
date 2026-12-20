// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Azure.Identity;
using EnsureThat;
using Hl7.Fhir.Rest;
using Hl7.Fhir.Utility;
using Medino;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core;
using Microsoft.Health.Core.Features.Audit;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Audit;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Operations.Import.Models;
using Microsoft.Health.JobManagement;
using Newtonsoft.Json;
using Polly;
using JobStatus = Microsoft.Health.JobManagement.JobStatus;

namespace Microsoft.Health.Fhir.SqlServer.Features.Operations.Import
{
    [JobTypeId((int)JobType.ImportOrchestrator)]
    public class ImportOrchestratorJob : IJob
    {
        private readonly IMediator _mediator;
        private readonly RequestContextAccessor<IFhirRequestContext> _contextAccessor;
        private ImportJobConfiguration _importConfiguration;
        private ILogger<ImportOrchestratorJob> _logger;
        private IIntegrationDataStoreClient _integrationDataStoreClient;
        private readonly IAuditLogger _auditLogger;
        internal const string DefaultCallerAgent = "Microsoft.Health.Fhir.Server";
        private const int BytesToReadDefault = 1000 * 10000;
        private static readonly AsyncPolicy _timeoutRetries = Policy
            .Handle<SqlException>(ex => ex.IsExecutionTimeout())
            .WaitAndRetryAsync(3, _ => TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(1000, 5000)));

        public ImportOrchestratorJob(
            IMediator mediator,
            RequestContextAccessor<IFhirRequestContext> contextAccessor,
            IIntegrationDataStoreClient integrationDataStoreClient,
            IQueueClient queueClient,
            IOptions<ImportJobConfiguration> importConfiguration,
            ILoggerFactory loggerFactory,
            IAuditLogger auditLogger)
        {
            EnsureArg.IsNotNull(mediator, nameof(mediator));
            EnsureArg.IsNotNull(contextAccessor, nameof(contextAccessor));
            EnsureArg.IsNotNull(integrationDataStoreClient, nameof(integrationDataStoreClient));
            EnsureArg.IsNotNull(queueClient, nameof(queueClient));
            EnsureArg.IsNotNull(importConfiguration?.Value, nameof(importConfiguration));
            EnsureArg.IsNotNull(loggerFactory, nameof(loggerFactory));
            EnsureArg.IsNotNull(auditLogger, nameof(auditLogger));

            _mediator = mediator;
            _contextAccessor = contextAccessor;
            _integrationDataStoreClient = integrationDataStoreClient;
            _importConfiguration = importConfiguration.Value;
            _logger = loggerFactory.CreateLogger<ImportOrchestratorJob>();
            _auditLogger = auditLogger;

            PollingPeriodSec = _importConfiguration.PollingFrequencyInSeconds;
        }

        public int PollingPeriodSec { get; set; }

        public Task<string> ExecuteAsync(JobInfo jobInfo, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("Import orchestrator jobs must be executed with the shard-specific queue client.");
        }

        public async Task<string> ExecuteAsync(JobInfo jobInfo, IQueueClient queueClient, CancellationToken cancellationToken)
        {
            var inputData = jobInfo.DeserializeDefinition<ImportOrchestratorJobDefinition>();
            var fhirRequestContext = new FhirRequestContext(
                    method: "Import",
                    uriString: inputData.RequestUri.ToString(),
                    baseUriString: inputData.BaseUri.ToString(),
                    correlationId: jobInfo.Id.ToString(),
                    requestHeaders: new Dictionary<string, StringValues>(),
                    responseHeaders: new Dictionary<string, StringValues>())
            {
                IsBackgroundTask = true,
            };
            _contextAccessor.RequestContext = fhirRequestContext;

            var result = new ImportOrchestratorJobResult();
            result.Request = inputData.RequestUri.ToString();
            ImportJobErrorResult errorResult = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (inputData.RewriteContainerName != null && queueClient.NumberOfShards != 1)
                {
                    throw new JobExecutionException("Rewrite-only import requires exactly one shard.", new ImportJobErrorResult { ErrorMessage = "Rewrite-only import requires exactly one shard.", HttpStatusCode = HttpStatusCode.BadRequest }, true);
                }

                await ValidateResourcesAsync(inputData, cancellationToken);
                _logger.LogJobInformation(jobInfo, "Input resources validated.");

                if (queueClient.ShardId == 0)
                {
                    for (int shardId = 1; shardId < queueClient.NumberOfShards; shardId++)
                    {
                        await _timeoutRetries.ExecuteAsync(() => queueClient.ForShard(shardId).EnqueueAsync(jobInfo.QueueType, new[] { jobInfo.Definition }, jobInfo.GroupId, false, cancellationToken));
                    }
                }

                await EnqueueProcessingJobsAsync(jobInfo, inputData, result, queueClient, cancellationToken);
                _logger.LogJobInformation(jobInfo, "Registration of processing jobs completed.");
            }
            catch (Exception ex) when ((ex is OperationCanceledException || ex is TaskCanceledException) && cancellationToken.IsCancellationRequested)
            {
                _logger.LogJobInformation(ex, jobInfo, "Import job canceled from cancellation token. {Message}", ex.Message);
                await SendNotification(JobStatus.Cancelled, jobInfo, 0, 0, result.TotalBytes, inputData.ImportMode, fhirRequestContext, _logger, _auditLogger, _mediator);
                throw;
            }
            catch (OperationCanceledException ex)
            {
                _logger.LogJobInformation(ex, jobInfo, "Import job canceled. {Message}", ex.Message);
                errorResult = new ImportJobErrorResult() { ErrorMessage = ex.Message, HttpStatusCode = HttpStatusCode.BadRequest };
                await SendNotification(JobStatus.Cancelled, jobInfo, 0, 0, result.TotalBytes, inputData.ImportMode, fhirRequestContext, _logger, _auditLogger, _mediator);
                throw new JobExecutionException(errorResult.ErrorMessage, errorResult, false);
            }
            catch (IntegrationDataStoreException ex)
            {
                _logger.LogJobInformation(ex, jobInfo, "Failed to access input files.");
                errorResult = new ImportJobErrorResult() { ErrorMessage = ex.Message, HttpStatusCode = ex.StatusCode };
                await SendNotification(JobStatus.Failed, jobInfo, 0, 0, result.TotalBytes, inputData.ImportMode, fhirRequestContext, _logger, _auditLogger, _mediator);
                throw new JobExecutionException(errorResult.ErrorMessage, errorResult, true);
            }
            catch (JobExecutionException ex)
            {
                errorResult = ex.Error != null ? (ImportJobErrorResult)ex.Error : new ImportJobErrorResult() { ErrorMessage = ex.Message, ErrorDetails = ex.ToString() };
                if (errorResult.HttpStatusCode == 0)
                {
                    errorResult.HttpStatusCode = HttpStatusCode.InternalServerError;
                }

                if (errorResult.HttpStatusCode == HttpStatusCode.InternalServerError)
                {
                    _logger.LogJobError(ex, jobInfo, "Failed to register processing jobs.");
                }
                else
                {
                    _logger.LogJobInformation(ex, jobInfo, "Failed to register processing jobs.");
                }

                await SendNotification(JobStatus.Failed, jobInfo, 0, 0, result.TotalBytes, inputData.ImportMode, fhirRequestContext, _logger, _auditLogger, _mediator);
                throw new JobExecutionException(errorResult.ErrorMessage, errorResult, ex, ex.IsCustomerCaused);
            }
            catch (CredentialUnavailableException ex)
            {
                _logger.LogJobError(ex, jobInfo, "Failed to register processing jobs. -CredentialUnavailableException");
                errorResult = new ImportJobErrorResult() { ErrorMessage = "Managed Identity cannot access storage account.", ErrorDetails = ex.ToString(), HttpStatusCode = HttpStatusCode.BadRequest };
                await SendNotification(JobStatus.Failed, jobInfo, 0, 0, result.TotalBytes, inputData.ImportMode, fhirRequestContext, _logger, _auditLogger, _mediator);
                throw new JobExecutionException(errorResult.ErrorMessage, errorResult, true);
            }
            catch (AuthenticationFailedException ex)
            {
                _logger.LogJobError(ex, jobInfo, "Failed to register processing jobs. -AuthenticationFailedException");
                errorResult = new ImportJobErrorResult() { ErrorMessage = "Managed Identity Credential authentication failed", ErrorDetails = ex.ToString(), HttpStatusCode = HttpStatusCode.BadRequest };
                await SendNotification(JobStatus.Failed, jobInfo, 0, 0, result.TotalBytes, inputData.ImportMode, fhirRequestContext, _logger, _auditLogger, _mediator);
                throw new JobExecutionException(errorResult.ErrorMessage, errorResult, true);
            }
            catch (Exception ex)
            {
                bool isCustomerCaused = ex.IsCustomerCaused();
                if (isCustomerCaused)
                {
                    _logger.LogJobWarning(ex, jobInfo, "Failed to register processing jobs due to a customer-caused error.");
                }
                else
                {
                    _logger.LogJobError(ex, jobInfo, "Failed to register processing jobs.");
                }

                errorResult = new ImportJobErrorResult() { ErrorMessage = ex.Message, ErrorDetails = ex.ToString(), HttpStatusCode = ex.GetJobFailureStatusCode() };
                await SendNotification(JobStatus.Failed, jobInfo, 0, 0, result.TotalBytes, inputData.ImportMode, fhirRequestContext, _logger, _auditLogger, _mediator);
                throw new JobExecutionException(errorResult.ErrorMessage, errorResult, ex, isCustomerCaused);
            }

            return JsonConvert.SerializeObject(result);
        }

        private async Task ValidateResourcesAsync(ImportOrchestratorJobDefinition inputData, CancellationToken cancellationToken)
        {
            await Parallel.ForEachAsync(inputData.Input, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (input, cancel) =>
            {
                if (input.Url == null || !input.Url.IsAbsoluteUri)
                {
                    var errorResult = new ImportJobErrorResult { ErrorMessage = "Input blob URI must be a valid absolute URI.", HttpStatusCode = HttpStatusCode.BadRequest };
                    throw new JobExecutionException(errorResult.ErrorMessage, errorResult, true);
                }

                Dictionary<string, object> properties = await _integrationDataStoreClient.GetPropertiesAsync(input.Url, cancellationToken);
                if (!string.IsNullOrEmpty(input.Etag))
                {
                    if (!input.Etag.Equals(properties[IntegrationDataStoreClientConstants.BlobPropertyETag]))
                    {
                        var errorMessage = string.Format("Input file Etag not match. {0}", input.Url);
                        var errorResult = new ImportJobErrorResult { ErrorMessage = errorMessage, HttpStatusCode = HttpStatusCode.BadRequest };
                        throw new JobExecutionException(errorMessage, errorResult, true);
                    }
                }
            });
        }

        internal static async Task SendNotification<T>(JobStatus status, JobInfo info, long succeeded, long failed, long bytes, ImportMode importMode, FhirRequestContext context, ILogger<T> logger, IAuditLogger auditLogger, IMediator mediator)
        {
            // This statement is used as part of telemetry to indicate how many resources were processed as part of the import job.
            // Please do not remove without checking with the FHIR team.
            logger.LogJobInformation(
                info,
                "Import Statistics / ImportMode: {ImportMode} / SucceededResources: {SucceededResources} / FailedResources: {FailedResources}",
                importMode == ImportMode.IncrementalLoad ? ImportMode.IncrementalLoad.ToString() : ImportMode.InitialLoad.ToString(),
                succeeded,
                failed);

            if (importMode == ImportMode.IncrementalLoad)
            {
                var incrementalImportProperties = new Dictionary<string, string>();
                incrementalImportProperties["JobId"] = info.Id.ToString();
                incrementalImportProperties["SucceededResources"] = succeeded.ToString();
                incrementalImportProperties["FailedResources"] = failed.ToString();

                auditLogger.LogAudit(
                    AuditAction.Executed,
                    operation: "import/" + ImportMode.IncrementalLoad.ToString(),
                    resourceType: string.Empty,
                    requestUri: context.Uri,
                    statusCode: HttpStatusCode.Accepted,
                    correlationId: context.CorrelationId,
                    callerIpAddress: null,
                    callerClaims: null,
                    customHeaders: null,
                    operationType: string.Empty,
                    callerAgent: DefaultCallerAgent,
                    additionalProperties: incrementalImportProperties);

                logger.LogJobInformation(info, "Audit logs for incremental import are added.");
            }

            var importJobMetricsNotification = new ImportJobMetricsNotification(
                info.Id.ToString(),
                status.ToString(),
                info.CreateDate,
                Clock.UtcNow,
                bytes,
                succeeded,
                failed,
                importMode);

            await mediator.PublishAsync(importJobMetricsNotification, CancellationToken.None);
        }

        private async Task EnqueueProcessingJobsAsync(JobInfo coord, ImportOrchestratorJobDefinition coordDefinition, ImportOrchestratorJobResult result, IQueueClient queueClient, CancellationToken cancellationToken)
        {
            var inputs = new List<InputResource>();
            var bytesToRead = coordDefinition.ProcessingUnitBytesToRead == 0
                            ? BytesToReadDefault
                            : coordDefinition.ProcessingUnitBytesToRead;

            if (coordDefinition.RewriteContainerName != null)
            {
                foreach (var input in coordDefinition.Input)
                {
                    var properties = await _integrationDataStoreClient.GetPropertiesAsync(input.Url, cancellationToken);
                    result.TotalBytes += (long)properties[IntegrationDataStoreClientConstants.BlobPropertyLength];
                    AddNewInput(inputs, input, 0, 0);
                }
            }
            else if (coordDefinition.InMemoryTestProcessingJobs > 0)
            {
                // Test-only: use the first provided input as a template and generate the requested number of
                // in-memory processing jobs from it (each with its own unique inmemorytest:// URL), so tests can
                // exercise orchestrator scaling without needing to construct that many distinct input files.
                var template = coordDefinition.Input[0];
                var blobLength = (long)(await _integrationDataStoreClient.GetPropertiesAsync(template.Url, cancellationToken))[IntegrationDataStoreClientConstants.BlobPropertyLength];
                for (var i = 0; i < coordDefinition.InMemoryTestProcessingJobs; i++)
                {
                    result.TotalBytes += blobLength;
                    var syntheticInput = template.Clone();
                    syntheticInput.Url = new Uri($"{IntegrationDataStoreClientConstants.InMemoryTestSourceScheme}://{template.Url.Host}-{i}");
                    AddNewInput(inputs, syntheticInput, 0, bytesToRead);
                }
            }
            else
            {
                // split blobs by size
                await Parallel.ForEachAsync(coordDefinition.Input, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (input, cancel) =>
                {
                    var blobLength = (long)(await _integrationDataStoreClient.GetPropertiesAsync(input.Url, cancellationToken))[IntegrationDataStoreClientConstants.BlobPropertyLength];
                    result.TotalBytes += blobLength;

                    foreach (var offset in GetOffsets(blobLength, bytesToRead))
                    {
                        AddNewInput(inputs, input, offset, bytesToRead);
                    }
                });
            }

            result.CreatedJobs = await EnqueueProcessingJobsAsync(inputs, coord.GroupId, coordDefinition, queueClient, cancellationToken);
        }

        private static void AddNewInput(List<InputResource> inputs, InputResource input, long offset, int bytesToRead)
        {
            var newInput = input.Clone();
            newInput.Offset = offset;
            newInput.BytesToRead = bytesToRead;
            lock (inputs)
            {
                inputs.Add(newInput);
            }
        }

        internal static IEnumerable<long> GetOffsets(long blobLength, int bytesToRead)
        {
            var numberOfStreams = (int)Math.Ceiling((double)blobLength / bytesToRead);
            numberOfStreams = numberOfStreams == 0 ? 1 : numberOfStreams; // record blob even if it is empty
            for (var stream = 0; stream < numberOfStreams; stream++)
            {
                yield return (long)stream * bytesToRead; // make sure that arithmetic on long is used
            }
        }

        private async Task<int> EnqueueProcessingJobsAsync(IReadOnlyCollection<InputResource> inputs, long groupId, ImportOrchestratorJobDefinition coordDefinition, IQueueClient queueClient, CancellationToken cancellationToken)
        {
            var definitions = new List<ImportProcessingJobDefinition>();
            foreach (var input in inputs.OrderBy(_ => RandomNumberGenerator.GetInt32((int)1e9)))
            {
                var importJobPayload = new ImportProcessingJobDefinition()
                {
                    TypeId = (int)JobType.ImportProcessing,
                    ResourceLocation = input.Url.ToString(),
                    Offset = input.Offset,
                    BytesToRead = input.BytesToRead,
                    UriString = coordDefinition.RequestUri.ToString(),
                    BaseUriString = coordDefinition.BaseUri.ToString(),
                    ResourceType = input.Type,
                    GroupId = groupId,
                    ImportMode = coordDefinition.ImportMode,
                    AllowNegativeVersions = coordDefinition.AllowNegativeVersions,
                    EventualConsistency = coordDefinition.EventualConsistency,
                    ErrorContainerName = coordDefinition.ErrorContainerName,
                    ResourceIdSuffixes = coordDefinition.ResourceIdSuffixes,
                    RewriteContainerName = coordDefinition.RewriteContainerName,
                };

                definitions.Add(importJobPayload);
            }

            var orchestratorInfo = new JobInfo() { GroupId = groupId, Id = groupId };
            try
            {
                return (await _timeoutRetries.ExecuteAsync(() => queueClient.EnqueueAsync(QueueType.Import, cancellationToken, groupId: groupId, definitions: definitions.ToArray()))).Count;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                bool isCustomerCaused = ex.IsCustomerCaused();
                if (isCustomerCaused)
                {
                    _logger.LogJobWarning(ex, orchestratorInfo, "Failed to enqueue jobs due to a customer-caused error.");
                }
                else
                {
                    _logger.LogJobError(ex, orchestratorInfo, "Failed to enqueue jobs.");
                }

                throw new JobExecutionException("Failed to enqueue jobs.", new ImportJobErrorResult() { ErrorMessage = ex.Message, ErrorDetails = ex.ToString(), HttpStatusCode = ex.GetJobFailureStatusCode() }, ex, isCustomerCaused);
            }
        }
    }
}
