// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using EnsureThat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Creates the stores of the shards on first use in a request and disposes their scopes with the request.
    /// </summary>
    internal sealed class ShardStoreProvider : IShardStoreProvider, IDisposable
    {
        /// <summary>
        /// The <see cref="IShardStore.ShardId"/> of the catalog database.
        /// </summary>
        public const short CatalogShardId = -1;

        private readonly IServiceProvider _services;
        private readonly IShardContextProvider _shardContextProvider;
        private readonly ISqlServerFhirModel _model;
        private readonly ISqlRetryService _catalogRetryService;
        private readonly ILogger<SqlShardStore> _logger;
        private readonly Dictionary<short, (ShardScope Scope, SqlShardStore Store)> _shards = new();
        private readonly object _lock = new();
        private SqlShardStore _catalog;
        private bool _disposed;

        public ShardStoreProvider(
            IServiceProvider services,
            IShardContextProvider shardContextProvider,
            ISqlServerFhirModel model,
            ISqlRetryService catalogRetryService,
            ILogger<SqlShardStore> logger)
        {
            _services = EnsureArg.IsNotNull(services, nameof(services));
            _shardContextProvider = EnsureArg.IsNotNull(shardContextProvider, nameof(shardContextProvider));
            _model = EnsureArg.IsNotNull(model, nameof(model));
            _catalogRetryService = EnsureArg.IsNotNull(catalogRetryService, nameof(catalogRetryService));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        /// <inheritdoc />
        public IShardStore Catalog
        {
            get
            {
                lock (_lock)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_catalog == null)
                    {
                        SqlServerFhirDataStore dataStore = _services.GetRequiredService<SqlServerFhirDataStore>();
                        SqlServerSearchService searchService = null;
                        _catalog = new SqlShardStore(
                            CatalogShardId,
                            dataStore,
                            _catalogRetryService,
                            _model,
                            () => searchService ??= ActivatorUtilities.CreateInstance<SqlServerSearchService>(_services, (IFhirDataStore)dataStore),
                            _logger);
                    }

                    return _catalog;
                }
            }
        }

        /// <inheritdoc />
        public IShardStore GetShard(short shardId)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_shards.TryGetValue(shardId, out (ShardScope Scope, SqlShardStore Store) entry))
                {
                    ShardScope scope = _shardContextProvider.CreateScope(shardId, _services);
                    entry = (scope, new SqlShardStore(shardId, scope.DataStore, scope.Shard.RetryService, _model, () => scope.SearchService, _logger));
                    _shards.Add(shardId, entry);
                }

                return entry.Store;
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                foreach ((ShardScope scope, SqlShardStore _) in _shards.Values)
                {
                    scope.Dispose();
                }

                _shards.Clear();
            }
        }
    }
}
