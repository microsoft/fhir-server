// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Azure.Storage.Blobs;
using Microsoft.Health.Fhir.Core.Configs;

namespace Microsoft.Health.Fhir.Core.Features.Operations
{
    /// <summary>
    /// Resolves the storage account configured for the integration data store and checks whether
    /// blob URIs belong to it. The configured account is the trust boundary for import sources:
    /// the server's own credential must never be used against any other account.
    /// </summary>
    public static class IntegrationDataStoreStorageAccount
    {
        private const string StorageEmulatorConnectionStringPrefix = "UseDevelopmentStorage";

        /// <summary>
        /// Gets the blob endpoint of the configured integration storage account, or <c>null</c> when none is configured.
        /// </summary>
        /// <param name="integrationDataStoreConfiguration">The integration data store configuration.</param>
        /// <returns>The configured blob endpoint, or <c>null</c>.</returns>
        public static Uri GetConfiguredStorageAccountUri(IntegrationDataStoreConfiguration integrationDataStoreConfiguration)
        {
            if (integrationDataStoreConfiguration == null)
            {
                return null;
            }

            if (Uri.TryCreate(integrationDataStoreConfiguration.StorageAccountUri, UriKind.Absolute, out Uri storageAccountUri))
            {
                return storageAccountUri;
            }

            string connectionString = integrationDataStoreConfiguration.StorageAccountConnection;
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                return null;
            }

            if (connectionString.StartsWith(StorageEmulatorConnectionStringPrefix, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    return new BlobServiceClient(connectionString).Uri;
                }
                catch (ArgumentException)
                {
                    return null;
                }
                catch (FormatException)
                {
                    return null;
                }
            }

            // Derive the default account endpoint from AccountName so explicit BlobEndpoint overrides
            // cannot allow arbitrary hosts. This supports both full and minimal connection strings
            // (e.g. AccountName-only when using managed identity or other credential providers).
            string accountName = GetConnectionStringValue(connectionString, "AccountName");
            if (accountName == null)
            {
                return null;
            }

            string defaultEndpointsProtocol = GetConnectionStringValue(connectionString, "DefaultEndpointsProtocol") ?? Uri.UriSchemeHttps;
            string endpointSuffix = GetConnectionStringValue(connectionString, "EndpointSuffix") ?? "core.windows.net";

            return Uri.TryCreate($"{defaultEndpointsProtocol}://{accountName}.blob.{endpointSuffix}", UriKind.Absolute, out Uri connectionStringStorageAccountUri)
                ? connectionStringStorageAccountUri
                : null;
        }

        /// <summary>
        /// Determines whether <paramref name="blobUri"/> is hosted by the configured integration storage account.
        /// </summary>
        /// <param name="blobUri">The blob URI to check.</param>
        /// <param name="integrationDataStoreConfiguration">The integration data store configuration.</param>
        /// <returns><c>true</c> if the URI belongs to the configured account; otherwise <c>false</c>.</returns>
        public static bool IsInConfiguredStorageAccount(Uri blobUri, IntegrationDataStoreConfiguration integrationDataStoreConfiguration)
        {
            return IsInStorageAccount(blobUri, GetConfiguredStorageAccountUri(integrationDataStoreConfiguration));
        }

        /// <summary>
        /// Determines whether <paramref name="blobUri"/> is hosted by the storage account at <paramref name="storageAccountUri"/>.
        /// </summary>
        /// <param name="blobUri">The blob URI to check.</param>
        /// <param name="storageAccountUri">The storage account blob endpoint.</param>
        /// <returns><c>true</c> if scheme and host match; otherwise <c>false</c>.</returns>
        public static bool IsInStorageAccount(Uri blobUri, Uri storageAccountUri)
        {
            if (blobUri == null || !blobUri.IsAbsoluteUri || storageAccountUri == null || !storageAccountUri.IsAbsoluteUri)
            {
                return false;
            }

            // Match scheme and hostname only. The hostname is the security boundary; port is
            // intentionally not checked because callers may specify a port that differs from the
            // configured URI (e.g. Azure Storage always uses the default HTTPS port in production).
            return string.Equals(blobUri.Scheme, storageAccountUri.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(blobUri.IdnHost, storageAccountUri.IdnHost, StringComparison.OrdinalIgnoreCase);
        }

        private static string GetConnectionStringValue(string connectionString, string key)
        {
            foreach (string segment in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int separatorIndex = segment.IndexOf('=', StringComparison.Ordinal);
                if (separatorIndex > 0 && string.Equals(segment.Substring(0, separatorIndex), key, StringComparison.OrdinalIgnoreCase))
                {
                    string value = segment.Substring(separatorIndex + 1);
                    return string.IsNullOrWhiteSpace(value) ? null : value;
                }
            }

            return null;
        }
    }
}
