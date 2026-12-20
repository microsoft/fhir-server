// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure;
using EnsureThat;
using Medino;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Audit;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.JobManagement;
using Microsoft.Health.SqlServer.Features.Storage;
using Newtonsoft.Json;

namespace Microsoft.Health.Fhir.SqlServer.Features.Operations.Import
{
    [JobTypeId((int)JobType.ImportProcessing)]
    public class ImportProcessingJob : IJob
    {
        internal const string DefaultCallerAgent = "Microsoft.Health.Fhir.Server";
        internal const string SurrogateIdsErrorMessage = "Unable to generate internal IDs. If the lastUpdated meta element is provided as input, reduce the number of resources with the same up to millisecond lastUpdated below 10,000.";

        private readonly IMediator _mediator;
        private readonly IQueueClient _queueClient;
        private readonly IImportResourceLoader _importResourceLoader;
        private readonly IImporter _importer;
        private readonly IImportErrorStoreFactory _importErrorStoreFactory;
        private readonly RequestContextAccessor<IFhirRequestContext> _contextAccessor;
        private readonly ILogger<ImportProcessingJob> _logger;
        private readonly IAuditLogger _auditLogger;
        private readonly IIntegrationDataStoreClient _integrationDataStoreClient;

        public ImportProcessingJob(
            IMediator mediator,
            IQueueClient queueClient,
            IImportResourceLoader importResourceLoader,
            IImporter importer,
            IImportErrorStoreFactory importErrorStoreFactory,
            RequestContextAccessor<IFhirRequestContext> contextAccessor,
            ILoggerFactory loggerFactory,
            IAuditLogger auditLogger,
            IIntegrationDataStoreClient integrationDataStoreClient = null)
        {
            _integrationDataStoreClient = integrationDataStoreClient;
            _mediator = EnsureArg.IsNotNull(mediator, nameof(mediator));
            _queueClient = EnsureArg.IsNotNull(queueClient, nameof(queueClient));
            _importResourceLoader = EnsureArg.IsNotNull(importResourceLoader, nameof(importResourceLoader));
            _importer = EnsureArg.IsNotNull(importer, nameof(importer));
            _importErrorStoreFactory = EnsureArg.IsNotNull(importErrorStoreFactory, nameof(importErrorStoreFactory));
            _contextAccessor = EnsureArg.IsNotNull(contextAccessor, nameof(contextAccessor));
            _logger = EnsureArg.IsNotNull(loggerFactory, nameof(loggerFactory)).CreateLogger<ImportProcessingJob>();
            _auditLogger = EnsureArg.IsNotNull(auditLogger, nameof(auditLogger));
        }

        public Task<string> ExecuteAsync(JobInfo jobInfo, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("Import processing jobs must be executed with the shard-specific queue client.");
        }

        public async Task<string> ExecuteAsync(JobInfo jobInfo, IQueueClient queueClient, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(jobInfo, nameof(jobInfo));
            EnsureArg.IsNotNull(queueClient, nameof(queueClient));

            var definition = jobInfo.DeserializeDefinition<ImportProcessingJobDefinition>();
            var result = new ImportProcessingJobResult();

            var fhirRequestContext = new FhirRequestContext(
                    method: "Import",
                    uriString: definition.UriString,
                    baseUriString: definition.BaseUriString,
                    correlationId: jobInfo.GroupId.ToString(),
                    requestHeaders: new Dictionary<string, StringValues>(),
                    responseHeaders: new Dictionary<string, StringValues>())
            {
                IsBackgroundTask = true,
            };

            _contextAccessor.RequestContext = fhirRequestContext;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!Uri.TryCreate(definition.ResourceLocation, UriKind.Absolute, out _))
                {
                    var error = new ImportJobErrorResult { ErrorMessage = "Input blob URI must be a valid absolute URI.", HttpStatusCode = HttpStatusCode.BadRequest };
                    throw new JobExecutionException(error.ErrorMessage, error, true);
                }

                if (definition.RewriteContainerName != null)
                {
                    if (queueClient.NumberOfShards != 1 || _integrationDataStoreClient == null)
                    {
                        throw new InvalidOperationException("Rewrite requires one shard and a configured integration data store.");
                    }

                    var rewriteResult = await ImportBlobRewriter.RewriteAsync(_integrationDataStoreClient, definition, _logger, cancellationToken);
                    jobInfo.Data = rewriteResult.SucceededResources;
                    return JsonConvert.SerializeObject(rewriteResult);
                }

                // Design of error writes is too complex. We do not need separate init and writes. Also, it leads to adding duplicate error records on job restart.
                IImportErrorStore importErrorStore;
                var shardId = queueClient.ShardId;
                int numberOfShards = queueClient.NumberOfShards;
                var isSharded = queueClient.IsShardedQueue(jobInfo.QueueType) && numberOfShards > 1;
                string errorFileName = GetErrorFileName(definition.ResourceType, jobInfo.GroupId, jobInfo.Id, shardId, isSharded);

