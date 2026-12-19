// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Microsoft.Health.Fhir.Core.Features.Operations.Import
{
    /// <summary>
    /// Loader for import resource
    /// </summary>
    public interface IImportResourceLoader
    {
        /// <summary>
        /// Load import resources to a channel.
        /// </summary>
        /// <param name="resourceLocation">Resource location.</param>
        /// <param name="offset">Offset in the input.</param>
        /// <param name="bytesToRead">Number of bytes to read.</param>
        /// <param name="resourceType">FHIR resource type.</param>
        /// <param name="importMode">Import mode.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <param name="selectResourceId">Returns the resource ID to import, or null to skip it. Null disables filtering.</param>
        /// <param name="resourceIdSuffix">Optional suffix appended to the resource ID and matching references before parsing.</param>
        /// <param name="targetBaseUri">FHIR service base URI, used to rewrite absolute references to this service.</param>
        public (Channel<ImportResource> resourceChannel, Task loadTask) LoadResources(string resourceLocation, long offset, int bytesToRead, string resourceType, ImportMode importMode, CancellationToken cancellationToken, Func<string, string> selectResourceId = null, string resourceIdSuffix = null, Uri targetBaseUri = null);
    }
}
