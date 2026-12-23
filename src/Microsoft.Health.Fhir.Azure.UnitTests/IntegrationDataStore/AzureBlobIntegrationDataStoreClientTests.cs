// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Core.Pipeline;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Azure.IntegrationDataStore;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Azure.UnitTests.IntegrationDataStore
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class AzureBlobIntegrationDataStoreClientTests
    {
        private readonly IIntegrationDataStoreClientInitializer _clientInitializer = Substitute.For<IIntegrationDataStoreClientInitializer>();
        private readonly IOptions<IntegrationDataStoreConfiguration> _configuration = Options.Create(new IntegrationDataStoreConfiguration());
        private readonly ILogger<AzureBlobIntegrationDataStoreClient> _logger = new NullLogger<AzureBlobIntegrationDataStoreClient>();

        [Fact]
        public void GivenNullClientInitializer_WhenCreatingClient_ThenThrowsArgumentNullException()
        {
            // Arrange & Act & Assert
            Assert.Throws<ArgumentNullException>(() => new AzureBlobIntegrationDataStoreClient(null, _configuration, _logger));
        }

        [Fact]
        public void GivenNullConfiguration_WhenCreatingClient_ThenThrowsArgumentNullException()
        {
            // Arrange & Act & Assert
            Assert.Throws<ArgumentNullException>(() => new AzureBlobIntegrationDataStoreClient(_clientInitializer, null, _logger));
        }

        [Fact]
        public void GivenNullLogger_WhenCreatingClient_ThenThrowsArgumentNullException()
        {
            // Arrange & Act & Assert
            Assert.Throws<ArgumentNullException>(() => new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, null));
        }

        [Fact(Skip = "Local tests need emulator.")]
        public async Task GivenBlobUri_WhenCreateContainer_ThenContainerShouldBeCreated()
        {
            IIntegrationDataStoreClientInitializer initializer = GetClientInitializer();
            BlobServiceClient client = await initializer.GetAuthorizedClientAsync();

            string containerName = Guid.NewGuid().ToString("N");
            string blobName = Guid.NewGuid().ToString("N");

            Uri blobUri = new Uri(Path.Combine(client.Uri.ToString(), $"{containerName}/{blobName}"));

            try
            {
                AzureBlobIntegrationDataStoreClient blobClient = new AzureBlobIntegrationDataStoreClient(initializer, GetIntegrationDataStoreConfigurationOption(), new NullLogger<AzureBlobIntegrationDataStoreClient>());
                Uri fileUri = await blobClient.PrepareResourceAsync(containerName, blobName, CancellationToken.None);
                Assert.True(await client.GetBlobContainerClient(containerName).ExistsAsync());
                Assert.Equal(blobUri, fileUri);

                await blobClient.PrepareResourceAsync(containerName, blobName, CancellationToken.None);
            }
            finally
            {
                var container = client.GetBlobContainerClient(containerName);
                await container.DeleteIfExistsAsync();
            }
        }

        [Fact(Skip = "Local tests need emulator.")]
        public async Task GivenABlob_WhenGetProperties_ThenProtertiesShouldBeReturned()
        {
            IIntegrationDataStoreClientInitializer initializer = GetClientInitializer();
            BlobServiceClient client = await initializer.GetAuthorizedClientAsync();

            string containerName = Guid.NewGuid().ToString("N");
            string blobName = Guid.NewGuid().ToString("N");

            Uri blobUri = new Uri(Path.Combine(client.Uri.ToString(), $"{containerName}/{blobName}"));

            var container = client.GetBlobContainerClient(containerName);
            await container.CreateAsync();
            try
            {
                using MemoryStream sourceStream = new MemoryStream();
                using StreamWriter writer = new StreamWriter(sourceStream);

                await writer.WriteLineAsync(Guid.NewGuid().ToString("N"));
                await writer.FlushAsync();

                var blob = container.GetBlockBlobClient(blobName);
                sourceStream.Position = 0;
                blob.Upload(sourceStream);

                AzureBlobIntegrationDataStoreClient blobClient = new AzureBlobIntegrationDataStoreClient(initializer, GetIntegrationDataStoreConfigurationOption(), new NullLogger<AzureBlobIntegrationDataStoreClient>());
                Dictionary<string, object> properties = await blobClient.GetPropertiesAsync(blobUri, CancellationToken.None);
                Assert.True(properties.ContainsKey(IntegrationDataStoreClientConstants.BlobPropertyETag));
                Assert.True(properties.ContainsKey(IntegrationDataStoreClientConstants.BlobPropertyLength));
            }
            finally
            {
                await container.DeleteIfExistsAsync();
            }
        }

        [Fact(Skip = "Local tests need emulator.")]
        public async Task GivenDataStream_WhenUploadToBlob_ThenAllDataShouldBeUploaded()
        {
            IIntegrationDataStoreClientInitializer initializer = GetClientInitializer();
            BlobServiceClient client = await initializer.GetAuthorizedClientAsync();

            string containerName = Guid.NewGuid().ToString("N");
            string blobName = Guid.NewGuid().ToString("N");

            Uri blobUri = new Uri(Path.Combine(client.Uri.ToString(), $"{containerName}/{blobName}"));

            try
            {
                var configuration = GetIntegrationDataStoreConfigurationOption();
                AzureBlobIntegrationDataStoreClient blobClient = new AzureBlobIntegrationDataStoreClient(initializer, configuration, new NullLogger<AzureBlobIntegrationDataStoreClient>());
                await blobClient.PrepareResourceAsync(containerName, blobName, CancellationToken.None);

                long count = 30;
                List<string> blockIds = new List<string>();
                for (long i = 0; i < count; ++i)
                {
                    using Stream input = new MemoryStream(Encoding.UTF8.GetBytes(i.ToString() + "\r\n"));
                    string blockId = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
                    await blobClient.UploadBlockAsync(blobUri, input, blockId, CancellationToken.None);
                    blockIds.Add(blockId);
                }

                await blobClient.CommitAsync(blobUri, blockIds.ToArray(), CancellationToken.None);

                BlockBlobClient output = new BlockBlobClient(configuration.Value.StorageAccountConnection, containerName, blobName);
                using Stream outputStream = new MemoryStream();
                await output.DownloadToAsync(outputStream);
                outputStream.Position = 0;
                using StreamReader reader = new StreamReader(outputStream);

                long currentLine = 0;
                string content = null;

                while ((content = await reader.ReadLineAsync()) != null)
                {
                    Assert.Equal(currentLine.ToString(), content);
                    currentLine++;
                }

                Assert.Equal(count, currentLine);
            }
            finally
            {
                var container = client.GetBlobContainerClient(containerName);
                await container.DeleteIfExistsAsync();
            }
        }

        [Fact(Skip = "Local tests need emulator.")]
        public async Task GivenDataStream_WhenAppendToBlob_ThenDataShouldBeAppended()
        {
            IIntegrationDataStoreClientInitializer initializer = GetClientInitializer();
            BlobServiceClient client = await initializer.GetAuthorizedClientAsync();

            string containerName = Guid.NewGuid().ToString("N");
            string blobName = Guid.NewGuid().ToString("N");

            Uri blobUri = new Uri(Path.Combine(client.Uri.ToString(), $"{containerName}/{blobName}"));

            try
            {
                var configuration = GetIntegrationDataStoreConfigurationOption();
                AzureBlobIntegrationDataStoreClient blobClient = new AzureBlobIntegrationDataStoreClient(initializer, configuration, new NullLogger<AzureBlobIntegrationDataStoreClient>());
                await blobClient.PrepareResourceAsync(containerName, blobName, CancellationToken.None);

                long count = 30;
                List<string> blockIds = new List<string>();
                for (long i = 0; i < count; ++i)
                {
                    using Stream input = new MemoryStream(Encoding.UTF8.GetBytes(i.ToString() + "\r\n"));
                    string blockId = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
                    await blobClient.UploadBlockAsync(blobUri, input, blockId, CancellationToken.None);
                    blockIds.Add(blockId);
                }

                await blobClient.CommitAsync(blobUri, blockIds.ToArray(), CancellationToken.None);

                BlockBlobClient output = new BlockBlobClient(configuration.Value.StorageAccountConnection, containerName, blobName);
                using Stream outputStream = new MemoryStream();
                await output.DownloadToAsync(outputStream);
                outputStream.Position = 0;
                using StreamReader reader = new StreamReader(outputStream);

                long currentLine = 0;
                string content = null;

                while ((content = await reader.ReadLineAsync()) != null)
                {
                    Assert.Equal(currentLine.ToString(), content);
                    currentLine++;
                }

                Assert.Equal(count, currentLine);
            }
            finally
            {
                var container = client.GetBlobContainerClient(containerName);
                await container.DeleteIfExistsAsync();
            }
        }

        [Fact(Skip = "Local tests need emulator.")]
        public async Task GivenStorageBlob_WhenAcquireLease_ThenLeaseIdShouldBeReturned()
        {
            IIntegrationDataStoreClientInitializer initializer = GetClientInitializer();
            BlobServiceClient client = await initializer.GetAuthorizedClientAsync();

            string containerName = Guid.NewGuid().ToString("N");
            string blobName = Guid.NewGuid().ToString("N");

            Uri blobUri = new Uri(Path.Combine(client.Uri.ToString(), $"{containerName}/{blobName}"));

            try
            {
                AzureBlobIntegrationDataStoreClient blobClient = new AzureBlobIntegrationDataStoreClient(initializer, GetIntegrationDataStoreConfigurationOption(), new NullLogger<AzureBlobIntegrationDataStoreClient>());
                await blobClient.PrepareResourceAsync(containerName, blobName, CancellationToken.None);

                long count = 30;
                List<string> blockIds = new List<string>();
                for (long i = 0; i < count; ++i)
                {
                    using Stream input = new MemoryStream(Encoding.UTF8.GetBytes(i.ToString() + "\r\n"));
                    string blockId = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
                    await blobClient.UploadBlockAsync(blobUri, input, blockId, CancellationToken.None);
                    blockIds.Add(blockId);
                }

                await blobClient.CommitAsync(blobUri, blockIds.ToArray(), CancellationToken.None);

                string leaseId = await blobClient.TryAcquireLeaseAsync(blobUri, blobName, CancellationToken.None);
                Assert.NotNull(leaseId);
                string nullLeaseId = await blobClient.TryAcquireLeaseAsync(blobUri, "dummy", CancellationToken.None);
                Assert.Null(nullLeaseId);

                await blobClient.TryReleaseLeaseAsync(blobUri, leaseId, CancellationToken.None);
            }
            finally
            {
                var container = client.GetBlobContainerClient(containerName);
                await container.DeleteIfExistsAsync();
            }
        }

        [Fact(Skip = "Local tests need emulator.")]
        public async Task GivenBlobUri_WhenCreateBlobClient_ThenBlobClientShouldBeFunctional()
        {
            IIntegrationDataStoreClientInitializer initializer = GetClientInitializer();
            BlobServiceClient client = await initializer.GetAuthorizedClientAsync();

            string containerName = Guid.NewGuid().ToString("N");
            string blobName = Guid.NewGuid().ToString("N");

            Uri blobUri = new Uri(Path.Combine(client.Uri.ToString(), $"{containerName}/{blobName}"));

            try
            {
                var configuration = GetIntegrationDataStoreConfigurationOption();
                AzureBlobIntegrationDataStoreClient blobClient = new AzureBlobIntegrationDataStoreClient(initializer, configuration, new NullLogger<AzureBlobIntegrationDataStoreClient>());
                await blobClient.PrepareResourceAsync(containerName, blobName, CancellationToken.None);

                long count = 30;
                List<string> blockIds = new List<string>();
                for (long i = 0; i < count; ++i)
                {
                    using Stream input = new MemoryStream(Encoding.UTF8.GetBytes(i.ToString() + "\r\n"));
                    string blockId = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
                    await blobClient.UploadBlockAsync(blobUri, input, blockId, CancellationToken.None);
                    blockIds.Add(blockId);
                }

                await blobClient.CommitAsync(blobUri, blockIds.ToArray(), CancellationToken.None);

                BlockBlobClient output = await initializer.GetAuthorizedBlockBlobClientAsync(blobUri);
                using Stream outputStream = new MemoryStream();
                await output.DownloadToAsync(outputStream);
                outputStream.Position = 0;
                using StreamReader reader = new StreamReader(outputStream);

                long currentLine = 0;
                string content = null;

                while ((content = await reader.ReadLineAsync()) != null)
                {
                    Assert.Equal(currentLine.ToString(), content);
                    currentLine++;
                }

                Assert.Equal(count, currentLine);
            }
            finally
            {
                var container = client.GetBlobContainerClient(containerName);
                await container.DeleteIfExistsAsync();
            }
        }

        [Fact]
        public async Task GivenNullUri_WhenDownloadingResource_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.DownloadResourceAsync(null, 0, CancellationToken.None));
        }

        [Fact]
        public async Task GivenBlob_WhenDownloadingResource_ThenOpensAtOffsetAndReturnsOwnedStream()
        {
            var uri = new Uri("https://example.com/container/blob");
            var blob = Substitute.For<BlobClient>();
            var inner = new MemoryStream(Encoding.UTF8.GetBytes("0123456789"));
            using var cancellation = new CancellationTokenSource();
            _clientInitializer.GetAuthorizedBlobClientAsync(uri).Returns(blob);
            blob.OpenReadAsync(Arg.Any<BlobOpenReadOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                inner.Position = call.ArgAt<BlobOpenReadOptions>(0).Position;
                return Task.FromResult<Stream>(inner);
            });
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            using (Stream stream = await client.DownloadResourceAsync(uri, 5, cancellation.Token))
            {
                var bytes = new byte[3];
                Assert.Equal(3, await stream.ReadAsync(bytes, 0, bytes.Length, cancellation.Token));
                Assert.Equal("567", Encoding.UTF8.GetString(bytes));
            }

            await blob.Received(1).OpenReadAsync(Arg.Is<BlobOpenReadOptions>(options => options.Position == 5 && options.Conditions == null), cancellation.Token);
            Assert.False(inner.CanRead);
        }

        [Fact]
        public async Task GivenCancelledToken_WhenDownloadingResource_ThenDoesNotCreateBlobClient()
        {
            var uri = new Uri("https://example.com/container/blob");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DownloadResourceAsync(uri, 0, cancellation.Token));
            await _clientInitializer.DidNotReceive().GetAuthorizedBlobClientAsync(Arg.Any<Uri>());
        }

        [Fact]
        public async Task GivenBlobOpenFailure_WhenDownloadingResource_ThenPropagatesFailure()
        {
            var uri = new Uri("https://example.com/container/blob");
            var blob = Substitute.For<BlobClient>();
            var failure = new InvalidOperationException("open failed");
            _clientInitializer.GetAuthorizedBlobClientAsync(uri).Returns(blob);
            blob.OpenReadAsync(Arg.Any<BlobOpenReadOptions>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<Stream>(failure));
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => client.DownloadResourceAsync(uri, 0, CancellationToken.None));

            Assert.Same(failure, actual);
        }

        [Theory]
        [InlineData(6, true)]
        [InlineData(13, false)]
        public async Task GivenBusyBlob_WhenDownloading_ThenRetriesUpToConfiguredLimit(int failures, bool succeeds)
        {
            var uri = new Uri("https://example.com/container/blob");
            using var handler = new BusyBlobHandler(failures);
            using var http = new HttpClient(handler);
            var options = IntegrationStoreBlobClientOptions.Create();
            Assert.Equal(12, options.Retry.MaxRetries);
            Assert.Equal(TimeSpan.FromMinutes(2), options.Retry.MaxDelay);
            Assert.Equal(global::Azure.Core.RetryMode.Exponential, options.Retry.Mode);
            options.Transport = new HttpClientTransport(http);
            options.Retry.Delay = TimeSpan.Zero;
            _clientInitializer.GetAuthorizedBlobClientAsync(uri).Returns(new BlobClient(uri, options));
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            if (succeeds)
            {
                using Stream stream = await client.DownloadResourceAsync(uri, 0, CancellationToken.None);
                Assert.Equal(failures + 1, handler.RequestCount);
                using var reader = new StreamReader(stream);
                Assert.Equal("abc", await reader.ReadToEndAsync());
            }
            else
            {
                await Assert.ThrowsAsync<RequestFailedException>(() => client.DownloadResourceAsync(uri, 0, CancellationToken.None));
                Assert.Equal(13, handler.RequestCount);
            }
        }

        [Fact]
        public async Task GivenInMemorySource_WhenDownloadingResource_ThenStartsAtOffsetWithoutBlobClient()
        {
            var uri = new Uri("inmemorytest://test");
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            using Stream initial = await client.DownloadResourceAsync(uri, 0, CancellationToken.None);
            using Stream offset = await client.DownloadResourceAsync(uri, 5, CancellationToken.None);
            initial.Position = 5;
            Assert.Equal(initial.ReadByte(), offset.ReadByte());
            await _clientInitializer.DidNotReceive().GetAuthorizedBlobClientAsync(Arg.Any<Uri>());
        }

        [Fact]
        public async Task GivenNullContainerId_WhenPreparingResource_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.PrepareResourceAsync(null, "file.txt", CancellationToken.None));
        }

        [Fact]
        public async Task GivenNullFileName_WhenPreparingResource_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.PrepareResourceAsync("container", null, CancellationToken.None));
        }

        [Theory]
        [InlineData("$web")]
        [InlineData("$logs")]
        [InlineData("UPPER")]
        [InlineData("a--b")]
        public async Task GivenInvalidContainerName_WhenPreparingResource_ThenBadRequestIsThrownAndContainerIsNotCreated(string containerName)
        {
            // Arrange
            var blobServiceClient = Substitute.For<BlobServiceClient>();
            _clientInitializer.GetAuthorizedClientAsync().Returns(blobServiceClient);
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            // Act
            var exception = await Assert.ThrowsAsync<IntegrationDataStoreException>(() => client.PrepareResourceAsync(containerName, "file.ndjson", CancellationToken.None));

            // Assert
            Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
            blobServiceClient.DidNotReceive().GetBlobContainerClient(Arg.Any<string>());
        }

        [Theory]
        [InlineData(PublicAccessType.Blob)]
        [InlineData(PublicAccessType.BlobContainer)]
        public async Task GivenExistingContainerWithPublicAccess_WhenPreparingResource_ThenBadRequestIsThrown(PublicAccessType publicAccess)
        {
            // Arrange
            BlobContainerClient container = SetupContainer(existingPublicAccess: publicAccess);
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            // Act
            var exception = await Assert.ThrowsAsync<IntegrationDataStoreException>(() => client.PrepareResourceAsync("fhirlogs", "file.ndjson", CancellationToken.None));

            // Assert
            Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
            container.DidNotReceive().GetBlobClient(Arg.Any<string>());
        }

        [Fact]
        public async Task GivenExistingPrivateContainer_WhenPreparingResource_ThenBlobUriIsReturned()
        {
            // Arrange
            BlobContainerClient container = SetupContainer(existingPublicAccess: PublicAccessType.None);
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            // Act
            Uri result = await client.PrepareResourceAsync("fhirlogs", "file.ndjson", CancellationToken.None);

            // Assert
            Assert.Equal(new Uri("https://test.blob.core.windows.net/fhirlogs/file.ndjson"), result);
            await container.Received(1).GetPropertiesAsync(Arg.Any<BlobRequestConditions>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenNewContainer_WhenPreparingResource_ThenPublicAccessIsNotQueried()
        {
            // Arrange
            BlobContainerClient container = SetupContainer(existingPublicAccess: null);
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            // Act
            Uri result = await client.PrepareResourceAsync("fhirlogs", "file.ndjson", CancellationToken.None);

            // Assert
            Assert.Equal(new Uri("https://test.blob.core.windows.net/fhirlogs/file.ndjson"), result);
            await container.DidNotReceive().GetPropertiesAsync(Arg.Any<BlobRequestConditions>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenManagedIdentityTimeout_WhenCreatingContainer_ThenRetriesContainerCreation()
        {
            // Arrange
            BlobContainerClient container = SetupContainer(existingPublicAccess: null);
            BlobContainerInfo info = BlobsModelFactory.BlobContainerInfo(new ETag("etag"), DateTimeOffset.UtcNow);
            container.CreateIfNotExistsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(
                Task.FromException<Response<BlobContainerInfo>>(new AuthenticationFailedException("Managed identity request timed out.", new TimeoutException())),
                Task.FromResult<Response<BlobContainerInfo>>(Response.FromValue(info, Substitute.For<Response>())));
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            // Act
            Uri result = await client.PrepareResourceAsync("fhirlogs", "file.ndjson", CancellationToken.None);

            // Assert
            Assert.Equal(new Uri("https://test.blob.core.windows.net/fhirlogs/file.ndjson"), result);
            await container.Received(2).CreateIfNotExistsAsync(cancellationToken: Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenManagedIdentityTimeout_WhenCheckingExistingContainer_ThenDoesNotRetryAccessCheck()
        {
            // Arrange
            BlobContainerClient container = SetupContainer(existingPublicAccess: PublicAccessType.None);
            container.GetPropertiesAsync(Arg.Any<BlobRequestConditions>(), Arg.Any<CancellationToken>()).Returns(
                Task.FromException<Response<BlobContainerProperties>>(new AuthenticationFailedException("Managed identity request timed out.", new TimeoutException())));
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            // Act & Assert
            await Assert.ThrowsAsync<AuthenticationFailedException>(() => client.PrepareResourceAsync("fhirlogs", "file.ndjson", CancellationToken.None));
            await container.Received(1).CreateIfNotExistsAsync(cancellationToken: Arg.Any<CancellationToken>());
            await container.Received(1).GetPropertiesAsync(Arg.Any<BlobRequestConditions>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenNullUri_WhenUploadingBlock_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);
            using var stream = new MemoryStream();

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.UploadBlockAsync(null, stream, "blockId", CancellationToken.None));
        }

        [Fact]
        public async Task GivenNullStream_WhenUploadingBlock_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);
            var uri = new Uri("https://test.blob.core.windows.net/container/blob");

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.UploadBlockAsync(uri, null, "blockId", CancellationToken.None));
        }

        [Fact]
        public async Task GivenNullBlockId_WhenUploadingBlock_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);
            var uri = new Uri("https://test.blob.core.windows.net/container/blob");
            using var stream = new MemoryStream();

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.UploadBlockAsync(uri, stream, null, CancellationToken.None));
        }

        [Fact]
        public async Task GivenNullUri_WhenCommitting_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);
            var blockIds = new[] { "block1", "block2" };

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.CommitAsync(null, blockIds, CancellationToken.None));
        }

        [Fact]
        public async Task GivenNullBlockIds_WhenCommitting_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);
            var uri = new Uri("https://test.blob.core.windows.net/container/blob");

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.CommitAsync(uri, null, CancellationToken.None));
        }

        [Fact]
        public async Task GivenNullUri_WhenAppendCommitting_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);
            var blockIds = new[] { "block1", "block2" };

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.AppendCommitAsync(null, blockIds, CancellationToken.None));
        }

        [Fact]
        public async Task GivenNullBlockIds_WhenAppendCommitting_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);
            var uri = new Uri("https://test.blob.core.windows.net/container/blob");

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.AppendCommitAsync(uri, null, CancellationToken.None));
        }

        [Fact]
        public async Task GivenNullUri_WhenGettingProperties_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.GetPropertiesAsync(null, CancellationToken.None));
        }

        [Fact]
        public async Task GivenNullUri_WhenAcquiringLease_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.TryAcquireLeaseAsync(null, "leaseId", CancellationToken.None));
        }

        [Fact]
        public async Task GivenNullUri_WhenReleasingLease_ThenThrowsArgumentNullException()
        {
            // Arrange
            var client = new AzureBlobIntegrationDataStoreClient(_clientInitializer, _configuration, _logger);

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.TryReleaseLeaseAsync(null, "leaseId", CancellationToken.None));
        }

        private static IIntegrationDataStoreClientInitializer GetClientInitializer()
        {
            return new AzureConnectionStringClientInitializerV2(GetIntegrationDataStoreConfigurationOption(), new NullLogger<AzureConnectionStringClientInitializerV2>());
        }

        private static IOptions<IntegrationDataStoreConfiguration> GetIntegrationDataStoreConfigurationOption()
        {
            return Options.Create(new IntegrationDataStoreConfiguration()
                            {
                                StorageAccountConnection = "UseDevelopmentStorage=true",
                            });
        }

        private BlobContainerClient SetupContainer(PublicAccessType? existingPublicAccess)
        {
            var blobServiceClient = Substitute.For<BlobServiceClient>();
            var container = Substitute.For<BlobContainerClient>();
            var blob = Substitute.For<BlobClient>();
            _clientInitializer.GetAuthorizedClientAsync().Returns(blobServiceClient);
            blobServiceClient.GetBlobContainerClient(Arg.Any<string>()).Returns(container);
            container.GetBlobClient(Arg.Any<string>()).Returns(blob);
            blob.Uri.Returns(new Uri("https://test.blob.core.windows.net/fhirlogs/file.ndjson"));

            if (existingPublicAccess.HasValue)
            {
                // CreateIfNotExistsAsync returns null when the container already exists.
                container.CreateIfNotExistsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(Task.FromResult<Response<BlobContainerInfo>>(null));
                BlobContainerProperties properties = BlobsModelFactory.BlobContainerProperties(lastModified: DateTimeOffset.UtcNow, eTag: new ETag("etag"), publicAccess: existingPublicAccess.Value);
                container.GetPropertiesAsync(Arg.Any<BlobRequestConditions>(), Arg.Any<CancellationToken>()).Returns(Response.FromValue(properties, Substitute.For<Response>()));
            }
            else
            {
                BlobContainerInfo info = BlobsModelFactory.BlobContainerInfo(new ETag("etag"), DateTimeOffset.UtcNow);
                container.CreateIfNotExistsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(Response.FromValue(info, Substitute.For<Response>()));
            }

            return container;
        }

        private sealed class BusyBlobHandler : HttpMessageHandler
        {
            private readonly int _failures;

            public BusyBlobHandler(int failures) => _failures = failures;

            public int RequestCount { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                RequestCount++;
                if (RequestCount <= _failures)
                {
                    var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    busy.Headers.TryAddWithoutValidation("x-ms-error-code", "ServerBusy");
                    return Task.FromResult(busy);
                }

                var response = new HttpResponseMessage(request.Method == HttpMethod.Head ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("abc")) };
                response.Headers.TryAddWithoutValidation("ETag", "\"test\"");
                response.Headers.TryAddWithoutValidation("x-ms-blob-type", "BlockBlob");
                response.Content.Headers.ContentLength = 3;
                response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 2, 3);
                response.Content.Headers.LastModified = DateTimeOffset.UtcNow;
                return Task.FromResult(response);
            }
        }
    }
}
