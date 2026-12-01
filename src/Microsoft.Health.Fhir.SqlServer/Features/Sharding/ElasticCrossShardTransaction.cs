// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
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
    /// </remarks>
    internal sealed class ElasticCrossShardTransaction : ICrossShardTransaction
    {
        private readonly Func<short, ISqlConnectionBuilder> _connectionBuilders;
        private readonly TimeSpan _timeout;
        private readonly ILogger _logger;
        private readonly SemaphoreSlim _enlistLock = new(1, 1);
        private readonly Dictionary<short, SqlConnection> _connections = new();
        private readonly HashSet<short> _writes = new();
        private readonly List<Func<CancellationToken, Task>> _committedActions = new();
        private readonly object _lock = new();
        private CommittableTransaction _transaction;
        private bool _completed;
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

                _transaction ??= new CommittableTransaction(new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = _timeout });

                SqlConnection connection = await _connectionBuilders(shardId).GetSqlConnectionAsync(cancellationToken: cancellationToken);
                try
                {
                    connection.RetryLogicProvider = null;
                    await connection.OpenAsync(cancellationToken);
                    connection.EnlistTransaction(_transaction);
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

        public void RecordWrite(short shardId)
        {
            lock (_lock)
            {
                _writes.Add(shardId);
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
                    await Task.Factory.FromAsync(_transaction.BeginCommit, _transaction.EndCommit, null);
                }
            }
            finally
            {
                await CloseConnectionsAsync();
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

            foreach (Func<CancellationToken, Task> action in actions)
            {
                try
                {
                    await action(cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Post-commit work of a cross-shard transaction failed.");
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
                foreach (SqlConnection connection in _connections.Values)
                {
                    connection.Dispose();
                }

                _connections.Clear();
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
        }

        private async Task CloseConnectionsAsync()
        {
            foreach (SqlConnection connection in _connections.Values)
            {
                await connection.DisposeAsync();
            }

            _connections.Clear();
        }
    }
}
