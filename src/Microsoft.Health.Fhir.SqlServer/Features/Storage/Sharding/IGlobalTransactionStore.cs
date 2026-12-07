// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Control DB store for application-level global transactions and visibility watermark tracking.
    /// </summary>
    public interface IGlobalTransactionStore
    {
        /// <summary>
        /// Allocates a new monotonically increasing global transaction ID in the <c>InProgress</c> state.
        /// </summary>
        /// <param name="shardCount">The number of shards participating in this write batch.</param>
        /// <param name="leaseDuration">The lease lifetime before an unfinished transaction is eligible for expiry cleanup.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The allocated global transaction ID.</returns>
        Task<long> BeginTransactionAsync(int shardCount, TimeSpan leaseDuration, CancellationToken cancellationToken);

        /// <summary>
        /// Marks the specified global transaction as <c>Committed</c>.
        /// </summary>
        /// <param name="transactionId">The global transaction ID to commit.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        Task CommitTransactionAsync(long transactionId, CancellationToken cancellationToken);

        /// <summary>
        /// Marks the specified global transaction as <c>Aborted</c>.
        /// </summary>
        /// <param name="transactionId">The global transaction ID to abort.</param>
        /// <param name="failureReason">The failure reason recorded for diagnostics.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        Task AbortTransactionAsync(long transactionId, string failureReason, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the current global visibility watermark and any aborted transaction IDs at or below that boundary.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The current visibility snapshot.</returns>
        Task<GlobalTransactionVisibilitySnapshot> GetVisibilityAsync(CancellationToken cancellationToken);
    }
}