                if (string.IsNullOrEmpty(definition.ErrorContainerName))
                {
                    importErrorStore = await _importErrorStoreFactory.InitializeAsync(errorFileName, cancellationToken);
                }
                else
                {
                    importErrorStore = await _importErrorStoreFactory.InitializeAsync(definition.ErrorContainerName, errorFileName, cancellationToken);
                }

                result.ErrorLogLocation = importErrorStore.ErrorFileLocation;
                var stopwatch = Stopwatch.StartNew();

                // Design of resource loader is too complex. There is no need to have any channel and separate load task.
                // This design was driven from assumption that worker/processing job deals with entire large file.
                // This is not true anymore, as worker deals with just small portion of file accessing it by offset.
                // We should just open reader and walk through all needed records in a single thread.
                Func<string, string> selectResourceId = isSharded ? json => SelectResourceId(json, shardId, numberOfShards) : null;
                (Channel<ImportResource> importResourceChannel, Task loadTask) = _importResourceLoader.LoadResources(definition.ResourceLocation, definition.Offset, definition.BytesToRead, definition.ResourceType, definition.ImportMode, cancellationToken, selectResourceId);

                // Import to data store
                var importProgress = await _importer.Import(importResourceChannel, importErrorStore, definition.ImportMode, definition.AllowNegativeVersions, definition.EventualConsistency, shardId, cancellationToken);

                result.SucceededResources = importProgress.SucceededResources;
                result.FailedResources = importProgress.FailedResources;
                result.ErrorLogLocation = importErrorStore.ErrorFileLocation;
                result.ProcessedBytes = importProgress.ProcessedBytes;
                result.DatabaseMilliseconds = importProgress.DatabaseMilliseconds;
                OverlongReferenceIdCount.Merge(result.OverlongReferenceIds, importProgress.OverlongReferenceIds);

                _logger.LogJobInformation(jobInfo, "Import Job {JobId} progress: succeed {SucceedCount}, failed: {FailedCount}", jobInfo.Id, result.SucceededResources, result.FailedResources);

                try
                {
                    await loadTask;
                }
                catch (Exception ex) when ((ex is OperationCanceledException || ex is TaskCanceledException) && cancellationToken.IsCancellationRequested)
                {
                    _logger.LogJobInformation(ex, jobInfo, "Import processing operation is canceled from cancellation token.");
                    throw;
                }
                catch (OperationCanceledException canceledEx)
                {
                    _logger.LogJobInformation(canceledEx, jobInfo, "Import processing operation is canceled.");
                    var error = new ImportJobErrorResult() { ErrorMessage = "Import processing operation is canceled" };
                    throw new JobExecutionException(canceledEx.Message, error, canceledEx, false);
                }
                catch (RequestFailedException ex) when (ex.Status == (int)HttpStatusCode.Forbidden || ex.Status == (int)HttpStatusCode.Unauthorized)
                {
                    _logger.LogJobInformation(ex, jobInfo, "Due to unauthorized request, import processing operation failed.");
                    var error = new ImportJobErrorResult() { ErrorMessage = "Due to unauthorized request, import processing operation failed.", HttpStatusCode = HttpStatusCode.BadRequest };
                    throw new JobExecutionException(ex.Message, error, ex, true);
                }
                catch (RequestFailedException ex) when (ex.Status == (int)HttpStatusCode.NotFound)
                {
                    _logger.LogJobInformation(ex, jobInfo, "Input file deleted, renamed, or moved during job. Import processing operation failed.");
                    var error = new ImportJobErrorResult() { ErrorMessage = "Input file deleted, renamed, or moved during job. Import processing operation failed.", HttpStatusCode = HttpStatusCode.BadRequest };
                    throw new JobExecutionException(ex.Message, error, ex, true);
                }
                catch (IntegrationDataStoreException ex)
                {
                    _logger.LogJobWarning(ex, jobInfo, "Failed to access input files.");
                    var error = new ImportJobErrorResult() { ErrorMessage = ex.Message, HttpStatusCode = ex.StatusCode };
                    throw new JobExecutionException(ex.Message, error, ex, true);
                }
                catch (Exception ex)
                {
                    bool isCustomerCaused = ex.IsCustomerCaused();
                    if (isCustomerCaused)
                    {
                        _logger.LogJobWarning(ex, jobInfo, "Failed to load data due to a customer-caused error.");
                    }
                    else
                    {
                        _logger.LogJobError(ex, jobInfo, "Generic exception. Failed to load data.");
                    }

                    var error = new ImportJobErrorResult()
                    {
                        ErrorMessage = isCustomerCaused ? ex.Message : "Generic exception. Failed to load data.",
                        HttpStatusCode = ex.GetJobFailureStatusCode(),
                        ErrorDetails = ex.ToString(),
                    };
                    throw new JobExecutionException(ex.Message, error, ex, isCustomerCaused);
                }

