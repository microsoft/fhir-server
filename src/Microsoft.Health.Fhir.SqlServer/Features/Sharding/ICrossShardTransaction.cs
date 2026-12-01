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
        /// Gets the open connection to a database, enlisted in the transaction. Commands must not run concurrently on it.
        /// </summary>
        /// <param name="shardId">The shard id, or <see cref="ShardStoreProvider.CatalogShardId"/>.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The connection, owned by the transaction.</returns>
        Task<SqlConnection> GetConnectionAsync(short shardId, CancellationToken cancellationToken);

        /// <summary>
        /// Records a write to a database that commits with the transaction without being enlisted in it, such as the catalog's
        /// local transaction in a sequential transaction bundle.
        /// </summary>
        /// <param name="shardId">The shard id.</param>
        void RecordWrite(short shardId);

        /// <summary>
        /// Registers work that runs after the transaction commits, such as replica writes. It never runs if the transaction rolls back.
        /// </summary>
        /// <param name="action">The work.</param>
        void OnCommitted(Func<CancellationToken, Task> action);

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
        /// Rolls the transaction back.
        /// </summary>
        void Rollback();
    }
}
