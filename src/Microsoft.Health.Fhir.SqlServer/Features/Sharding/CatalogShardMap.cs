// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Caches the shard map read from the catalog and refreshes it periodically.
    /// </summary>
    public sealed class CatalogShardMap : IShardMap, IDisposable
    {
        private readonly IShardCatalogStore _catalogStore;
        private readonly ShardingConfiguration _configuration;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<CatalogShardMap> _logger;
        private readonly TimeSpan _refreshInterval;
        private readonly SemaphoreSlim _refreshLock = new(1, 1);
        private volatile ShardMapSnapshot _current;
        private long _loadedAtTimestamp;

        /// <summary>
        /// Initializes a new instance of the <see cref="CatalogShardMap"/> class.
        /// </summary>
        /// <param name="catalogStore">The catalog store.</param>
        /// <param name="configuration">The sharding configuration.</param>
        /// <param name="logger">The logger.</param>
        public CatalogShardMap(IShardCatalogStore catalogStore, IOptions<ShardingConfiguration> configuration, ILogger<CatalogShardMap> logger)
            : this(catalogStore, configuration, TimeProvider.System, logger)
        {
        }

        internal CatalogShardMap(IShardCatalogStore catalogStore, IOptions<ShardingConfiguration> configuration, TimeProvider timeProvider, ILogger<CatalogShardMap> logger)
        {
            _catalogStore = EnsureArg.IsNotNull(catalogStore, nameof(catalogStore));
            _configuration = EnsureArg.IsNotNull(configuration?.Value, nameof(configuration));
            _timeProvider = EnsureArg.IsNotNull(timeProvider, nameof(timeProvider));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
            _refreshInterval = TimeSpan.FromSeconds(Math.Max(1, _configuration.ShardMapRefreshIntervalSeconds));
        }

        /// <inheritdoc />
        public ShardMapSnapshot Current => _current ?? throw new InvalidOperationException("The shard map hasn't been loaded from the catalog.");

        /// <summary>
        /// Loads the map, creating the default map in the catalog first when it has none.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The map.</returns>
        public async Task<ShardMapSnapshot> InitializeAsync(CancellationToken cancellationToken)
        {
            ShardMapSnapshot map = await _catalogStore.ReadShardMapAsync(cancellationToken);
            if (map == null)
            {
                IReadOnlyList<ShardConfiguration> shards = _configuration.OrderShardsById();
                for (int ordinal = 0; ordinal < shards.Count; ordinal++)
                {
                    if (shards[ordinal].Id != ordinal)
                    {
                        throw new InvalidOperationException(
                            $"{ShardingConfiguration.SectionName}: shard ids must be 0..{shards.Count - 1} to create the default shard map; found {shards[ordinal].Id}.");
                    }
                }

                _logger.LogInformation("Creating the default shard map with {BucketCount} buckets and {ShardCount} shards.", _configuration.BucketCount, shards.Count);
                await _catalogStore.InitializeShardMapAsync(_configuration.BucketCount, shards.Count, cancellationToken);
                map = await _catalogStore.ReadShardMapAsync(cancellationToken)
                    ?? throw new InvalidOperationException("The catalog has no shard map after initialization.");
            }

            Publish(map);
            return map;
        }

        /// <inheritdoc />
        public async Task<ShardMapSnapshot> GetAsync(CancellationToken cancellationToken)
        {
            ShardMapSnapshot current = _current;
            if (current != null && _timeProvider.GetElapsedTime(Interlocked.Read(ref _loadedAtTimestamp)) < _refreshInterval)
            {
                return current;
            }

            if (current == null)
            {
                return await RefreshAsync(cancellationToken);
            }

            // Stale but usable: refresh once, and let concurrent callers keep the cached map.
            if (!await _refreshLock.WaitAsync(0, cancellationToken))
            {
                return current;
            }

            try
            {
                return await LoadAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Refreshing the shard map failed; using map version {MapVersion}.", current.MapVersion);
                return current;
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        /// <inheritdoc />
        public async Task<ShardMapSnapshot> RefreshAsync(CancellationToken cancellationToken)
        {
            await _refreshLock.WaitAsync(cancellationToken);
            try
            {
                return await LoadAsync(cancellationToken);
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        /// <inheritdoc />
        public void Dispose() => _refreshLock.Dispose();

        private async Task<ShardMapSnapshot> LoadAsync(CancellationToken cancellationToken)
        {
            ShardMapSnapshot map = await _catalogStore.ReadShardMapAsync(cancellationToken)
                ?? throw new InvalidOperationException("The catalog has no shard map.");
            Publish(map);
            return map;
        }

        private void Publish(ShardMapSnapshot map)
        {
            Validate(map);

            ShardMapSnapshot previous = _current;
            if (previous != null && map.MapVersion < previous.MapVersion)
            {
                _logger.LogWarning("Ignoring shard map version {MapVersion}, older than the cached version {CachedVersion}.", map.MapVersion, previous.MapVersion);
                Interlocked.Exchange(ref _loadedAtTimestamp, _timeProvider.GetTimestamp());
                return;
            }

            if (previous == null || previous.MapVersion != map.MapVersion)
            {
                _logger.LogInformation("Loaded shard map version {MapVersion} with {ShardCount} shards.", map.MapVersion, map.ShardIds.Count);
            }

            _current = map;
            Interlocked.Exchange(ref _loadedAtTimestamp, _timeProvider.GetTimestamp());
        }

        private void Validate(ShardMapSnapshot map)
        {
            if (map.BucketCount != _configuration.BucketCount)
            {
                throw new InvalidOperationException(
                    $"The catalog shard map has {map.BucketCount} buckets, but {ShardingConfiguration.SectionName}:BucketCount is {_configuration.BucketCount}.");
            }

            var configured = _configuration.Shards.Select(s => s.Id).ToHashSet();
            foreach (short shardId in map.ShardIds)
            {
                if (!configured.Contains(shardId))
                {
                    throw new InvalidOperationException(
                        $"The catalog shard map version {map.MapVersion} uses shard {shardId}, which isn't in {ShardingConfiguration.SectionName}:Shards.");
                }
            }
        }
    }
}
