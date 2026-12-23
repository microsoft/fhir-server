// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Azure.Core;
using Azure.Storage.Blobs;

namespace Microsoft.Health.Fhir.Azure.IntegrationDataStore
{
    internal static class IntegrationStoreBlobClientOptions
    {
        internal static BlobClientOptions Create()
        {
            var options = new BlobClientOptions();
            options.Retry.Mode = RetryMode.Exponential;
            options.Retry.MaxRetries = 12;
            options.Retry.MaxDelay = TimeSpan.FromMinutes(2);
            return options;
        }
    }
}
