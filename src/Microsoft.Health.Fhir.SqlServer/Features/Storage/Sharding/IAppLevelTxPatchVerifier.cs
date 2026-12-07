// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Verifies (with per-database caching) that the Branch 2 application-level transaction SQL patch
    /// (<c>docs/sharding-poc/sql/branch-2-app-tx-patch.sql</c>) has been applied to the Control DB and shard DBs.
    /// </summary>
    public interface IAppLevelTxPatchVerifier
    {
        /// <summary>
        /// Ensures that Part 1 (Control DB) of the AppLevelTx SQL patch is installed on the Control DB.
        /// Cached after the first successful verification.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        Task EnsureControlDbPatchedAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Ensures that Part 2 (Shard DB) of the AppLevelTx SQL patch is installed on the specified shard.
        /// Cached per <paramref name="shardId"/> after the first successful verification.
        /// </summary>
        /// <param name="shardId">The zero-based shard identifier.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        Task EnsureShardPatchedAsync(int shardId, CancellationToken cancellationToken);
    }
}
