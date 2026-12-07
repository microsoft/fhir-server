// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Provides the current global transaction visibility boundary used to filter search queries in application-level transaction mode.
    /// </summary>
    public interface IGlobalTransactionVisibilityProvider
    {
        /// <summary>
        /// Gets a recent <see cref="GlobalTransactionVisibilitySnapshot"/> from cache or the Control DB.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The visibility snapshot.</returns>
        Task<GlobalTransactionVisibilitySnapshot> GetVisibilityAsync(CancellationToken cancellationToken);
    }
}
