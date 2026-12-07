// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Branch 2 <see cref="IShardedMergeCoordinator"/> implementing application-level cross-shard transactions:
    /// verifies patch markers, allocates one global <c>TransactionId</c> range in the Control DB, renews its lease
    /// during shard writes, executes all touched shards independently in parallel (no 2PC locks) with disjoint surrogate
    /// ID offsets, commits or aborts strictly in the Control DB, and finalizes shards (commit cleanup or abort compensation).
    /// Also exposes <see cref="SweepUnfinalizedTransactionsAsync(CancellationToken)"/> for crash recovery and retention purging.
    /// </summary>
    internal sealed class AppLevelTransactionShardMergeCoordinator : IShardedMergeCoordinator, IAppLevelTransactionSweeper
    {
        private readonly IGlobalTransactionStore _globalTransactionStore;
        private readonly IShardTransactionFinalizer _shardFinalizer;
        private readonly IAppLevelTxPatchVerifier _patchVerifier;
        private readonly IShardSqlClientFactory _shardSqlClientFactory;
        private readonly SqlServerShardingConfiguration _configuration;
        private readonly ILogger<AppLevelTransactionShardMergeCoordinator> _logger;
        private readonly TimeProvider _timeProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="AppLevelTransactionShardMergeCoordinator"/> class.
        /// </summary>
        /// <param name="globalTransactionStore">The Control DB global transaction store.</param>
        /// <param name="shardFinalizer">The shard transaction finalizer.</param>
        /// <param name="patchVerifier">The AppLevelTx patch verifier.</param>
        /// <param name="shardSqlClientFactory">The shard SQL client factory.</param>
        /// <param name="shardingConfiguration">The sharding configuration.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="timeProvider">Optional time provider for deterministic heartbeat testing.</param>
        public AppLevelTransactionShardMergeCoordinator(
            IGlobalTransactionStore globalTransactionStore,
            IShardTransactionFinalizer shardFinalizer,
            IAppLevelTxPatchVerifier patchVerifier,
            IShardSqlClientFactory shardSqlClientFactory,
            IOptions<SqlServerShardingConfiguration> shardingConfiguration,
            ILogger<AppLevelTransactionShardMergeCoordinator> logger,
            TimeProvider timeProvider = null)
        {
            _globalTransactionStore = EnsureArg.IsNotNull(globalTransactionStore, nameof(globalTransactionStore));
            _shardFinalizer = EnsureArg.IsNotNull(shardFinalizer, nameof(shardFinalizer));
            _patchVerifier = EnsureArg.IsNotNull(patchVerifier, nameof(patchVerifier));
            _shardSqlClientFactory = EnsureArg.IsNotNull(shardSqlClientFactory, nameof(shardSqlClientFactory));
            _configuration = EnsureArg.IsNotNull(shardingConfiguration?.Value, nameof(shardingConfiguration));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        /// <inheritdoc />
        public bool SupportsMultiShardAtomicTransactions => true;

        /// <inheritdoc />
        public async Task<IReadOnlyList<TResult>> ExecuteAsync<TItem, TResult>(
            IReadOnlyList<ShardBatch<TItem>> shardBatches,
            Func<ShardBatch<TItem>, ShardMergeContext, CancellationToken, Task<TResult>> shardOperation,
            CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(shardBatches, nameof(shardBatches));
            EnsureArg.IsNotNull(shardOperation, nameof(shardOperation));

            if (shardBatches.Count == 0)
            {
                return Array.Empty<TResult>();
            }

            await _patchVerifier.EnsureControlDbPatchedAsync(cancellationToken);

            var touchedShardIds = new List<int>(shardBatches.Count);
            int totalResourceCount = 0;
            for (int i = 0; i < shardBatches.Count; i++)
            {
                int shardId = shardBatches[i].ShardId;
                if (!touchedShardIds.Contains(shardId))
                {
                    touchedShardIds.Add(shardId);
                }

                await _patchVerifier.EnsureShardPatchedAsync(shardId, cancellationToken);
                totalResourceCount += shardBatches[i].Items.Count;
            }

            int reservedCount = Math.Max(1, totalResourceCount);
            TimeSpan leaseDuration = TimeSpan.FromSeconds(_configuration.GlobalTransactionLeaseSeconds);

            GlobalTransactionAllocation allocation = await _globalTransactionStore.BeginTransactionAsync(
                reservedCount,
                touchedShardIds,
                leaseDuration,
                cancellationToken);
            long globalTransactionId = allocation.TransactionId;

            using var heartbeatStopCts = new CancellationTokenSource();
            using var shardExecutionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Exception heartbeatFailure = null;

            Task heartbeatTask = RunLeaseHeartbeatAsync(
                globalTransactionId,
                leaseDuration,
                ex =>
                {
                    heartbeatFailure = ex;
                    shardExecutionCts.Cancel();
                },
                heartbeatStopCts.Token);

            try
            {
                TResult[] results;
                try
                {
                    if (shardBatches.Count == 1)
                    {
                        ShardBatch<TItem> singleBatch = shardBatches[0];
                        var singleContext = new ShardMergeContext(
                            singleBatch.ShardId,
                            externalTransactionId: globalTransactionId,
                            enlistInAmbientTransaction: false,
                            surrogateIdOffset: 0,
                            globalResourceCount: reservedCount);

                        TResult singleResult = await shardOperation(singleBatch, singleContext, shardExecutionCts.Token);
                        results = new[] { singleResult };
                    }
                    else
                    {
                        var tasks = new Task<TResult>[shardBatches.Count];
                        int offset = 0;
                        for (int i = 0; i < shardBatches.Count; i++)
                        {
                            ShardBatch<TItem> batch = shardBatches[i];
                            var context = new ShardMergeContext(
                                batch.ShardId,
                                externalTransactionId: globalTransactionId,
                                enlistInAmbientTransaction: false,
                                surrogateIdOffset: offset,
                                globalResourceCount: reservedCount);
                            offset += batch.Items.Count;

                            tasks[i] = shardOperation(batch, context, shardExecutionCts.Token);
                        }

                        results = await Task.WhenAll(tasks);
                    }
                }
                finally
                {
                    await StopHeartbeatAsync(heartbeatStopCts, heartbeatTask);
                }

                if (heartbeatFailure != null)
                {
                    throw new InvalidOperationException(
                        $"Global transaction {globalTransactionId} lease renewal failed during shard writes.",
                        heartbeatFailure);
                }

                bool canFinalizeNow = await _globalTransactionStore.CommitTransactionAsync(globalTransactionId, cancellationToken);

                if (canFinalizeNow)
                {
                    await TryFinalizeCommittedShardsAsync(globalTransactionId, touchedShardIds);
                }

                return results;
            }
            catch (Exception ex)
            {
                await StopHeartbeatAsync(heartbeatStopCts, heartbeatTask);
                await TryAbortAndCompensateAsync(globalTransactionId, touchedShardIds, ex.Message);
                throw;
            }
        }

        /// <inheritdoc />
        public Task<int> SweepUnfinalizedTransactionsAsync(CancellationToken cancellationToken) =>
            SweepUnfinalizedTransactionsAsync(maxCount: 100, cancellationToken);

        /// <summary>
        /// Crash-recovery and deferred-cleanup sweeper: finalizes any aborted transactions (compensating shard writes
        /// so the visibility boundary can advance) and any committed transactions whose ID is at or below the current
        /// visibility boundary, then purges aged finalized rows from <c>dbo.GlobalTransactions</c>.
        /// </summary>
        /// <param name="maxCount">Maximum number of unfinalized transactions to process in this sweep.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The number of global transactions successfully finalized during this sweep.</returns>
        public async Task<int> SweepUnfinalizedTransactionsAsync(int maxCount = 100, CancellationToken cancellationToken = default)
        {
            EnsureArg.IsGt(maxCount, 0, nameof(maxCount));

            await _patchVerifier.EnsureControlDbPatchedAsync(cancellationToken);

            IReadOnlyList<UnfinalizedGlobalTransaction> pending = await _globalTransactionStore.GetUnfinalizedTransactionsAsync(maxCount, cancellationToken);
            int finalizedCount = 0;

            foreach (UnfinalizedGlobalTransaction tx in pending)
            {
                IReadOnlyList<int> targetShards = tx.ShardIds.Count > 0
                    ? tx.ShardIds
                    : Enumerable.Range(0, _shardSqlClientFactory.ShardCount).ToArray();

                try
                {
                    await FinalizeAllShardsAsync(tx.TransactionId, targetShards, tx.IsCommitted, cancellationToken);
                    await _globalTransactionStore.MarkTransactionFinalizedAsync(tx.TransactionId, cancellationToken);
                    finalizedCount++;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Sweeper failed to finalize {State} global transaction {GlobalTransactionId}; will retry on next sweep.",
                        tx.IsCommitted ? "Committed" : "Aborted",
                        tx.TransactionId);
                }
            }

            if (_configuration.FinalizedTransactionRetentionMinutes >= 0)
            {
                try
                {
                    await _globalTransactionStore.PurgeFinalizedTransactionsAsync(
                        TimeSpan.FromMinutes(_configuration.FinalizedTransactionRetentionMinutes),
                        batchSize: 10000,
                        cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Sweeper failed to purge aged finalized global transactions.");
                }
            }

            return finalizedCount;
        }

        private async Task RunLeaseHeartbeatAsync(
            long globalTransactionId,
            TimeSpan leaseDuration,
            Action<Exception> onRenewalFailure,
            CancellationToken stopToken)
        {
            TimeSpan interval = TimeSpan.FromMilliseconds(Math.Max(1000, leaseDuration.TotalMilliseconds / 3.0));

            try
            {
                while (!stopToken.IsCancellationRequested)
                {
                    await Task.Delay(interval, _timeProvider, stopToken);

                    if (stopToken.IsCancellationRequested)
                    {
                        break;
                    }

                    await _globalTransactionStore.RenewLeaseAsync(globalTransactionId, leaseDuration, stopToken);
                }
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                // Normal shutdown once shard writes complete.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Lease renewal failed for global transaction {GlobalTransactionId}; cancelling in-flight shard writes.",
                    globalTransactionId);
                onRenewalFailure(ex);
            }
        }

        private static async Task StopHeartbeatAsync(CancellationTokenSource heartbeatStopCts, Task heartbeatTask)
        {
            if (!heartbeatStopCts.IsCancellationRequested)
            {
                await heartbeatStopCts.CancelAsync();
            }

            if (heartbeatTask != null)
            {
                try
                {
                    await heartbeatTask;
                }
                catch (OperationCanceledException)
                {
                    // Expected when stopping heartbeat loop.
                }
            }
        }

        private async Task TryFinalizeCommittedShardsAsync(long globalTransactionId, IReadOnlyList<int> shardIds)
        {
            try
            {
                await FinalizeAllShardsAsync(globalTransactionId, shardIds, committed: true, CancellationToken.None);
                await _globalTransactionStore.MarkTransactionFinalizedAsync(globalTransactionId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Transaction is already committed in Control DB; leave State = 1 for SweepUnfinalizedTransactionsAsync.
                _logger.LogWarning(
                    ex,
                    "Immediate commit finalization failed for global transaction {GlobalTransactionId}; sweeper will retry.",
                    globalTransactionId);
            }
        }

        private async Task TryAbortAndCompensateAsync(long globalTransactionId, IReadOnlyList<int> shardIds, string failureReason)
        {
            try
            {
                await _globalTransactionStore.AbortTransactionAsync(globalTransactionId, failureReason, CancellationToken.None);
            }
            catch (Exception abortEx)
            {
                _logger.LogWarning(
                    abortEx,
                    "Failed to mark global transaction {GlobalTransactionId} as Aborted after failure.",
                    globalTransactionId);
            }

            try
            {
                await FinalizeAllShardsAsync(globalTransactionId, shardIds, committed: false, CancellationToken.None);
                await _globalTransactionStore.MarkTransactionFinalizedAsync(globalTransactionId, CancellationToken.None);
            }
            catch (Exception compensateEx)
            {
                // Leave State = 2 (Aborted, unfinalized) so visibility boundary stays blocked until sweeper finishes compensation.
                _logger.LogWarning(
                    compensateEx,
                    "Failed to compensate shards for aborted global transaction {GlobalTransactionId}; visibility boundary remains blocked until sweeper completes.",
                    globalTransactionId);
            }
        }

        private Task FinalizeAllShardsAsync(long globalTransactionId, IReadOnlyList<int> shardIds, bool committed, CancellationToken cancellationToken)
        {
            if (shardIds.Count == 1)
            {
                return _shardFinalizer.FinalizeShardTransactionAsync(shardIds[0], globalTransactionId, committed, cancellationToken);
            }

            var tasks = new Task[shardIds.Count];
            for (int i = 0; i < shardIds.Count; i++)
            {
                tasks[i] = _shardFinalizer.FinalizeShardTransactionAsync(shardIds[i], globalTransactionId, committed, cancellationToken);
            }

            return Task.WhenAll(tasks);
        }
    }
}
