// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Branch 1 <see cref="IShardedMergeCoordinator"/> that wraps multi-shard write batches in an ambient
    /// .NET <see cref="TransactionScope"/> (Azure SQL Elastic Transactions / 2PC).
    /// Single-shard batches execute locally without creating a <see cref="TransactionScope"/> so they incur
    /// zero distributed transaction promotion overhead.
    /// </summary>
    public sealed class ElasticTransactionShardMergeCoordinator : IShardedMergeCoordinator, IDisposable
    {
        /// <summary>
        /// The <c>dbo.Parameters.Id</c> written by <c>docs/sharding-poc/sql/branch-1-elastic-2pc-patch.sql</c>.
        /// </summary>
        public const string PatchMarkerParameterId = "Sharding.Elastic2PCPatch";

        /// <summary>
        /// Minimum <c>dbo.Parameters.Number</c> version required for <see cref="PatchMarkerParameterId"/>.
        /// </summary>
        public const int RequiredPatchVersion = 1;

        private readonly IShardSqlClientFactory _shardSqlClientFactory;
        private readonly TimeSpan _transactionTimeout;
        private readonly Elastic2PCShardExecutionMode _shardExecutionMode;
        private readonly ILogger<ElasticTransactionShardMergeCoordinator> _logger;
        private readonly SemaphoreSlim _patchVerificationLock = new SemaphoreSlim(1, 1);
        private volatile bool _allShardsPatchVerified;

        /// <summary>
        /// Initializes a new instance of the <see cref="ElasticTransactionShardMergeCoordinator"/> class.
        /// </summary>
        /// <param name="shardingConfiguration">The sharding configuration specifying the elastic transaction timeout and shard execution mode.</param>
        /// <param name="shardSqlClientFactory">The shard SQL client factory used to verify the Branch 1 SQL patch marker on every shard.</param>
        /// <param name="logger">The logger.</param>
        internal ElasticTransactionShardMergeCoordinator(
            IOptions<SqlServerShardingConfiguration> shardingConfiguration,
            IShardSqlClientFactory shardSqlClientFactory,
            ILogger<ElasticTransactionShardMergeCoordinator> logger)
        {
            SqlServerShardingConfiguration config = EnsureArg.IsNotNull(shardingConfiguration?.Value, nameof(shardingConfiguration));
            _shardSqlClientFactory = EnsureArg.IsNotNull(shardSqlClientFactory, nameof(shardSqlClientFactory));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));

            if (config.ElasticTransactionTimeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(shardingConfiguration),
                    config.ElasticTransactionTimeout,
                    "ElasticTransactionTimeout must be greater than zero.");
            }

            if (config.ElasticTransactionTimeout > TransactionManager.MaximumTimeout)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(shardingConfiguration),
                    config.ElasticTransactionTimeout,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "ElasticTransactionTimeout ({0}) exceeds System.Transactions.TransactionManager.MaximumTimeout ({1}).",
                        config.ElasticTransactionTimeout,
                        TransactionManager.MaximumTimeout));
            }

            if (!Enum.IsDefined(config.Elastic2PCShardExecution))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(shardingConfiguration),
                    config.Elastic2PCShardExecution,
                    "Elastic2PCShardExecution is not a valid Elastic2PCShardExecutionMode value.");
            }

            _transactionTimeout = config.ElasticTransactionTimeout;
            _shardExecutionMode = config.Elastic2PCShardExecution;
        }

        /// <inheritdoc />
        public bool UsesAmbientTransaction => true;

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

            // Single-shard batches stay strictly local without opening a TransactionScope (no 2PC promotion).
            if (shardBatches.Count == 1)
            {
                ShardBatch<TItem> singleBatch = shardBatches[0];
                TResult singleResult = await shardOperation(
                    singleBatch,
                    new ShardMergeContext(singleBatch.ShardId, externalTransactionId: null, enlistInAmbientTransaction: false),
                    cancellationToken);

                return new[] { singleResult };
            }

            // Lazily verify once that every shard has docs/sharding-poc/sql/branch-1-elastic-2pc-patch.sql applied.
            await EnsureAllShardsPatchedAsync(cancellationToken);

            var transactionOptions = new TransactionOptions
            {
                IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted,
                Timeout = _transactionTimeout,
            };

            var abortCleanupActions = new ConcurrentQueue<Func<Exception, Task>>();
            int rollbackRequested = 0;
            Action requestRollback = () => Interlocked.Exchange(ref rollbackRequested, 1);
            TResult[] results;
            bool committed = false;
            Exception failure = null;

            try
            {
                using (var scope = new TransactionScope(
                    TransactionScopeOption.Required,
                    transactionOptions,
                    TransactionScopeAsyncFlowOption.Enabled))
                {
                    if (_shardExecutionMode == Elastic2PCShardExecutionMode.Parallel)
                    {
                        await PreEnlistShardsAsync(shardBatches, cancellationToken);

                        results = await ExecuteShardsInParallelAsync(
                            shardBatches,
                            shardOperation,
                            abortCleanupActions.Enqueue,
                            requestRollback,
                            cancellationToken);
                    }
                    else
                    {
                        results = await ExecuteShardsSequentiallyAsync(
                            shardBatches,
                            shardOperation,
                            abortCleanupActions.Enqueue,
                            requestRollback,
                            cancellationToken);
                    }

                    if (Volatile.Read(ref rollbackRequested) == 0)
                    {
                        scope.Complete();
                        committed = true;
                    }
                }
            }
            catch (Exception ex)
            {
                committed = false;
                failure = ex;
                throw;
            }
            finally
            {
                // Run abort cleanups AFTER TransactionScope.Dispose() completes so 2PC rollback has released
                // any locks on dbo.Transactions across every touched shard.
                if (!committed && !abortCleanupActions.IsEmpty)
                {
                    Exception cleanupReason = failure ?? new InvalidOperationException("Elastic 2PC transaction rolled back because a shard requested rollback.");
                    await RunAbortCleanupAsync(abortCleanupActions, cleanupReason);
                }
            }

            if (committed)
            {
                _logger.LogDebug(
                    "Completed Elastic 2PC transaction across {ShardCount} shards (mode={ExecutionMode}).",
                    shardBatches.Count,
                    _shardExecutionMode);
            }
            else
            {
                _logger.LogDebug(
                    "Rolled back Elastic 2PC transaction across {ShardCount} shards at shard request (mode={ExecutionMode}).",
                    shardBatches.Count,
                    _shardExecutionMode);
            }

            return results;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _patchVerificationLock.Dispose();
        }

        private async Task EnsureAllShardsPatchedAsync(CancellationToken cancellationToken)
        {
            if (_allShardsPatchVerified)
            {
                return;
            }

            await _patchVerificationLock.WaitAsync(cancellationToken);
            try
            {
                if (_allShardsPatchVerified)
                {
                    return;
                }

                // Suppress any outer ambient transaction so verifying dbo.Parameters never enlists a shard.
                using var suppressedScope = new TransactionScope(
                    TransactionScopeOption.Suppress,
                    TransactionScopeAsyncFlowOption.Enabled);

                int shardCount = _shardSqlClientFactory.ShardCount;
                for (int shardId = 0; shardId < shardCount; shardId++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    ISqlRetryService retryService = _shardSqlClientFactory.GetSqlRetryService(shardId);
                    await using var cmd = new SqlCommand("SELECT Number FROM dbo.Parameters WHERE Id = @Id")
                    {
                        CommandType = CommandType.Text,
                    };
                    cmd.Parameters.AddWithValue("@Id", PatchMarkerParameterId);

                    IReadOnlyList<double?> values = await retryService.ExecuteReaderAsync(
                        cmd,
                        reader => reader.IsDBNull(0) ? (double?)null : Convert.ToDouble(reader.GetValue(0), CultureInfo.InvariantCulture),
                        _logger,
                        logMessage: null,
                        cancellationToken,
                        isReadOnly: false);

                    double? patchVersion = values is { Count: > 0 } ? values[0] : null;
                    if (!patchVersion.HasValue || patchVersion.Value < RequiredPatchVersion)
                    {
                        string databaseName = _shardSqlClientFactory.GetConnectionBuilder(shardId)?.DefaultDatabase ?? "<unknown>";
                        throw new InvalidOperationException(
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Shard {0} (database '{1}') is missing the required Branch 1 Elastic 2PC SQL patch (dbo.Parameters Id='{2}', Number >= {3}). Apply docs/sharding-poc/sql/branch-1-elastic-2pc-patch.sql to every shard database before running Elastic2PC multi-shard writes.",
                                shardId,
                                databaseName,
                                PatchMarkerParameterId,
                                RequiredPatchVersion));
                    }
                }

                _allShardsPatchVerified = true;
                _logger.LogInformation(
                    "Verified Branch 1 Elastic 2PC SQL patch marker ('{MarkerId}' >= {RequiredVersion}) across all {ShardCount} shards.",
                    PatchMarkerParameterId,
                    RequiredPatchVersion,
                    shardCount);
            }
            finally
            {
                _patchVerificationLock.Release();
            }
        }

        /// <summary>
        /// Enlists every shard in the ambient transaction one at a time before parallel writes start.
        /// When a second shard enlists, SqlClient promotes the transaction by sending a command on the first
        /// shard's connection. If that connection is busy with a concurrent write, promotion fails with
        /// "There is already an open DataReader". Enlisting sequentially while connections are idle completes
        /// promotion up front; the parallel writes then reuse the enlisted pooled connections.
        /// </summary>
        private async Task PreEnlistShardsAsync<TItem>(IReadOnlyList<ShardBatch<TItem>> shardBatches, CancellationToken cancellationToken)
        {
            foreach (ShardBatch<TItem> batch in shardBatches.OrderBy(b => b.ShardId))
            {
                cancellationToken.ThrowIfCancellationRequested();

                ISqlRetryService retryService = _shardSqlClientFactory.GetSqlRetryService(batch.ShardId);
                await using var cmd = new SqlCommand("SELECT 1") { CommandType = CommandType.Text };
                await retryService.ExecuteReaderAsync(
                    cmd,
                    reader => reader.GetInt32(0),
                    _logger,
                    logMessage: null,
                    cancellationToken,
                    isReadOnly: false);
            }
        }

        private static async Task<TResult[]> ExecuteShardsSequentiallyAsync<TItem, TResult>(
            IReadOnlyList<ShardBatch<TItem>> shardBatches,
            Func<ShardBatch<TItem>, ShardMergeContext, CancellationToken, Task<TResult>> shardOperation,
            Action<Func<Exception, Task>> registerAbortCleanup,
            Action requestRollback,
            CancellationToken cancellationToken)
        {
            var results = new TResult[shardBatches.Count];

            // Execute shards sequentially in deterministic ascending ShardId order inside the root TransactionScope.
            for (int i = 0; i < shardBatches.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                ShardBatch<TItem> batch = shardBatches[i];
                results[i] = await shardOperation(
                    batch,
                    new ShardMergeContext(
                        batch.ShardId,
                        externalTransactionId: null,
                        enlistInAmbientTransaction: true,
                        registerAbortCleanup: registerAbortCleanup,
                        requestRollback: requestRollback),
                    cancellationToken);
            }

            return results;
        }

        private static async Task<TResult[]> ExecuteShardsInParallelAsync<TItem, TResult>(
            IReadOnlyList<ShardBatch<TItem>> shardBatches,
            Func<ShardBatch<TItem>, ShardMergeContext, CancellationToken, Task<TResult>> shardOperation,
            Action<Func<Exception, Task>> registerAbortCleanup,
            Action requestRollback,
            CancellationToken cancellationToken)
        {
            Transaction rootTransaction = Transaction.Current
                ?? throw new InvalidOperationException("Expected an active ambient TransactionScope when executing shards in Parallel Elastic 2PC mode.");

            var dependentClones = new DependentTransaction[shardBatches.Count];
            int createdClones = 0;
            try
            {
                for (int i = 0; i < shardBatches.Count; i++)
                {
                    dependentClones[i] = rootTransaction.DependentClone(DependentCloneOption.BlockCommitUntilComplete);
                    createdClones++;
                }
            }
            catch
            {
                for (int i = 0; i < createdClones; i++)
                {
                    dependentClones[i]?.Dispose();
                }

                throw;
            }

            var tasks = new Task<TResult>[shardBatches.Count];
            for (int i = 0; i < shardBatches.Count; i++)
            {
                ShardBatch<TItem> batch = shardBatches[i];
                DependentTransaction clone = dependentClones[i];
                tasks[i] = Task.Run(
                    () => ExecuteShardOnDependentCloneAsync(
                        batch,
                        clone,
                        registerAbortCleanup,
                        requestRollback,
                        shardOperation,
                        cancellationToken),
                    CancellationToken.None);
            }

            try
            {
                return await Task.WhenAll(tasks);
            }
            catch (Exception ex)
            {
                // Task.WhenAll surfaces the first faulted task in array order, which may be a shard that only failed
                // because another shard's error rolled back the shared 2PC transaction. Surface the root cause so
                // callers can classify it (e.g. retry on conflict) exactly as in non-sharded mode.
                ExceptionDispatchInfo.Throw(SelectRootCauseFailure(tasks) ?? ex);
                throw;
            }
        }

        internal static Exception SelectRootCauseFailure(IEnumerable<Task> tasks)
        {
            List<Exception> failures = tasks
                .Where(t => t.IsFaulted && t.Exception != null)
                .SelectMany(t => t.Exception.InnerExceptions)
                .ToList();

            return failures.FirstOrDefault(f => !IsSecondaryTransactionFailure(f)) ?? failures.FirstOrDefault();
        }

        private static bool IsSecondaryTransactionFailure(Exception exception)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is TransactionException || current is ObjectDisposedException || current is OperationCanceledException)
                {
                    return true;
                }
            }

            return false;
        }

        private static async Task<TResult> ExecuteShardOnDependentCloneAsync<TItem, TResult>(
            ShardBatch<TItem> batch,
            DependentTransaction dependentClone,
            Action<Func<Exception, Task>> registerAbortCleanup,
            Action requestRollback,
            Func<ShardBatch<TItem>, ShardMergeContext, CancellationToken, Task<TResult>> shardOperation,
            CancellationToken cancellationToken)
        {
            using (dependentClone)
            {
                bool operationSucceeded = false;
                try
                {
                    using (var workerScope = new TransactionScope(dependentClone, TransactionScopeAsyncFlowOption.Enabled))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        TResult result = await shardOperation(
                            batch,
                            new ShardMergeContext(
                                batch.ShardId,
                                externalTransactionId: null,
                                enlistInAmbientTransaction: true,
                                registerAbortCleanup: registerAbortCleanup,
                                requestRollback: requestRollback),
                            cancellationToken);

                        workerScope.Complete();
                        operationSucceeded = true;
                        return result;
                    }
                }
                catch (Exception ex)
                {
                    try
                    {
                        dependentClone.Rollback(ex);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Transaction already disposed/aborted by another shard or timeout.
                    }
                    catch (TransactionException)
                    {
                        // Transaction already aborted or completed.
                    }

                    throw;
                }
                finally
                {
                    if (operationSucceeded)
                    {
                        try
                        {
                            dependentClone.Complete();
                        }
                        catch (TransactionAbortedException)
                        {
                            // Another shard or timeout already aborted the root transaction; let the original failure surface.
                        }
                    }
                }
            }
        }

        private async Task RunAbortCleanupAsync(ConcurrentQueue<Func<Exception, Task>> abortCleanupActions, Exception failure)
        {
            using var suppressedScope = new TransactionScope(
                TransactionScopeOption.Suppress,
                TransactionScopeAsyncFlowOption.Enabled);

            while (abortCleanupActions.TryDequeue(out Func<Exception, Task> cleanupAction))
            {
                try
                {
                    await cleanupAction(failure);
                }
                catch (Exception cleanupEx)
                {
                    _logger.LogWarning(
                        cleanupEx,
                        "Failed to mark an allocated shard transaction failed after Elastic 2PC abort; TransactionWatchdog will clean it up after timeout.");
                }
            }
        }
    }
}
