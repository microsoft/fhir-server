// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Abstractions.Features.Transactions;
using Microsoft.Health.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// The transaction handler in sharded mode. A transaction pairs a <see cref="ICrossShardTransaction"/>, in which a sequential
    /// transaction bundle's catalog and shard writes enlist, with the catalog's local transaction, which existing catalog-only
    /// writers (such as the search parameter package writer) use through <see cref="SqlTransactionHandler"/>.
    /// </summary>
    internal sealed class ShardedTransactionHandler : ITransactionHandler, ICrossShardTransactionContext
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "The container owns the scoped catalog handler.")]
        private readonly SqlTransactionHandler _catalogHandler;
        private readonly ICrossShardTransactionFactory _factory;
        private readonly ShardingResponseHeaders _responseHeaders;
        private readonly ShardingMetrics _metrics;
        private readonly ILogger<ShardedTransactionHandler> _logger;

        public ShardedTransactionHandler(
            SqlTransactionHandler catalogHandler,
            ICrossShardTransactionFactory factory,
            ShardingResponseHeaders responseHeaders,
            ShardingMetrics metrics,
            ILogger<ShardedTransactionHandler> logger)
        {
            _catalogHandler = EnsureArg.IsNotNull(catalogHandler, nameof(catalogHandler));
            _factory = EnsureArg.IsNotNull(factory, nameof(factory));
            _responseHeaders = EnsureArg.IsNotNull(responseHeaders, nameof(responseHeaders));
            _metrics = EnsureArg.IsNotNull(metrics, nameof(metrics));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        public ICrossShardTransaction Current { get; private set; }

        public ITransactionScope BeginTransaction()
        {
            if (Current != null)
            {
                throw new TransactionFailedException("The existing cross-shard transaction should be completed before starting a new transaction.");
            }

            ITransactionScope catalogScope = _catalogHandler.BeginTransaction();
            Current = _factory.Begin();
            return new ShardedTransactionScope(this, catalogScope, Current, _responseHeaders, _metrics, _logger, () => _catalogHandler.SqlTransactionScope?.SqlTransaction != null);
        }

        // The catalog handler is a scoped service that the container disposes.
        public void Dispose()
        {
            Current?.Dispose();
            Current = null;
        }

        internal void EndTransaction(ICrossShardTransaction transaction)
        {
            if (ReferenceEquals(Current, transaction))
            {
                Current = null;
            }
        }
    }
}
