// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    /// <summary>
    /// An <see cref="ICrossShardTransaction"/> that records what happens to it and hands out no real connections.
    /// </summary>
    internal sealed class FakeCrossShardTransaction : ICrossShardTransaction
    {
        private readonly List<Func<CancellationToken, Task>> _committedActions = new();

        public HashSet<short> Writes { get; } = new();

        public List<short> Enlisted { get; } = new();

        public bool Committed { get; private set; }

        public bool RolledBack { get; private set; }

        public bool Disposed { get; private set; }

        public bool CommittedActionsRan { get; private set; }

        public Exception CommitException { get; set; }

        public int ShardCount => Writes.Count;

        public int PendingCommittedActions => _committedActions.Count;

        public Task<SqlConnection> GetConnectionAsync(short shardId, CancellationToken cancellationToken)
        {
            lock (Writes)
            {
                if (Writes.Add(shardId))
                {
                    Enlisted.Add(shardId);
                }
            }

            return Task.FromResult<SqlConnection>(null);
        }

        public void RecordWrite(short shardId)
        {
            lock (Writes)
            {
                Writes.Add(shardId);
            }
        }

        public void OnCommitted(Func<CancellationToken, Task> action) => _committedActions.Add(action);

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            if (CommitException != null)
            {
                throw CommitException;
            }

            Committed = true;
            return Task.CompletedTask;
        }

        public async Task RunCommittedActionsAsync(CancellationToken cancellationToken)
        {
            CommittedActionsRan = true;
            foreach (Func<CancellationToken, Task> action in _committedActions)
            {
                await action(cancellationToken);
            }

            _committedActions.Clear();
        }

        public void Rollback()
        {
            if (!Committed)
            {
                RolledBack = true;
                _committedActions.Clear();
            }
        }

        public void Dispose()
        {
            Rollback();
            Disposed = true;
        }
    }
}
