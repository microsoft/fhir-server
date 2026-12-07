// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Control DB store for application-level global transactions, lease heartbeats, crash-recovery sweeping,
    /// and visibility watermark tracking.
    /// </summary>
    public interface IGlobalTransactionStore
    {
        /// <summary>
        /// Atomically allocates a new global transaction ID range (<c>datediff_big(ms, '0001-01-01', utc) * 80000 + uniquifier</c>)
        /// and inserts the transaction in the <c>InProgress</c> state.
        /// </summary>
        /// <param name="resourceCount">Total number of resource surrogate IDs to reserve across all shards in this batch.</param>
        /// <param name="shardIds">The zero-based shard IDs participating in this write batch.</param>
        /// <param name="leaseDuration">The lease lifetime before an unfinished transaction is eligible for expiry cleanup.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The allocated global transaction ID and starting sequence uniquifier.</returns>
        Task<GlobalTransactionAllocation> BeginTransactionAsync(
            int resourceCount,
            IReadOnlyList<int> shardIds,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken);

        /// <summary>
        /// Renews the lease on an active <c>InProgress</c> global transaction.
        /// Throws if the transaction is no longer <c>InProgress</c> (for example, already expired or aborted).
        /// </summary>
        /// <param name="transactionId">The global transaction ID.</param>
        /// <param name="leaseDuration">The new lease extension duration.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        Task RenewLeaseAsync(long transactionId, TimeSpan leaseDuration, CancellationToken cancellationToken);

        /// <summary>
        /// Marks the specified global transaction as <c>Committed</c>.
        /// Throws if the transaction was already aborted (e.g., due to lease expiry) or not found.
        /// </summary>
        /// <param name="transactionId">The global transaction ID to commit.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>
        /// <c>true</c> if no older blocking transaction exists so shards can finalize (flip old rows to history) immediately;
        /// <c>false</c> if finalization must wait for the sweeper once the visibility boundary passes <paramref name="transactionId"/>.
        /// </returns>
        Task<bool> CommitTransactionAsync(long transactionId, CancellationToken cancellationToken);

        /// <summary>
        /// Marks the specified global transaction as <c>Aborted</c>.
        /// Throws if the transaction was already committed.
        /// </summary>
        /// <param name="transactionId">The global transaction ID to abort.</param>
        /// <param name="failureReason">The failure reason recorded for diagnostics.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        Task AbortTransactionAsync(long transactionId, string failureReason, CancellationToken cancellationToken);

        /// <summary>
        /// Marks a <c>Committed</c> or <c>Aborted</c> transaction as <c>Finalized</c> after all touched shards
        /// have completed commit cleanup or abort compensation.
        /// </summary>
        /// <param name="transactionId">The global transaction ID.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        Task MarkTransactionFinalizedAsync(long transactionId, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the current scalar global visibility watermark from the Control DB.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The current visibility snapshot.</returns>
        Task<GlobalTransactionVisibilitySnapshot> GetVisibilityAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Retrieves committed (past boundary) and aborted transactions that still require shard finalization.
        /// </summary>
        /// <param name="maxCount">Maximum number of unfinalized transactions to return.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Ordered list of transactions ready for shard finalization (aborted first).</returns>
        Task<IReadOnlyList<UnfinalizedGlobalTransaction>> GetUnfinalizedTransactionsAsync(int maxCount, CancellationToken cancellationToken);

        /// <summary>
        /// Purges <c>Finalized</c> rows older than <paramref name="retention"/> from <c>dbo.GlobalTransactions</c>.
        /// </summary>
        /// <param name="retention">How long to retain finalized rows before deletion.</param>
        /// <param name="batchSize">Maximum rows to delete per call.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The number of rows deleted.</returns>
        Task<int> PurgeFinalizedTransactionsAsync(TimeSpan retention, int batchSize, CancellationToken cancellationToken);
    }
}
