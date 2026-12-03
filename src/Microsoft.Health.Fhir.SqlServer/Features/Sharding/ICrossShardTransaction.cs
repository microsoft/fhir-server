// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// One atomic write across shard databases (ADR 2611 section 5). Disposing it without <see cref="CommitAsync"/> rolls it back.
    /// </summary>
    internal interface ICrossShardTransaction : IDisposable
    {
        /// <summary>
        /// Gets the number of distinct databases written in the transaction.
        /// </summary>
        int ShardCount { get; }

        /// <summary>
        /// Gets a value indicating whether the commit's outcome is unknown (in doubt): it may or may not have been applied.
        /// </summary>
        bool OutcomeUnknown { get; }

        /// <summary>
        /// Gets a value indicating whether the transaction was aborted because it ran past its timeout. Commands on its
        /// connections then fail, and nothing it wrote commits.
        /// </summary>
        bool TimedOut { get; }

        /// <summary>
        /// Gets the open connection to a database, enlisted in the transaction. Commands must not run concurrently on it.
        /// </summary>
        /// <param name="shardId">The shard id, or <see cref="ShardStoreProvider.CatalogShardId"/>.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The connection, owned by the transaction.</returns>
        Task<SqlConnection> GetConnectionAsync(short shardId, CancellationToken cancellationToken);

        /// <summary>
        /// Registers work that runs after the transaction commits, such as replica writes. It never runs if the transaction rolls back.
        /// Registered actions may run concurrently with each other, so they must not depend on one another.
        /// </summary>
        /// <param name="action">The work.</param>
        void OnCommitted(Func<CancellationToken, Task> action);

        /// <summary>
        /// Registers work that runs after the transaction is known to have rolled back, such as releasing resource locators
        /// that were written outside it. It never runs if the transaction commits or its outcome is unknown.
        /// </summary>
        /// <param name="action">The work.</param>
        void OnRolledBack(Func<CancellationToken, Task> action);

        /// <summary>
        /// Registers work that runs once when the transaction is disposed, whatever its outcome (committed, rolled back or in
        /// doubt), such as stopping a merge's transaction heartbeat. It must be quick and must not throw.
        /// </summary>
        /// <param name="action">The work.</param>
        void OnEnded(Action action);

        /// <summary>
        /// Commits the transaction. Committing a transaction that enlisted no database does nothing.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task.</returns>
        Task CommitAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Runs the work registered with <see cref="OnCommitted"/>. Never throws: the transaction has already committed.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task.</returns>
        Task RunCommittedActionsAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Runs the work registered with <see cref="OnRolledBack"/> once the transaction has rolled back. Does nothing if it
        /// committed or its outcome is unknown. Never throws.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task.</returns>
        Task RunRolledBackActionsAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Rolls the transaction back.
        /// </summary>
        void Rollback();
    }
}