                result.ClockMilliseconds = stopwatch.ElapsedMilliseconds;
                jobInfo.Data = result.SucceededResources + result.FailedResources;

                // jobs are small, send on success only
                await ImportOrchestratorJob.SendNotification(JobStatus.Completed, jobInfo, result.SucceededResources, result.FailedResources, result.ProcessedBytes, definition.ImportMode, fhirRequestContext, _logger, _auditLogger, _mediator);

                return JsonConvert.SerializeObject(result);
            }
            catch (OperationCanceledException canceledEx) when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogJobInformation(canceledEx, jobInfo, "Import processing operation is canceled.");
                throw;
            }
            catch (SqlException ex) when (ex.Number == FhirSqlErrorCodes.SurrogateIdCollision)
            {
                _logger.LogJobInformation(ex, jobInfo, "Exceeded retries on Surrogate Id Collision. Most likely reason - too many input resources with the same last updated.");
                var error = new ImportJobErrorResult() { ErrorMessage = SurrogateIdsErrorMessage, HttpStatusCode = HttpStatusCode.BadRequest, ErrorDetails = ex.ToString() };
                throw new JobExecutionException(ex.Message, error, ex, true);
            }
            catch (SqlException ex) when (ex.Number == SqlErrorCodes.Conflict)
            {
                _logger.LogJobInformation(ex, jobInfo, "Exceeded retries on conflicts. Concurrent update attempts.");
                var error = new ImportJobErrorResult() { ErrorMessage = "Import failed due to duplicate resource keys or concurrent updates to the same resource. Remove duplicate resource keys from the input and avoid concurrent updates during import.", HttpStatusCode = HttpStatusCode.BadRequest, ErrorDetails = ex.ToString() };
                throw new JobExecutionException(ex.Message, error, ex, true);
            }
            catch (OverflowException ex)
            {
                _logger.LogJobError(ex, jobInfo, ex.Message);
                var error = new ImportJobErrorResult() { ErrorMessage = ex.Message, HttpStatusCode = HttpStatusCode.BadRequest, ErrorDetails = ex.ToString() };
                throw new JobExecutionException(ex.Message, error, ex, false);
            }
            catch (BadRequestException ex)
            {
                _logger.LogJobWarning(ex, jobInfo, "Invalid input. Import processing operation failed.");
                var error = new ImportJobErrorResult() { ErrorMessage = ex.Message, HttpStatusCode = HttpStatusCode.BadRequest, ErrorDetails = ex.ToString() };
                throw new JobExecutionException(ex.Message, error, ex, true);
            }
            catch (IntegrationDataStoreException ex) when (ex.StatusCode == HttpStatusCode.BadRequest && ex.InnerException is not RequestFailedException)
            {
                _logger.LogJobWarning(ex, jobInfo, "Invalid import storage request. Import processing operation failed.");
                var error = new ImportJobErrorResult() { ErrorMessage = ex.Message, HttpStatusCode = HttpStatusCode.BadRequest, ErrorDetails = ex.ToString() };
                throw new JobExecutionException(ex.Message, error, ex, true);
            }
            catch (JobExecutionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                bool isCustomerCaused = ex.IsCustomerCaused();
                if (isCustomerCaused)
                {
                    _logger.LogJobWarning(ex, jobInfo, "Import processing failed due to a customer-caused error.");
                }
                else
                {
                    _logger.LogJobError(ex, jobInfo, "Critical error in import processing job.");
                }

                var error = new ImportJobErrorResult() { ErrorMessage = ex.Message, ErrorDetails = ex.ToString(), HttpStatusCode = ex.GetJobFailureStatusCode() };
                throw new JobExecutionException(ex.Message, error, ex, isCustomerCaused);
            }
        }

        internal static string SelectResourceId(string json, int shardId, int numberOfShards)
        {
            const string idPrefix = "\"id\":\"";
            int start = json.IndexOf(idPrefix, StringComparison.OrdinalIgnoreCase);
            int end = start < 0 ? -1 : json.IndexOf('"', start + idPrefix.Length, StringComparison.Ordinal);
            if (start < 0 || end <= start + idPrefix.Length)
            {
                if (shardId == 0)
                {
                    throw new ArgumentException("Cannot parse resource id with string parser.");
                }

                return null;
            }

            string id = json.Substring(start + idPrefix.Length, end - start - idPrefix.Length);
            return SqlStoreClient.GetShardletId(id) % numberOfShards == shardId ? id : null;
        }

        private static string GetErrorFileName(string resourceType, long groupId, long jobId, int shardId, bool isSharded)
        {
            string shardSuffix = isSharded ? $"_{shardId:D3}" : string.Empty;
            return $"{resourceType}{groupId}_{jobId}{shardSuffix}.ndjson"; // jobId instead of surrogate id
        }
    }
}
