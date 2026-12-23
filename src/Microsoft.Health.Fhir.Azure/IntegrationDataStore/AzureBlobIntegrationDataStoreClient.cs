// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Export;

namespace Microsoft.Health.Fhir.Azure.IntegrationDataStore
{
    public class AzureBlobIntegrationDataStoreClient : IIntegrationDataStoreClient
    {
        private IIntegrationDataStoreClientInitializer _integrationDataStoreClientInitializer;
        private IntegrationStoreRetryExceptionPolicyFactory _integrationStoreRetryExceptionPolicyFactory;
        private ILogger<AzureBlobIntegrationDataStoreClient> _logger;

        public AzureBlobIntegrationDataStoreClient(
            IIntegrationDataStoreClientInitializer integrationDataStoreClientInitializer,
            IOptions<IntegrationDataStoreConfiguration> integrationDataStoreConfiguration,
            ILogger<AzureBlobIntegrationDataStoreClient> logger)
        {
            EnsureArg.IsNotNull(integrationDataStoreClientInitializer, nameof(integrationDataStoreClientInitializer));
            EnsureArg.IsNotNull(integrationDataStoreConfiguration?.Value, nameof(integrationDataStoreConfiguration));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _integrationDataStoreClientInitializer = integrationDataStoreClientInitializer;
            _integrationStoreRetryExceptionPolicyFactory = new IntegrationStoreRetryExceptionPolicyFactory(integrationDataStoreConfiguration);
            _logger = logger;
        }

        public async Task<Stream> DownloadResourceAsync(Uri resourceUri, long startOffset, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resourceUri, nameof(resourceUri));

            if (InMemoryTestDataSource.IsTestSourceUri(resourceUri))
            {
                return InMemoryTestDataSource.GetStream(startOffset);
            }

            cancellationToken.ThrowIfCancellationRequested();
            BlobClient client = await _integrationDataStoreClientInitializer.GetAuthorizedBlobClientAsync(resourceUri);
            var options = new BlobOpenReadOptions(allowModifications: true) { Position = startOffset };
            return await client.OpenReadAsync(options, cancellationToken);
        }

        public async Task<Uri> PrepareResourceAsync(string containerId, string fileName, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNullOrEmpty(containerId, nameof(containerId));
            EnsureArg.IsNotNullOrEmpty(fileName, nameof(fileName));

            if (!ExportContainerNameValidator.IsValid(containerId))
            {
                _logger.LogWarning("Rejected import errors to an invalid or reserved container name.");
                throw new IntegrationDataStoreException(Resources.InvalidImportErrorContainerName, HttpStatusCode.BadRequest);
            }

            try
            {
                return await _integrationStoreRetryExceptionPolicyFactory
                            .RetryPolicy
                            .ExecuteAsync(async () =>
                                {
                                    BlobServiceClient blobClient = await _integrationDataStoreClientInitializer.GetAuthorizedClientAsync();

                                    try
                                    {
                                        BlobContainerClient blobContainer = blobClient.GetBlobContainerClient(containerId);
                                        Response<BlobContainerInfo> created = await CreateContainerWithRetryAsync(blobContainer, cancellationToken);

                                        // Never write import diagnostics to a publicly readable container.
                                        if (await BlobContainerPublicAccess.CheckPublicAccessAsync(blobContainer, created, cancellationToken))
                                        {
                                            _logger.LogWarning("Rejected import errors to a container that allows public access.");
                                            throw new IntegrationDataStoreException(Resources.ImportErrorContainerAllowsPublicAccess, HttpStatusCode.BadRequest);
                                        }

                                        BlobClient blob = blobContainer.GetBlobClient(fileName);
                                        return blob.Uri;
                                    }
                                    catch (RequestFailedException se)
                                    {
                                        _logger.LogWarning(se, "{Error}", se.Message);

                                        throw;
                                    }
                                });
            }
            catch (RequestFailedException se)
            {
                Exception exception = HandleRequestFailedException(se, $"Failed to create container for {containerId}:{fileName}");

                throw new IntegrationDataStoreException(exception, (HttpStatusCode)se.Status);
            }
        }

