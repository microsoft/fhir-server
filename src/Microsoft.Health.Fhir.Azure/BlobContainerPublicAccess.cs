// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using EnsureThat;

namespace Microsoft.Health.Fhir.Azure
{
    internal static class BlobContainerPublicAccess
    {
        /// <summary>
        /// Creates the container if it does not exist and returns its public access level.
        /// A newly created container is always private, so <see cref="PublicAccessType.None"/> is returned for it.
        /// </summary>
        /// <param name="container">The blob container client.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The public access level of the container.</returns>
        public static async Task<PublicAccessType> CreateIfNotExistsAndGetPublicAccessAsync(BlobContainerClient container, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(container, nameof(container));

            // A null response means the container already existed.
            Response<BlobContainerInfo> created = await container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            if (created != null)
            {
                return PublicAccessType.None;
            }

            BlobContainerProperties properties = (await container.GetPropertiesAsync(cancellationToken: cancellationToken)).Value;
            return properties.PublicAccess ?? PublicAccessType.None;
        }

        /// <summary>
        /// Returns true when the access level allows anonymous read.
        /// </summary>
        /// <param name="publicAccess">The container public access level.</param>
        /// <returns>True if anonymous read is allowed.</returns>
        public static bool AllowsAnonymousRead(PublicAccessType publicAccess) =>
            publicAccess is PublicAccessType.Blob or PublicAccessType.BlobContainer;
    }
}
