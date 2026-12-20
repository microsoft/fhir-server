// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Medino;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Core.Features.Security.Authorization;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Security;
using Microsoft.Health.Fhir.Core.Features.Security.Authorization;
using Microsoft.Health.Fhir.Core.Messages.Import;
using Microsoft.Health.JobManagement;

namespace Microsoft.Health.Fhir.Core.Features.Operations.Import
{
    /// <summary>
    /// Medino request handler. Called when the ImportController creates an Import job.
    /// </summary>
    public class CreateImportRequestHandler : IRequestHandler<CreateImportRequest, CreateImportResponse>
    {
        private readonly IQueueClient _queueClient;
        private readonly ILogger<CreateImportRequestHandler> _logger;
        private readonly IAuthorizationService<DataActions> _authorizationService;

        public CreateImportRequestHandler(
            IQueueClient queueClient,
            ILogger<CreateImportRequestHandler> logger,
            IAuthorizationService<DataActions> authorizationService)
        {
            EnsureArg.IsNotNull(queueClient, nameof(queueClient));
            EnsureArg.IsNotNull(authorizationService, nameof(authorizationService));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _queueClient = queueClient;
            _authorizationService = authorizationService;
            _logger = logger;
        }

        public async Task<CreateImportResponse> HandleAsync(CreateImportRequest request, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(request, nameof(request));

            await _authorizationService.CheckAccess(DataActions.Import, true, cancellationToken);

            if (request.RewriteContainerName != null && _queueClient.NumberOfShards != 1)
            {
                throw new RequestNotValidException("Rewrite-only import requires exactly one shard.");
            }

            var definitionObj = new ImportOrchestratorJobDefinition()
            {
                TypeId = (int)JobType.ImportOrchestrator,
                RequestUri = request.RequestUri,
                BaseUri = new Uri(request.RequestUri.GetLeftPart(UriPartial.Authority)),
                Input = request.Input,
                InputFormat = request.InputFormat,
                InputSource = request.InputSource,
                StorageDetail = request.StorageDetail,
                ImportMode = request.ImportMode,
                AllowNegativeVersions = request.AllowNegativeVersions,
                EventualConsistency = request.EventualConsistency,
                ErrorContainerName = request.ErrorContainerName,
                ProcessingUnitBytesToRead = request.ProcessingUnitBytesToRead,
                InMemoryTestProcessingJobs = request.InMemoryTestProcessingJobs,
                ResourceIdSuffixes = request.ResourceIdSuffixes,
                RewriteContainerName = request.RewriteContainerName,
            };

            var jobInfo = (await _queueClient.EnqueueAsync(QueueType.Import, cancellationToken, definitions: definitionObj))[0];
            return new CreateImportResponse(jobInfo.Id.ToString());
        }
    }
}
