// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Abstractions.Features.Transactions;
using Microsoft.Health.Fhir.Core.Features.Persistence;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// A transaction started by <see cref="ShardedTransactionHandler"/>.
    /// </summary>
    /// <remarks>
    /// Resource writes to the catalog (catalog-homed resources such as SearchParameter) and to the shards all enlist in the
    /// cross-shard transaction, so they commit together. The catalog's local transaction only serves catalog writers that join
    /// <see cref="Microsoft.Health.SqlServer.Features.Storage.SqlTransactionHandler"/> directly; <see cref="Complete"/> refuses to
    /// commit a transaction that wrote through both, rather than leave a window in which one committed and the other didn't.
    /// </remarks>
    internal sealed class ShardedTransactionScope : ITransactionScope
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "The scope doesn't own its handler.")]
        private readonly ShardedTransactionHandler _handler;
        private readonly ITransactionScope _catalogScope;
        private readonly ICrossShardTransaction _transaction;
        private readonly ShardingResponseHeaders _responseHeaders;
        private readonly ShardingMetrics _metrics;
        private readonly ILogger _logger;
        private readonly Func<bool> _catalogTransactionUsed;
        private bool _completed;
        private bool _disposed;

        public ShardedTransactionScope(
            ShardedTransactionHandler handler,
            ITransactionScope catalogScope,
            ICrossShardTransaction transaction,
            ShardingResponseHeaders responseHeaders,
            ShardingMetrics metrics,
            ILogger logger,
            Func<bool> catalogTransactionUsed)
        {
            _handler = EnsureArg.IsNotNull(handler, nameof(handler));
            _catalogScope = EnsureArg.IsNotNull(catalogScope, nameof(catalogScope));
            _transaction = EnsureArg.IsNotNull(transaction, nameof(transaction));
            _responseHeaders = EnsureArg.IsNotNull(responseHeaders, nameof(responseHeaders));
            _metrics = EnsureArg.IsNotNull(metrics, nameof(metrics));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
            _catalogTransactionUsed = EnsureArg.IsNotNull(catalogTransactionUsed, nameof(catalogTransactionUsed));
        }

        // TODO: ITransactionScope.Complete is synchronous, so the commit and the post-commit work block a thread here. Make this
        // asynchronous once ITransactionScope (Microsoft.Health.Abstractions) offers an asynchronous Complete.
        public void Complete()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completed)
            {
                throw new InvalidOperationException("The transaction has already completed.");
            }

            if (_transaction.ShardCount > 0 && _catalogTransactionUsed())
            {
                throw new BadRequestException("This transaction combines catalog writes that can't join the cross-shard transaction with shard writes, so it can't be committed atomically.");
            }

            _transaction.CommitAsync(CancellationToken.None).GetAwaiter().GetResult();
            _catalogScope.Complete();
            _completed = true;

            int shards = _transaction.ShardCount;
            _transaction.RunCommittedActionsAsync(CancellationToken.None).GetAwaiter().GetResult();
            _responseHeaders.SetTransaction(0, shards);
            _metrics.TransactionCompleted(shards, committed: true);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                if (!_completed)
                {
                    int shards = _transaction.ShardCount;
                    _transaction.Rollback();
                    _metrics.TransactionCompleted(shards, committed: false);
                    _logger.LogInformation("A cross-shard transaction over {Shards} databases rolled back.", shards);

                    // Dispose is synchronous too (see the TODO on Complete), so releasing locators reserved for the rolled-back writes blocks here.
                    _transaction.RunRolledBackActionsAsync(CancellationToken.None).GetAwaiter().GetResult();
                }
            }
            finally
            {
                _transaction.Dispose();
                _handler.EndTransaction(_transaction);
                _catalogScope.Dispose();
            }
        }
    }
}
