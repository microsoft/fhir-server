// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Abstractions.Features.Transactions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// A transaction started by <see cref="ShardedTransactionHandler"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="Complete"/> commits the shards first and then the catalog's local transaction. A failure between the two leaves
    /// the shard writes committed and the catalog writes rolled back; sequential transaction bundles write the catalog only for
    /// catalog-homed resources such as SearchParameter, so this window only matters for bundles that mix those with shard writes.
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
        private bool _completed;
        private bool _disposed;

        public ShardedTransactionScope(
            ShardedTransactionHandler handler,
            ITransactionScope catalogScope,
            ICrossShardTransaction transaction,
            ShardingResponseHeaders responseHeaders,
            ShardingMetrics metrics,
            ILogger logger)
        {
            _handler = EnsureArg.IsNotNull(handler, nameof(handler));
            _catalogScope = EnsureArg.IsNotNull(catalogScope, nameof(catalogScope));
            _transaction = EnsureArg.IsNotNull(transaction, nameof(transaction));
            _responseHeaders = EnsureArg.IsNotNull(responseHeaders, nameof(responseHeaders));
            _metrics = EnsureArg.IsNotNull(metrics, nameof(metrics));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        // ITransactionScope.Complete is synchronous, so the commit blocks here.
        public void Complete()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completed)
            {
                throw new InvalidOperationException("The transaction has already completed.");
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
