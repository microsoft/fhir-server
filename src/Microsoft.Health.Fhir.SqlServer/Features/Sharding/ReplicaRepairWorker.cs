// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Rewrites replica copies that failed to write, from the current version in the resource's home database.
    /// </summary>
    internal sealed class ReplicaRepairWorker : BackgroundService
    {
        internal const int BatchSize = 100;
        internal const int LeaseSeconds = 60;

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IShardCatalogStore _catalogStore;
        private readonly IShardMap _shardMap;
        private readonly ResourcePlacementPolicy _placement;
        private readonly ISqlServerFhirModel _model;
        private readonly ShardReadiness _readiness;
        private readonly ShardingMetrics _metrics;
        private readonly ShardingConfiguration _configuration;
        private readonly ILogger<ReplicaRepairWorker> _logger;

        public ReplicaRepairWorker(
            IServiceScopeFactory scopeFactory,
            IShardCatalogStore catalogStore,
            IShardMap shardMap,
            ResourcePlacementPolicy placement,
            ISqlServerFhirModel model,
            ShardReadiness readiness,
            ShardingMetrics metrics,
            IOptions<ShardingConfiguration> configuration,
            ILogger<ReplicaRepairWorker> logger)
        {
            _scopeFactory = EnsureArg.IsNotNull(scopeFactory, nameof(scopeFactory));
            _catalogStore = EnsureArg.IsNotNull(catalogStore, nameof(catalogStore));
            _shardMap = EnsureArg.IsNotNull(shardMap, nameof(shardMap));
            _placement = EnsureArg.IsNotNull(placement, nameof(placement));
            _model = EnsureArg.IsNotNull(model, nameof(model));
            _readiness = EnsureArg.IsNotNull(readiness, nameof(readiness));
            _metrics = EnsureArg.IsNotNull(metrics, nameof(metrics));
            _configuration = EnsureArg.IsNotNull(configuration?.Value, nameof(configuration));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        /// <summary>
        /// Repairs one batch of queued replica copies and refreshes the repair metrics.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The number of repairs completed.</returns>
        internal async Task<int> RepairOnceAsync(CancellationToken cancellationToken)
        {
            IReadOnlyList<ReplicaRepairEntry> entries = await _catalogStore.DequeueReplicaRepairsAsync(BatchSize, LeaseSeconds, cancellationToken);
            int repaired = 0;

            if (entries.Count > 0)
            {
                ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);

                using IServiceScope scope = _scopeFactory.CreateScope();
                IShardStoreProvider stores = scope.ServiceProvider.GetRequiredService<IShardStoreProvider>();
                IResourceWrapperFactory wrapperFactory = scope.ServiceProvider.GetRequiredService<IResourceWrapperFactory>();

                foreach (ReplicaRepairEntry entry in entries)
                {
                    try
                    {
                        await RepairAsync(entry, map, stores, wrapperFactory, cancellationToken);
                        await _catalogStore.DeleteReplicaRepairAsync(entry.ResourceTypeId, entry.ResourceId, entry.ShardId, cancellationToken);
                        _metrics.ReplicaRepaired(entry.ShardId);
                        repaired++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        // The lease expires and the entry is retried.
                        _logger.LogWarning(ex, "Failed to repair the replica of resource type {ResourceTypeId} on shard {ShardId} (attempt {Attempts}).", entry.ResourceTypeId, entry.ShardId, entry.Attempts);
                    }
                }
            }

            _metrics.UpdateRepairStats(await _catalogStore.GetReplicaRepairStatsAsync(cancellationToken));
            return repaired;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await _readiness.EnsureReadyAsync(Timeout.InfiniteTimeSpan, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            TimeSpan interval = TimeSpan.FromSeconds(Math.Max(1, _configuration.ReplicaRepairIntervalSeconds));
            while (!stoppingToken.IsCancellationRequested)
            {
                int repaired = 0;
                try
                {
                    repaired = await RepairOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Replica repair failed.");
                }

                if (repaired == BatchSize)
                {
                    continue;
                }

                try
                {
                    await Task.Delay(interval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private async Task RepairAsync(ReplicaRepairEntry entry, ShardMapSnapshot map, IShardStoreProvider stores, IResourceWrapperFactory wrapperFactory, CancellationToken cancellationToken)
        {
            string resourceType = _model.GetResourceTypeName(entry.ResourceTypeId);
            var key = new ResourceKey(resourceType, entry.ResourceId);

            short bucket;
            IShardStore home;
            if (ShardedFhirDataStore.IsCatalogHomed(resourceType))
            {
                bucket = _placement.GetLocatorBucket(resourceType, entry.ResourceId);
                home = stores.Catalog;
            }
            else if (_placement.TryGetComputedBucket(resourceType, entry.ResourceId, out bucket))
            {
                short homeShardId = map.GetShardId(bucket);
                if (homeShardId == entry.ShardId)
                {
                    // The bucket moved to the target shard, which now holds the home copy.
                    return;
                }

                home = stores.GetShard(homeShardId);
            }
            else
            {
                _logger.LogWarning("Dropping the replica repair of {ResourceType} on shard {ShardId}: the type isn't replicated.", resourceType, entry.ShardId);
                return;
            }

            IShardStore target = stores.GetShard(entry.ShardId);
            IReadOnlyList<ResourceWrapper> source = await home.GetAsync(new[] { key }, cancellationToken);
            if (source.Count == 0)
            {
                await target.HardDeleteAsync(key, keepCurrentVersion: false, allowPartialSuccess: false, cancellationToken);
                return;
            }

            ResourceWrapper current = source[0];
            IReadOnlyList<ResourceWrapper> copy = await target.GetAsync(new[] { key }, cancellationToken);
            if (copy.Count > 0 && ParseVersion(copy[0].Version) >= ParseVersion(current.Version))
            {
                return;
            }

            // Stored resources are read without their search indices, so they're extracted again.
            wrapperFactory.Update(current);

            target.BucketIdProvider = _ => bucket;
            await target.MergeReplicaAsync(new[] { current }, cancellationToken);
        }

        private static int ParseVersion(string version) => int.Parse(version, CultureInfo.InvariantCulture);
    }
}
