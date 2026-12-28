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
    public class AzureConnectionStringClientInitializerV2Tests
    {
        private readonly NullLogger<AzureConnectionStringClientInitializerV2> _logger = new NullLogger<AzureConnectionStringClientInitializerV2>();

        [Fact]
        public void GivenNullConfiguration_WhenCreatingInitializer_ThenThrowsArgumentNullException()
        {
            // Arrange & Act & Assert
            Assert.Throws<ArgumentNullException>(() => new AzureConnectionStringClientInitializerV2(null, _logger));
        }

        [Fact]
        public void GivenNullLogger_WhenCreatingInitializer_ThenThrowsArgumentNullException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration());

            // Act & Assert
            Assert.Throws<ArgumentNullException>(() => new AzureConnectionStringClientInitializerV2(config, null));
        }

        [Fact]
        public async Task GivenNullBlobUri_WhenGettingAuthorizedBlobClient_ThenThrowsArgumentNullException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountConnection = "UseDevelopmentStorage=true",
            });

            var initializer = new AzureConnectionStringClientInitializerV2(config, _logger);

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => initializer.GetAuthorizedBlobClientAsync(null));
        }

        [Fact]
        public async Task GivenNullBlobUri_WhenGettingAuthorizedBlockBlobClient_ThenThrowsArgumentNullException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountConnection = "UseDevelopmentStorage=true",
            });

            var initializer = new AzureConnectionStringClientInitializerV2(config, _logger);

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() => initializer.GetAuthorizedBlockBlobClientAsync(null));
        }

        [Theory]
        [InlineData("DefaultEndpointsProtocol=https;AccountName=configuredaccount;AccountKey=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=;EndpointSuffix=core.windows.net", "https://otheraccount.blob.core.windows.net/secrets/data.ndjson")]
        [InlineData("DefaultEndpointsProtocol=https;AccountName=configuredaccount;AccountKey=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=;EndpointSuffix=core.windows.net", "https://attacker.example/configuredaccount/data.ndjson")]
        [InlineData("UseDevelopmentStorage=true", "https://otheraccount.blob.core.windows.net/secrets/data.ndjson")]
        public async Task GivenBlobUriOutsideConfiguredAccount_WhenGettingAuthorizedClients_ThenRequestIsRejected(string connectionString, string blobUri)
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountConnection = connectionString,
            });
            var initializer = new AzureConnectionStringClientInitializerV2(config, _logger);
            var foreignBlob = new Uri(blobUri);

            // Act
            var blobException = await Assert.ThrowsAsync<IntegrationDataStoreClientInitializerException>(() => initializer.GetAuthorizedBlobClientAsync(foreignBlob));
            var blockBlobException = await Assert.ThrowsAsync<IntegrationDataStoreClientInitializerException>(() => initializer.GetAuthorizedBlockBlobClientAsync(foreignBlob, config.Value));

            // Assert
            Assert.Equal(HttpStatusCode.BadRequest, blobException.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, blockBlobException.StatusCode);
        }

        [Theory]
        [InlineData("DefaultEndpointsProtocol=https;AccountName=configuredaccount;AccountKey=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=;EndpointSuffix=core.windows.net", "https://configuredaccount.blob.core.windows.net/container/data.ndjson")]
        [InlineData("BlobEndpoint=https://custom.example.org/storage;DefaultEndpointsProtocol=https;AccountName=configuredaccount;AccountKey=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=;EndpointSuffix=core.windows.net", "https://custom.example.org/storage/container/data.ndjson")]
        [InlineData("UseDevelopmentStorage=true", "http://127.0.0.1:10000/devstoreaccount1/container/data.ndjson")]
        public async Task GivenBlobUriInConfiguredAccount_WhenGettingAuthorizedClients_ThenClientsAreReturned(string connectionString, string blobUri)
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountConnection = connectionString,
            });
            var initializer = new AzureConnectionStringClientInitializerV2(config, _logger);
            var uri = new Uri(blobUri);

            // Act
            BlobClient blobClient = await initializer.GetAuthorizedBlobClientAsync(uri);
            BlockBlobClient blockBlobClient = await initializer.GetAuthorizedBlockBlobClientAsync(uri);

            // Assert
            Assert.Equal(uri, blobClient.Uri);
            Assert.Equal(uri, blockBlobClient.Uri);
        }

        [Fact]
        public async Task GivenEmptyConnectionString_WhenGettingAuthorizedClient_ThenThrowsException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountConnection = string.Empty,
            });

            var initializer = new AzureConnectionStringClientInitializerV2(config, _logger);

            // Act & Assert
            var exception = await Assert.ThrowsAsync<IntegrationDataStoreClientInitializerException>(
                () => initializer.GetAuthorizedClientAsync());

            Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        }

        [Fact]
        public async Task GivenNullConnectionString_WhenGettingAuthorizedClient_ThenThrowsException()
        {
            // Arrange
            var config = Options.Create(new IntegrationDataStoreConfiguration
            {
                StorageAccountConnection = null,
            });

            var initializer = new AzureConnectionStringClientInitializerV2(config, _logger);

            // Act & Assert
            var exception = await Assert.ThrowsAsync<IntegrationDataStoreClientInitializerException>(
                () => initializer.GetAuthorizedClientAsync());

            Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        }
    }
}
