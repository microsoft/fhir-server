// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Net;
using System.Threading.Tasks;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Azure.IntegrationDataStore;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Azure.UnitTests.IntegrationDataStore
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Operations)]
    public class AzureAccessTokenClientInitializerV2Tests
    {
        private readonly NullLogger<AzureAccessTokenClientInitializerV2> _logger = new NullLogger<AzureAccessTokenClientInitializerV2>();

        [Fact]
        public void GivenNullConfiguration_WhenCreatingInitializer_ThenThrowsArgumentNullException()
        {
            // Arrange & Act & Assert
            Assert.Throws<ArgumentNullException>(() => new AzureAccessTokenClientInitializerV2(null, _logger));
        }

        [Fact]
        public void GivenNullLogger_WhenCreatingInitializer_ThenThrowsArgumentNullException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration());

            // Act & Assert
            Assert.Throws<ArgumentNullException>(() => new AzureAccessTokenClientInitializerV2(config, null));
        }

        [Fact]
        public async Task GivenNullBlobUri_WhenGettingAuthorizedBlobClient_ThenThrowsArgumentNullException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountUri = "https://myaccount.blob.core.windows.net",
            });

            var initializer = new AzureAccessTokenClientInitializerV2(config, _logger);

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => initializer.GetAuthorizedBlobClientAsync(null));
        }

        [Fact]
        public async Task GivenNullBlobUri_WhenGettingAuthorizedBlockBlobClient_ThenThrowsArgumentNullException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountUri = "https://myaccount.blob.core.windows.net",
            });

            var initializer = new AzureAccessTokenClientInitializerV2(config, _logger);

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => initializer.GetAuthorizedBlockBlobClientAsync(null));
        }

        [Theory]
        [InlineData("https://otheraccount.blob.core.windows.net/secrets/data.ndjson")]
        [InlineData("https://configuredaccount.blob.core.windows.net.attacker.example/secrets/data.ndjson")]
        [InlineData("http://configuredaccount.blob.core.windows.net/secrets/data.ndjson")]
        public async Task GivenBlobUriOutsideConfiguredAccount_WhenGettingAuthorizedClients_ThenRequestIsRejected(string blobUri)
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountUri = "https://configuredaccount.blob.core.windows.net",
            });
            var initializer = new AzureAccessTokenClientInitializerV2(config, _logger);
            var foreignBlob = new Uri(blobUri);

            // Act
            var blobException = await Assert.ThrowsAsync<IntegrationDataStoreClientInitializerException>(() => initializer.GetAuthorizedBlobClientAsync(foreignBlob));
            var blockBlobException = await Assert.ThrowsAsync<IntegrationDataStoreClientInitializerException>(() => initializer.GetAuthorizedBlockBlobClientAsync(foreignBlob, config.Value));

            // Assert
            Assert.Equal(HttpStatusCode.BadRequest, blobException.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, blockBlobException.StatusCode);
        }

        [Fact]
        public async Task GivenBlobUriInConfiguredAccount_WhenGettingAuthorizedClients_ThenClientsAreReturned()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountUri = "https://configuredaccount.blob.core.windows.net",
            });
            var initializer = new AzureAccessTokenClientInitializerV2(config, _logger);
            var blobUri = new Uri("https://ConfiguredAccount.blob.core.windows.net/container/data.ndjson");

            // Act
            BlobClient blobClient = await initializer.GetAuthorizedBlobClientAsync(blobUri);
            BlockBlobClient blockBlobClient = await initializer.GetAuthorizedBlockBlobClientAsync(blobUri);

            // Assert
            Assert.Equal(blobUri, blobClient.Uri);
            Assert.Equal(blobUri, blockBlobClient.Uri);
        }

        [Fact]
        public async Task GivenEmptyStorageUri_WhenGettingAuthorizedClient_ThenThrowsException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountUri = string.Empty,
            });

            var initializer = new AzureAccessTokenClientInitializerV2(config, _logger);

            // Act & Assert
            var exception = await Assert.ThrowsAsync<IntegrationDataStoreClientInitializerException>(
                () => initializer.GetAuthorizedClientAsync());

            Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        }

        [Fact]
        public async Task GivenNullStorageUri_WhenGettingAuthorizedClient_ThenThrowsException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountUri = null,
            });

            var initializer = new AzureAccessTokenClientInitializerV2(config, _logger);

            // Act & Assert
            var exception = await Assert.ThrowsAsync<IntegrationDataStoreClientInitializerException>(
                () => initializer.GetAuthorizedClientAsync());

            Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        }

        [Fact]
        public async Task GivenInvalidStorageUri_WhenGettingAuthorizedClient_ThenThrowsException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountUri = "not-a-valid-uri",
            });

            var initializer = new AzureAccessTokenClientInitializerV2(config, _logger);

            // Act & Assert
            var exception = await Assert.ThrowsAsync<IntegrationDataStoreClientInitializerException>(
                () => initializer.GetAuthorizedClientAsync());

            Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        }

        [Fact]
        public async Task GivenEmptyStorageUri_WhenGettingAuthorizedClientWithConfig_ThenThrowsException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountUri = "https://myaccount.blob.core.windows.net",
            });

            var initializer = new AzureAccessTokenClientInitializerV2(config, _logger);
            var customConfig = new IntegrationDataStoreConfiguration
            {
                StorageAccountUri = string.Empty,
            };

            // Act & Assert
            var exception = await Assert.ThrowsAsync<IntegrationDataStoreClientInitializerException>(
                () => initializer.GetAuthorizedClientAsync(customConfig));

            Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        }

        [Fact]
        public async Task GivenInvalidStorageUri_WhenGettingAuthorizedClientWithConfig_ThenThrowsException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountUri = "https://myaccount.blob.core.windows.net",
            });

            var initializer = new AzureAccessTokenClientInitializerV2(config, _logger);
            var customConfig = new IntegrationDataStoreConfiguration
            {
                StorageAccountUri = "invalid-uri-format",
            };

            // Act & Assert
            var exception = await Assert.ThrowsAsync<IntegrationDataStoreClientInitializerException>(
                () => initializer.GetAuthorizedClientAsync(customConfig));

            Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        }
    }
}
