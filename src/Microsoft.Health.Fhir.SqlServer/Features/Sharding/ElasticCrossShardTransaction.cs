// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.SqlServer;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// A cross-shard transaction that enlists one connection per database in a distributed transaction (Azure SQL elastic
    /// transactions, ADR 2611 section 5).
    /// </summary>
    /// <remarks>
    /// The connections are enlisted explicitly rather than through an ambient <see cref="TransactionScope"/>, so the merge
    /// bookkeeping (the Begin/Commit transaction procedures and heartbeats) runs on its own connections outside the transaction,
    /// as it would under <see cref="TransactionScopeOption.Suppress"/>. The enlisted connections have no retry logic: a failed
    /// command dooms the transaction, which the caller retries as a whole. With one database enlisted the transaction stays
    /// local and is never promoted.
    /// <para>
    /// The second enlistment promotes the transaction through SqlClient's Azure SQL promoter on every platform; MSDTC is never
    /// used, so <see cref="TransactionManager.ImplicitDistributedTransactions"/> stays off. A promotion that doesn't produce a
    /// distributed identifier fails the transaction before anything commits.
    /// </para>
    /// </remarks>
    internal sealed class ElasticCrossShardTransaction : ICrossShardTransaction
    {
        internal const string OutcomeUnknownMessage = "The outcome of the transaction is unknown: its changes may or may not have been saved. Read the resources again before retrying the request.";

        internal const string TimedOutMessage = "The transaction took too long and was rolled back, so none of its changes were saved. Retry the request.";

        private const int MaxConcurrentCommittedActions = 8;

        private readonly Func<short, ISqlConnectionBuilder> _connectionBuilders;
        private readonly TimeSpan _timeout;
        private readonly ILogger _logger;
        private readonly SemaphoreSlim _enlistLock = new(1, 1);
        private readonly Dictionary<short, SqlConnection> _connections = new();
        private readonly HashSet<short> _writes = new();
        private readonly List<Func<CancellationToken, Task>> _committedActions = new();
        private readonly List<Func<CancellationToken, Task>> _rolledBackActions = new();
        private readonly List<Action> _endedActions = new();
        private readonly object _lock = new();
        private CommittableTransaction _transaction;
        private long _startedAt;
        private volatile bool _rollbackRequested;
        private volatile bool _timedOut;
        private bool _completed;
        private bool _committed;
        private bool _outcomeUnknown;
        private bool _disposed;

        public ElasticCrossShardTransaction(Func<short, ISqlConnectionBuilder> connectionBuilders, TimeSpan timeout, ILogger logger)
        {
            _connectionBuilders = EnsureArg.IsNotNull(connectionBuilders, nameof(connectionBuilders));
            _timeout = timeout;
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        public int ShardCount
        {
            get
            {
                lock (_lock)
                {
                    return _writes.Count;
                }
            }
        }

        public bool OutcomeUnknown => _outcomeUnknown;

        public bool TimedOut => _timedOut;

        public async Task<SqlConnection> GetConnectionAsync(short shardId, CancellationToken cancellationToken)
        {
            await _enlistLock.WaitAsync(cancellationToken);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_completed)
                {
                    throw new InvalidOperationException("The cross-shard transaction has completed.");
                }

                if (_connections.TryGetValue(shardId, out SqlConnection existing))
                {
                    return existing;
                }

                if (_transaction == null)
                {
                    _transaction = new CommittableTransaction(new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = _timeout });
                    _startedAt = Stopwatch.GetTimestamp();

                    // System.Transactions aborts a transaction that outlives its timeout on a timer thread, without telling the
                    // writer; its next command then fails with an error that doesn't say why.
                    _transaction.TransactionCompleted += OnTransactionCompleted;
                }

                SqlConnection connection = await _connectionBuilders(shardId).GetSqlConnectionAsync(cancellationToken: cancellationToken);
                try
                {
                    connection.RetryLogicProvider = null;
                    await connection.OpenAsync(cancellationToken);
                    connection.EnlistTransaction(_transaction);
                    if (_connections.Count > 0)
                    {
                        EnsurePromoted(_transaction, shardId, _logger);
                    }
                }
                catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException)
                {
                    await connection.DisposeAsync();
                    _logger.LogError(ex, "Could not enlist shard {ShardId} in a distributed transaction.", shardId);
                    throw new BadRequestException("A transaction that writes resources stored in different shards isn't supported by this server's platform.");
                }
                catch
                {
                    await connection.DisposeAsync();
                    throw;
                }

                _connections.Add(shardId, connection);
                lock (_lock)
                {
                    _writes.Add(shardId);
                }

                return connection;
            }
            finally
            {
                _enlistLock.Release();
            }
        }

        public void OnCommitted(Func<CancellationToken, Task> action)
        {
            EnsureArg.IsNotNull(action, nameof(action));
            lock (_lock)
            {
                _committedActions.Add(action);
            }
        }

        public void OnRolledBack(Func<CancellationToken, Task> action)
        {
            EnsureArg.IsNotNull(action, nameof(action));
            lock (_lock)
            {
                _rolledBackActions.Add(action);
            }
        }

        public void OnEnded(Action action)
        {
            EnsureArg.IsNotNull(action, nameof(action));
            lock (_lock)
            {
                _endedActions.Add(action);
            }
        }

        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completed)
            {
                throw new InvalidOperationException("The cross-shard transaction has completed.");
            }

            _completed = true;
            try
            {
                if (_transaction != null)
                {
                    await CommitAsync(_transaction, _logger);
                }

                _committed = true;
                lock (_lock)
                {
                    _rolledBackActions.Clear();
                }
            }
            catch (TransactionFailedException ex) when (ex.Message == OutcomeUnknownMessage)
            {
                _outcomeUnknown = true;
                throw;
            }
            catch (TransactionAbortedException ex) when (_timedOut || ex.InnerException is TimeoutException)
            {
                _timedOut = true;
                throw CreateTimeoutException(ex);
            }
            finally
            {
                CloseConnections();
            }
        }

        public async Task RunCommittedActionsAsync(CancellationToken cancellationToken)
        {
            List<Func<CancellationToken, Task>> actions;
            lock (_lock)
            {
                actions = _committedActions.ToList();
                _committedActions.Clear();
            }

            // Each merge registers its own completion, so a bundle has one action per entry; running them one after another would
            // add a round trip per entry to the response.
            await Parallel.ForEachAsync(
                actions,
                new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentCommittedActions, CancellationToken = CancellationToken.None },
                async (action, _) =>
                {
                    try
                    {
                        await action(cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Post-commit work of a cross-shard transaction failed.");
                    }
                });
        }

        public async Task RunRolledBackActionsAsync(CancellationToken cancellationToken)
        {
            List<Func<CancellationToken, Task>> actions;
            lock (_lock)
            {
                if (!_completed || _committed || _outcomeUnknown)
                {
                    return;
                }

                actions = _rolledBackActions.ToList();
                _rolledBackActions.Clear();
            }

            foreach (Func<CancellationToken, Task> action in actions)
            {
                try
                {
                    await action(cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Work after a cross-shard transaction rolled back failed.");
                }
            }
        }

        public void Rollback()
        {
            if (_completed || _disposed)
            {
                return;
            }

            _completed = true;
            _rollbackRequested = true;
            lock (_lock)
            {
                _committedActions.Clear();
            }

            try
            {
                _transaction?.Rollback();
            }
            catch (Exception ex) when (ex is TransactionException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "Rolling back a cross-shard transaction failed.");
            }
            finally
            {
                CloseConnections();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            Rollback();
            _disposed = true;
            _transaction?.Dispose();
            _enlistLock.Dispose();

            List<Action> actions;
            lock (_lock)
            {
                actions = _endedActions.ToList();
                _endedActions.Clear();
            }

            foreach (Action action in actions)
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Work at the end of a cross-shard transaction failed.");
                }
            }
        }

        /// <summary>
        /// Throws when enlisting another database didn't promote <paramref name="transaction"/> to a distributed transaction.
        /// </summary>
        /// <param name="transaction">The transaction that has more than one database enlisted.</param>
        /// <param name="shardId">The database that was just enlisted.</param>
        /// <param name="logger">The logger.</param>
        internal static void EnsurePromoted(Transaction transaction, short shardId, ILogger logger)
        {
            if (transaction.TransactionInformation.DistributedIdentifier != Guid.Empty)
            {
                return;
            }

            logger.LogError("Enlisting shard {ShardId} didn't promote the cross-shard transaction (promoter type {PromoterType}).", shardId, transaction.PromoterType);
            throw new TransactionFailedException("The server couldn't promote the transaction to a cross-shard (elastic) transaction, so nothing was committed.");
        }

        /// <summary>
        /// Commits <paramref name="transaction"/>. An in-doubt outcome, which may or may not have been applied, becomes a
        /// <see cref="TransactionFailedException"/> that is never retried.
        /// </summary>
        /// <param name="transaction">The transaction to commit.</param>
        /// <param name="logger">The logger.</param>
        /// <returns>A task that completes when the transaction has committed.</returns>
        internal static async Task CommitAsync(CommittableTransaction transaction, ILogger logger)
        {
            try
            {
                await Task.Factory.FromAsync(transaction.BeginCommit, transaction.EndCommit, null);
            }
            catch (TransactionInDoubtException ex)
            {
                logger.LogError(ex, "The outcome of cross-shard transaction {DistributedIdentifier} is unknown.", transaction.TransactionInformation.DistributedIdentifier);
                throw new TransactionFailedException(OutcomeUnknownMessage);
            }
        }

        /// <summary>
        /// Creates the error returned when a transaction ran past its timeout. Nothing it wrote committed, so the client can
        /// retry the request.
        /// </summary>
        /// <param name="innerException">The failure caused by the timeout.</param>
        /// <returns>The exception.</returns>
        internal static RequestTimeoutException CreateTimeoutException(Exception innerException)
            => new RequestTimeoutException(TimedOutMessage, innerException);

        private void OnTransactionCompleted(object sender, TransactionEventArgs e)
        {
            // An abort we didn't ask for is either the timeout or a failed command; the elapsed time tells them apart. The timer
            // is coarse, so allow it to fire slightly early.
            if (!_rollbackRequested
                && e.Transaction?.TransactionInformation.Status == TransactionStatus.Aborted
                && Stopwatch.GetElapsedTime(_startedAt) >= _timeout * 0.9)
            {
                _timedOut = true;
                _logger.LogWarning("A cross-shard transaction over {Shards} databases ran past its {Timeout} timeout and was aborted.", ShardCount, _timeout);
            }
        }

        /// <summary>
        /// Unenlists <paramref name="connection"/> from its finished transaction, then disposes it.
        /// </summary>
        /// <remarks>
        /// When a distributed transaction ends, SqlClient detaches it from the connection on the client only. The pooled
        /// session stays enlisted on the server, showing an open transaction and a database lock, until the connection is
        /// reused or the pool prunes it minutes later. Unenlisting before the connection goes back to the pool ends the
        /// session's enlistment straight away. It is best-effort: the transaction has already ended, so a failure here
        /// changes nothing it wrote.
        /// </remarks>
        /// <param name="connection">An enlisted connection whose transaction has committed or rolled back.</param>
        /// <param name="logger">The logger.</param>
        internal static void ReleaseConnection(SqlConnection connection, ILogger logger)
        {
            try
            {
                connection.EnlistTransaction(null);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Couldn't unenlist a shard connection from its finished cross-shard transaction.");
            }
            finally
            {
                connection.Dispose();
            }
        }

        private void CloseConnections()
        {
            foreach (SqlConnection connection in _connections.Values)
            {
                ReleaseConnection(connection, _logger);
            }

            _connections.Clear();
        }
    }
}
