// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Execution context supplied by an <see cref="IShardedMergeCoordinator"/> to each per-shard merge delegate.
    /// Provides clean extension points for cross-shard transaction modes (for example, Elastic 2PC or application-level
    /// global transaction IDs) while imposing zero overhead in independent-shard mode.
    /// </summary>
    public sealed class ShardMergeContext
    {
        private readonly Action<Func<Exception, Task>> _registerAbortCleanup;
        private readonly Action _requestRollback;

        /// <summary>
        /// Initializes a new instance of the <see cref="ShardMergeContext"/> class.
        /// </summary>
        /// <param name="shardId">The zero-based target shard identifier.</param>
        /// <param name="externalTransactionId">Optional coordinator-allocated global transaction ID (<c>null</c> when each shard allocates its own transaction).</param>
        /// <param name="enlistInAmbientTransaction">Whether the shard write should enlist in an ambient transaction scope.</param>
        /// <param name="registerAbortCleanup">Optional coordinator callback used to register post-abort cleanup actions (such as marking independently committed <c>dbo.Transactions</c> rows failed after a 2PC rollback).</param>
        /// <param name="requestRollback">Optional coordinator callback used to mark the ambient cross-shard transaction rollback-only without throwing (for example, when a bundle transaction shard encounters a validation failure).</param>
        /// <param name="retryCancellationToken">Optional token that stops retries and retry delays (but not in-flight SQL calls) once a sibling shard has failed.</param>
        public ShardMergeContext(
            int shardId,
            long? externalTransactionId = null,
            bool enlistInAmbientTransaction = false,
            Action<Func<Exception, Task>> registerAbortCleanup = null,
            Action requestRollback = null,
            CancellationToken retryCancellationToken = default)
        {
            EnsureArg.IsGte(shardId, 0, nameof(shardId));

            ShardId = shardId;
            ExternalTransactionId = externalTransactionId;
            EnlistInAmbientTransaction = enlistInAmbientTransaction;
            RetryCancellationToken = retryCancellationToken;
            _registerAbortCleanup = registerAbortCleanup;
            _requestRollback = requestRollback;
        }

        /// <summary>
        /// Gets the zero-based target shard identifier.
        /// </summary>
        public int ShardId { get; }

        /// <summary>
        /// Gets an optional coordinator-supplied global transaction ID (<c>null</c> in Branch 0).
        /// </summary>
        public long? ExternalTransactionId { get; }

        /// <summary>
        /// Gets a value indicating whether the shard write should enlist in an ambient transaction (<c>false</c> in Branch 0).
        /// </summary>
        public bool EnlistInAmbientTransaction { get; }

        /// <summary>
        /// Gets a token that is cancelled when the request is cancelled or a sibling shard fails.
        /// Shard writes use it only to stop retrying; SQL calls already running are allowed to finish so a shard is never
        /// left half-written by a cancellation.
        /// </summary>
        public CancellationToken RetryCancellationToken { get; }

        /// <summary>
        /// Registers an asynchronous cleanup action to execute after the ambient cross-shard transaction aborts and disposes.
        /// No-op when the coordinator does not manage an ambient cross-shard transaction.
        /// </summary>
        /// <param name="cleanupAction">The cleanup delegate receiving the aborting exception (or <c>null</c>).</param>
        public void RegisterAbortCleanup(Func<Exception, Task> cleanupAction)
        {
            EnsureArg.IsNotNull(cleanupAction, nameof(cleanupAction));
            _registerAbortCleanup?.Invoke(cleanupAction);
        }

        /// <summary>
        /// Requests that the coordinator roll back the ambient cross-shard transaction without throwing an exception
        /// (for example, when one shard in a multi-shard transaction bundle returns a validation failure outcome).
        /// No-op when the coordinator does not manage an ambient cross-shard transaction.
        /// </summary>
        public void RequestRollback()
        {
            _requestRollback?.Invoke();
        }
    }
}
