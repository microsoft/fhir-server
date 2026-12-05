// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Identity;
using Azure.Storage.Blobs;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration.Merge;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage
{
    internal static class SqlAdlsStore
    {
        private static readonly object _initializationLock = new object();
        private static BlobContainerClient _containerClient;
        private static bool _isInitialized;

        internal static bool IsEnabled => _containerClient != null;

        internal static void Initialize(ISqlRetryService sqlRetryService, ILogger logger)
        {
            EnsureArg.IsNotNull(sqlRetryService, nameof(sqlRetryService));
            EnsureArg.IsNotNull(logger, nameof(logger));

            if (_isInitialized)
            {
                return;
            }

            lock (_initializationLock)
            {
                if (_isInitialized)
                {
                    return;
                }

                string accountName = GetStorageParameter(sqlRetryService, logger, "MergeResources.AdlsAccountName");
                string connectionString = GetStorageParameter(sqlRetryService, logger, "MergeResources.AdlsConnectionString");
                if (accountName != null)
                {
                    string accountKey = GetStorageParameter(sqlRetryService, logger, "MergeResources.AdlsAccountKey");
                    if (string.IsNullOrEmpty(accountKey))
                    {
                        throw new InvalidOperationException("The configured ADLS account name requires an account key.");
                    }

                    connectionString = $"DefaultEndpointsProtocol=https;AccountName={accountName};AccountKey={accountKey};EndpointSuffix=core.windows.net";
                }

                string accountUri = GetStorageParameter(sqlRetryService, logger, "MergeResources.AdlsAccountUri");
                if (accountName == null && connectionString == null && accountUri == null)
                {
                    _isInitialized = true;
                    return;
                }

                string databaseName = GetDatabaseName(sqlRetryService, logger);
                string containerName = $"fhir-adls-{databaseName.Substring(0, Math.Min(databaseName.Length, 50)).Replace("_", "-", StringComparison.InvariantCultureIgnoreCase).ToLowerInvariant()}";

                if (accountUri != null)
                {
                    string managedIdentityClientId = GetStorageParameter(sqlRetryService, logger, "MergeResources.AdlsAccountManagedIdentityClientId");
                    var containerUri = new Uri(new Uri(accountUri), containerName);
                    _containerClient = managedIdentityClientId == null
                        ? new BlobContainerClient(containerUri, new InteractiveBrowserCredential())
                        : new BlobContainerClient(containerUri, new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(managedIdentityClientId)));
                }
                else if (connectionString != null)
                {
                    _containerClient = new BlobServiceClient(connectionString).GetBlobContainerClient(containerName);
                }

                if (_containerClient != null)
                {
                    _containerClient.CreateIfNotExists();
                }

                _isInitialized = true;
            }
        }

        internal static async Task WriteTransactionAsync(long transactionId, IReadOnlyList<MergeResourceWrapper> resources, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resources, nameof(resources));
            var blob = GetContainerClient().GetBlobClient(RawResourceBlobName.ForTransaction(transactionId));
            await using var stream = await blob.OpenWriteAsync(overwrite: true, cancellationToken: cancellationToken);
            var offsets = await RawResourceBlobWriter.WriteAsync(stream, resources.Select(resource => resource.ResourceWrapper.RawResource.Data).ToList(), cancellationToken);
            for (var index = 0; index < resources.Count; index++)
            {
                resources[index].OffsetInFile = offsets[index];
            }
        }

        internal static string ReadResource(long transactionId, int offsetInFile)
        {
            var blob = GetContainerClient().GetBlobClient(RawResourceBlobName.ForTransaction(transactionId));
            using var stream = blob.OpenRead(offsetInFile);
            using var reader = new StreamReader(stream);
            return reader.ReadLine() ?? throw new EndOfStreamException($"No raw resource was found at offset {offsetInFile} in transaction {transactionId}.");
        }

        private static BlobContainerClient GetContainerClient()
        {
            return _containerClient ?? throw new InvalidOperationException("Raw-resource lake storage is not configured.");
        }

        private static string GetDatabaseName(ISqlRetryService sqlRetryService, ILogger logger)
        {
            using var command = new SqlCommand { CommandText = "SELECT DB_NAME()" };
            return command.ExecuteScalarAsync(sqlRetryService, logger, CancellationToken.None).GetAwaiter().GetResult() as string
                ?? throw new InvalidOperationException("SQL Server did not return the database name for lake container selection.");
        }

        private static string GetStorageParameter(ISqlRetryService sqlRetryService, ILogger logger, string parameterId)
        {
            using var command = new SqlCommand
            {
                CommandText = "SELECT Char FROM dbo.Parameters WHERE Id = @Id",
            };
            command.Parameters.Add("@Id", SqlDbType.VarChar, 128).Value = parameterId;
            object value = command.ExecuteScalarAsync(sqlRetryService, logger, CancellationToken.None).GetAwaiter().GetResult();
            return value == null || value == DBNull.Value ? null : (string)value;
        }
    }
}
