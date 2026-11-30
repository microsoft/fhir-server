// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using EnsureThat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// The request-scoped data store and search service of one shard. Dispose it at the end of the request.
    /// </summary>
    internal sealed class ShardScope : IDisposable
    {
        private readonly IServiceProvider _services;
        private SqlServerFhirDataStore _dataStore;
        private SqlServerSearchService _searchService;
        private bool _disposed;

        internal ShardScope(ShardContext shard, IServiceProvider services)
        {
            Shard = EnsureArg.IsNotNull(shard, nameof(shard));
            _services = EnsureArg.IsNotNull(services, nameof(services));
            TransactionHandler = new SqlTransactionHandler();
            ConnectionWrapperFactory = shard.CreateConnectionWrapperFactory(TransactionHandler);
        }

        /// <summary>
        /// Gets the shard.
        /// </summary>
        public ShardContext Shard { get; }

        /// <summary>
        /// Gets the transaction handler of this scope.
        /// </summary>
        public SqlTransactionHandler TransactionHandler { get; }

        /// <summary>
        /// Gets the connection wrapper factory of this scope.
        /// </summary>
        public SqlConnectionWrapperFactory ConnectionWrapperFactory { get; }

        /// <summary>
        /// Gets the data store of the shard.
        /// </summary>
        public SqlServerFhirDataStore DataStore
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _dataStore ??= ActivatorUtilities.CreateInstance<SqlServerFhirDataStore>(
                    _services,
                    Shard.RetryService,
                    ConnectionWrapperFactory,
                    TransactionHandler,
                    Shard.StoreClient);
            }
        }

        /// <summary>
        /// Gets the search service of the shard.
        /// </summary>
        public SqlServerSearchService SearchService
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _searchService ??= ActivatorUtilities.CreateInstance<SqlServerSearchService>(
                    _services,
                    (IFhirDataStore)DataStore,
                    Shard.RetryService,
                    Shard.Configuration);
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            TransactionHandler.Dispose();
        }
    }
}