        private async Task<Response<BlobContainerInfo>> CreateContainerWithRetryAsync(BlobContainerClient blobContainer, CancellationToken cancellationToken)
        {
            const int maxRetryCount = 12;
            const int maxDelaySeconds = 120;

            for (int retryAttempt = 0; ; retryAttempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    return await blobContainer.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
                }
                catch (AuthenticationFailedException exception) when (!cancellationToken.IsCancellationRequested && retryAttempt < maxRetryCount && IsManagedIdentityTimeout(exception))
                {
                    TimeSpan delay = TimeSpan.FromSeconds(Math.Min(1 << retryAttempt, maxDelaySeconds));
                    _logger.LogWarning(
                        exception,
                        "Managed Identity token acquisition timed out during import error-container creation. Retrying attempt {RetryAttempt} of {MaxRetryCount} after {RetryDelay}.",
                        retryAttempt + 1,
                        maxRetryCount,
                        delay);

                    await Task.Delay(delay, cancellationToken);
                }
            }
        }

        private static bool IsManagedIdentityTimeout(Exception exception)
        {
            for (Exception innerException = exception; innerException != null; innerException = innerException.InnerException)
            {
                if (innerException is TimeoutException || innerException is TaskCanceledException)
                {
                    return true;
                }
            }

            return false;
        }

        public async Task UploadBlockAsync(Uri resourceUri, Stream stream, string blockId, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resourceUri, nameof(resourceUri));
            EnsureArg.IsNotNull(stream, nameof(stream));
            EnsureArg.IsNotNullOrEmpty(blockId, nameof(blockId));

            try
            {
                await _integrationStoreRetryExceptionPolicyFactory
                            .RetryPolicy
                            .ExecuteAsync(async () =>
                            {
                                BlockBlobClient blob = await _integrationDataStoreClientInitializer.GetAuthorizedBlockBlobClientAsync(resourceUri);
                                await UploadBlockInternalAsync(blob, stream, blockId, cancellationToken);
                            });
            }
            catch (RequestFailedException se)
            {
                Exception exception = HandleRequestFailedException(se, $"Failed to upload data for {resourceUri}");

                throw new IntegrationDataStoreException(exception, (HttpStatusCode)se.Status);
            }
        }

        public async Task CommitAsync(Uri resourceUri, string[] blockIds, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resourceUri, nameof(resourceUri));
            EnsureArg.IsNotNull(blockIds, nameof(blockIds));

            try
            {
                await _integrationStoreRetryExceptionPolicyFactory
                            .RetryPolicy
                            .ExecuteAsync(async () =>
                            {
                                BlockBlobClient blob = await _integrationDataStoreClientInitializer.GetAuthorizedBlockBlobClientAsync(resourceUri);
                                await CommitInternalAsync(blob, blockIds, cancellationToken);
                            });
            }
            catch (RequestFailedException se)
            {
                Exception exception = HandleRequestFailedException(se, $"Failed to commit for {resourceUri}");

                throw new IntegrationDataStoreException(exception, (HttpStatusCode)se.Status);
            }
        }

        public async Task AppendCommitAsync(Uri resourceUri, string[] blockIds, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resourceUri, nameof(resourceUri));
            EnsureArg.IsNotNull(blockIds, nameof(blockIds));

            try
            {
                await _integrationStoreRetryExceptionPolicyFactory
                            .RetryPolicy
                            .ExecuteAsync(async () =>
                            {
                                BlockBlobClient blob = await _integrationDataStoreClientInitializer.GetAuthorizedBlockBlobClientAsync(resourceUri);
                                await AppendCommitInternalAsync(blob, blockIds, cancellationToken);
                            });
            }
            catch (RequestFailedException se)
            {
                Exception exception = HandleRequestFailedException(se, $"Failed to append commit for {resourceUri}");

                throw new IntegrationDataStoreException(exception, (HttpStatusCode)se.Status);
            }
        }

        public async Task<Dictionary<string, object>> GetPropertiesAsync(Uri resourceUri, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resourceUri, nameof(resourceUri));

            if (InMemoryTestDataSource.IsTestSourceUri(resourceUri))
            {
                return InMemoryTestDataSource.GetProperties();
            }

            try
            {
                return await _integrationStoreRetryExceptionPolicyFactory
                            .RetryPolicy
                            .ExecuteAsync(async () =>
                            {
                                BlobClient blobClient = await _integrationDataStoreClientInitializer.GetAuthorizedBlobClientAsync(resourceUri);
                                Response<BlobProperties> response = await blobClient.GetPropertiesAsync(null, cancellationToken);
                                Dictionary<string, object> result = new Dictionary<string, object>();
                                result[IntegrationDataStoreClientConstants.BlobPropertyETag] = response.Value.ETag.ToString();
                                result[IntegrationDataStoreClientConstants.BlobPropertyLength] = response.Value.ContentLength;

                                return result;
                            });
            }
            catch (AggregateException ex) when (ex.InnerExceptions[0] is RequestFailedException)
            {
                var innerException = (RequestFailedException)ex.InnerExceptions[0];
                Exception exception = HandleRequestFailedException(innerException, $"Failed to get properties of blob {resourceUri}");
                throw new IntegrationDataStoreException(exception, (HttpStatusCode)innerException.Status);
            }
            catch (RequestFailedException se)
            {
                Exception exception = HandleRequestFailedException(se, $"Failed to get properties of blob {resourceUri}");

                throw new IntegrationDataStoreException(exception, (HttpStatusCode)se.Status);
            }
            catch (ArgumentNullException ex) when (ex.Message.Contains("credentialBundleName", StringComparison.OrdinalIgnoreCase))
            {
                // This indicates that Managed Identity wasn't setup.
                _logger.LogWarning(ex, "Failed to get access token");
                throw new IntegrationDataStoreException(Resources.CannotGetAccessToken, HttpStatusCode.Forbidden);
            }
        }

        public async Task<string> TryAcquireLeaseAsync(Uri resourceUri, string proposedLeaseId, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resourceUri, nameof(resourceUri));

            if (InMemoryTestDataSource.IsTestSourceUri(resourceUri))
            {
                return InMemoryTestDataSource.AcquireLease();
            }

            try
            {
                BlockBlobClient blob = await _integrationDataStoreClientInitializer.GetAuthorizedBlockBlobClientAsync(resourceUri);
                BlobLeaseClient lease = blob.GetBlobLeaseClient(proposedLeaseId);
                Response<BlobLease> response = await lease.AcquireAsync(BlobLeaseClient.InfiniteLeaseDuration, null, cancellationToken);
                return response?.Value?.LeaseId;
            }
            catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.LeaseAlreadyPresent)
            {
                _logger.LogInformation(ex, "{Message}: {ResourceUri}", ex.Message, resourceUri);
            }
            catch (RequestFailedException se)
            {
                HandleRequestFailedException(se, $"Failed to acquire lease on the blob {resourceUri}");
            }

            return null;
        }

        public async Task TryReleaseLeaseAsync(Uri resourceUri, string leaseId, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resourceUri, nameof(resourceUri));

            if (InMemoryTestDataSource.IsTestSourceUri(resourceUri))
            {
                return;
            }

            try
            {
                BlockBlobClient blob = await _integrationDataStoreClientInitializer.GetAuthorizedBlockBlobClientAsync(resourceUri);
                BlobLeaseClient lease = blob.GetBlobLeaseClient(leaseId);
                await lease.ReleaseAsync(null, cancellationToken);
            }
            catch (RequestFailedException se)
            {
                HandleRequestFailedException(se, $"Failed to release lease on the blob {resourceUri}");
            }
        }

        private static async Task AppendCommitInternalAsync(BlockBlobClient blob, string[] blockIds, CancellationToken cancellationToken)
        {
            Response<BlockList> blockList = await blob.GetBlockListAsync(
                                                            BlockListTypes.Committed,
                                                            snapshot: null,
                                                            conditions: null,
                                                            cancellationToken);

            List<string> newBlockLists = blockList.Value.CommittedBlocks.Select(b => b.Name).ToList();
            newBlockLists.AddRange(blockIds);

            await CommitInternalAsync(blob, newBlockLists.ToArray(), cancellationToken);
        }

        private static async Task UploadBlockInternalAsync(BlockBlobClient blob, Stream stream, string blockId, CancellationToken cancellationToken)
        {
            await blob.StageBlockAsync(blockId, stream, null, cancellationToken);
        }

        private static async Task CommitInternalAsync(BlockBlobClient blob, string[] blockIds, CancellationToken cancellationToken)
        {
            await blob.CommitBlockListAsync(blockIds, null, cancellationToken);
        }

        private Exception HandleRequestFailedException(RequestFailedException requestFailedException, string message)
        {
            Exception finalException = requestFailedException;

            // 'AuthorizationPermissionMismatch' is raised when a request is not authorized to perform an operation.
            // As 'RequestFailedException' is too generic, a more specific type of exception needs to be used to identify non-actionable scenarios.
            if (string.Equals(requestFailedException.ErrorCode, "AuthorizationPermissionMismatch", StringComparison.OrdinalIgnoreCase) || requestFailedException.Status == (int)HttpStatusCode.Forbidden)
            {
                finalException = new InsufficientAccessException(message, requestFailedException);
            }

            _logger.LogInformation(finalException, message);

            return finalException;
        }
    }
}
