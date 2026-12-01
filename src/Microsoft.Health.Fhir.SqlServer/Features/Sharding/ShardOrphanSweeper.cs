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

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Removes the routing rows of one shard that no committed resource backs (ADR 2611 sections 1 and 3). Locators and added
    /// compartment pointers are written before the resource, outside its transaction, so a failed or rolled-back write leaves them
    /// behind. A locator is an orphan when its resource has no version on its home shard. A pointer is an orphan when the current
    /// version of its resource on the home shard no longer references the pointer's patient. Only rows that no put has refreshed
    /// within the grace period are considered, so rows of writes still in flight are kept.
    /// </summary>
    internal sealed class ShardOrphanSweeper
    {
        private readonly IShardStore _local;
        private readonly Func<short, IShardStore> _getStore;
        private readonly IShardMap _shardMap;
        private readonly int _gracePeriodSeconds;
        private readonly int _batchSize;
        private readonly ILogger _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="ShardOrphanSweeper"/> class.
        /// </summary>
        /// <param name="local">The store of the shard whose routing rows are swept.</param>
        /// <param name="getStore">Gets the store of a shard by id, to check the home shards of the rows.</param>
        /// <param name="shardMap">The shard map.</param>
        /// <param name="gracePeriodSeconds">How long a row must go unwritten before it may be deleted.</param>
        /// <param name="batchSize">How many rows are read and checked at a time.</param>
        /// <param name="logger">The logger.</param>
        public ShardOrphanSweeper(IShardStore local, Func<short, IShardStore> getStore, IShardMap shardMap, int gracePeriodSeconds, int batchSize, ILogger logger)
        {
            _local = EnsureArg.IsNotNull(local, nameof(local));
            _getStore = EnsureArg.IsNotNull(getStore, nameof(getStore));
            _shardMap = EnsureArg.IsNotNull(shardMap, nameof(shardMap));
            _gracePeriodSeconds = EnsureArg.IsGt(gracePeriodSeconds, 0, nameof(gracePeriodSeconds));
            _batchSize = EnsureArg.IsGt(batchSize, 0, nameof(batchSize));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        /// <summary>
        /// Sweeps every aged locator and pointer of the shard once.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The number of locators and pointers deleted.</returns>
        public async Task<(int Locators, int Pointers)> SweepAsync(CancellationToken cancellationToken)
        {
            int locators = await SweepLocatorsAsync(cancellationToken);
            int pointers = await SweepPointersAsync(cancellationToken);
            return (locators, pointers);
        }

        private async Task<int> SweepLocatorsAsync(CancellationToken cancellationToken)
        {
            int checkedRows = 0;
            int deleted = 0;
            ResourceLocatorEntry? after = null;
            IReadOnlyList<ResourceLocatorEntry> batch;
            do
            {
                batch = await _local.GetAgedResourceLocatorsAsync(after, _batchSize, _gracePeriodSeconds, cancellationToken);
                if (batch.Count == 0)
                {
                    break;
                }

                after = batch[^1];
                checkedRows += batch.Count;

                ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);
                var homes = batch.GroupBy(l => map.GetShardId(l.Bucket)).ToList();
                IReadOnlyList<ShardResourceKey>[] existing = await Task.WhenAll(
                    homes.Select(g => _getStore(g.Key).GetExistingResourceKeysAsync(g.Select(l => new ShardResourceKey(l.ResourceType, l.ResourceId)).ToList(), cancellationToken)));

                var found = existing.SelectMany(e => e).ToHashSet();
                var orphans = batch.Select(l => new ShardResourceKey(l.ResourceType, l.ResourceId)).Where(k => !found.Contains(k)).ToList();
                if (orphans.Count > 0)
                {
                    await _local.DeleteAgedResourceLocatorsAsync(orphans, _gracePeriodSeconds, cancellationToken);
                    deleted += orphans.Count;
                }
            }
            while (batch.Count == _batchSize);

            _logger.LogInformation("Orphan cleanup checked {Checked} aged locators and deleted {Deleted}.", checkedRows, deleted);
            return deleted;
        }

        private async Task<int> SweepPointersAsync(CancellationToken cancellationToken)
        {
            int checkedRows = 0;
            int deleted = 0;
            CompartmentPointerEntry? after = null;
            IReadOnlyList<CompartmentPointerEntry> batch;
            do
            {
                batch = await _local.GetAgedCompartmentPointersAsync(after, _batchSize, _gracePeriodSeconds, cancellationToken);
                if (batch.Count == 0)
                {
                    break;
                }

                after = batch[^1];
                checkedRows += batch.Count;

                ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);
                var homes = batch.GroupBy(p => map.GetShardId(p.HomeBucket)).ToList();
                IReadOnlyList<PatientReferenceEntry>[] references = await Task.WhenAll(
                    homes.Select(g => _getStore(g.Key).GetPatientReferencesAsync(g.Select(p => new ShardResourceKey(p.ResourceType, p.ResourceId)).Distinct().ToList(), cancellationToken)));

                // A soft-deleted current version has no references, so its pointers go, as on the write path.
                var valid = references.SelectMany(r => r).ToHashSet();
                var orphans = batch.Where(p => !valid.Contains(new PatientReferenceEntry(new ShardResourceKey(p.ResourceType, p.ResourceId), p.PatientId))).ToList();
                if (orphans.Count > 0)
                {
                    await _local.DeleteAgedCompartmentPointersAsync(orphans, _gracePeriodSeconds, cancellationToken);
                    deleted += orphans.Count;
                }
            }
            while (batch.Count == _batchSize);

            _logger.LogInformation("Orphan cleanup checked {Checked} aged compartment pointers and deleted {Deleted}.", checkedRows, deleted);
            return deleted;
        }
    }
}
