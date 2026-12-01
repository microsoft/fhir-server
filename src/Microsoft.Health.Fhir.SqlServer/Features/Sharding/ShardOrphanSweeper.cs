// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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
    /// <remarks>
    /// Each cycle reads at most the scan limit of rows per table, in key order, from a keyset cursor persisted in the shard's
    /// <c>dbo.Parameters</c>. At the end of a table the cursor wraps to the start, so every row is visited at least once every
    /// table size / scan limit cycles, and the work of a cycle doesn't grow with the table.
    /// </remarks>
    internal sealed class ShardOrphanSweeper
    {
        internal const string LocatorTable = "ResourceLocator";
        internal const string PointerTable = "CompartmentPointer";
        internal const string LocatorCursorId = "OrphanCleanupWatchdog.LocatorCursor";
        internal const string PointerCursorId = "OrphanCleanupWatchdog.PointerCursor";

        private readonly IShardStore _local;
        private readonly Func<short, IShardStore> _getStore;
        private readonly IShardMap _shardMap;
        private readonly int _gracePeriodSeconds;
        private readonly int _batchSize;
        private readonly int _scanLimit;
        private readonly ShardingMetrics _metrics;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="ShardOrphanSweeper"/> class.
        /// </summary>
        /// <param name="local">The store of the shard whose routing rows are swept.</param>
        /// <param name="getStore">Gets the store of a shard by id, to check the home shards of the rows.</param>
        /// <param name="shardMap">The shard map.</param>
        /// <param name="gracePeriodSeconds">How long a row must go unwritten before it may be deleted.</param>
        /// <param name="batchSize">How many rows are read and checked at a time.</param>
        /// <param name="scanLimit">How many rows of each table one cycle reads at most.</param>
        /// <param name="metrics">The sharding metrics.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="timeProvider">The time provider, or <c>null</c> for the system clock.</param>
        public ShardOrphanSweeper(
            IShardStore local,
            Func<short, IShardStore> getStore,
            IShardMap shardMap,
            int gracePeriodSeconds,
            int batchSize,
            int scanLimit,
            ShardingMetrics metrics,
            ILogger logger,
            TimeProvider timeProvider = null)
        {
            _local = EnsureArg.IsNotNull(local, nameof(local));
            _getStore = EnsureArg.IsNotNull(getStore, nameof(getStore));
            _shardMap = EnsureArg.IsNotNull(shardMap, nameof(shardMap));
            _gracePeriodSeconds = EnsureArg.IsGt(gracePeriodSeconds, 0, nameof(gracePeriodSeconds));
            _batchSize = EnsureArg.IsGt(batchSize, 0, nameof(batchSize));
            _scanLimit = EnsureArg.IsGt(scanLimit, 0, nameof(scanLimit));
            _metrics = EnsureArg.IsNotNull(metrics, nameof(metrics));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        /// <summary>
        /// Runs one cycle: reads up to the scan limit of locators and of pointers from where the previous cycle stopped, and
        /// deletes the aged orphans among them.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The rows read and deleted.</returns>
        public async Task<OrphanSweepResult> SweepAsync(CancellationToken cancellationToken)
        {
            (int locatorsScanned, int locatorsDeleted) = await SweepTableAsync<ResourceLocatorEntry>(
                LocatorTable,
                LocatorCursorId,
                c => c.ResourceType == null ? null : new ResourceLocatorEntry(c.ResourceType, c.ResourceId, 0),
                l => new SweepCursor { ResourceType = l.ResourceType, ResourceId = l.ResourceId },
                (after, count, ct) => _local.ScanResourceLocatorsAsync(after, count, _gracePeriodSeconds, ct),
                DeleteOrphanedLocatorsAsync,
                cancellationToken);

            (int pointersScanned, int pointersDeleted) = await SweepTableAsync<CompartmentPointerEntry>(
                PointerTable,
                PointerCursorId,
                c => c.ResourceType == null ? null : new CompartmentPointerEntry(c.PatientId, c.ResourceType, c.ResourceId, 0),
                p => new SweepCursor { PatientId = p.PatientId, ResourceType = p.ResourceType, ResourceId = p.ResourceId },
                (after, count, ct) => _local.ScanCompartmentPointersAsync(after, count, _gracePeriodSeconds, ct),
                DeleteOrphanedPointersAsync,
                cancellationToken);

            return new OrphanSweepResult(locatorsScanned, locatorsDeleted, pointersScanned, pointersDeleted);
        }

        private async Task<(int Scanned, int Deleted)> SweepTableAsync<T>(
            string table,
            string cursorId,
            Func<SweepCursor, T?> toAfter,
            Func<T, SweepCursor> toCursor,
            Func<T?, int, CancellationToken, Task<IReadOnlyList<ScannedRow<T>>>> scan,
            Func<IReadOnlyList<T>, CancellationToken, Task<int>> deleteOrphans,
            CancellationToken cancellationToken)
            where T : struct
        {
            SweepCursor cursor = await LoadCursorAsync(cursorId, cancellationToken);
            int scanned = 0;
            int deleted = 0;
            while (scanned < _scanLimit)
            {
                int request = Math.Min(_batchSize, _scanLimit - scanned);
                IReadOnlyList<ScannedRow<T>> rows = await scan(toAfter(cursor), request, cancellationToken);
                scanned += rows.Count;

                var aged = rows.Where(r => r.Aged).Select(r => r.Entry).ToList();
                if (aged.Count > 0)
                {
                    deleted += await deleteOrphans(aged, cancellationToken);
                }

                if (rows.Count < request)
                {
                    // The end of the table: the pass is complete. The next cycle starts a new pass from the first row, so a
                    // small table is read once per cycle rather than repeatedly.
                    DateTimeOffset now = _timeProvider.GetUtcNow();
                    double passSeconds = Math.Max(0, (now - cursor.PassStart).TotalSeconds);
                    _metrics.OrphanCleanupPassCompleted(table, _local.ShardId, passSeconds);

                    // Warning, so the sweep's progress reaches telemetry at the deployed default level, as the shard watchdogs' startup does.
                    _logger.LogWarning("Orphan cleanup completed a pass over {Table} on shard {ShardId} in {PassSeconds} s.", table, _local.ShardId, passSeconds);
                    cursor = new SweepCursor { PassStart = now };
                    await SaveCursorAsync(cursorId, cursor, cancellationToken);
                    break;
                }

                SweepCursor next = toCursor(rows[^1].Entry);
                next.PassStart = cursor.PassStart;
                cursor = next;
                await SaveCursorAsync(cursorId, cursor, cancellationToken);
            }

            _metrics.OrphanCleanupCycle(table, _local.ShardId, scanned, deleted);
            _logger.LogWarning("Orphan cleanup read {Scanned} rows of {Table} on shard {ShardId} and deleted {Deleted}.", scanned, table, _local.ShardId, deleted);
            return (scanned, deleted);
        }

        private async Task<int> DeleteOrphanedLocatorsAsync(IReadOnlyList<ResourceLocatorEntry> aged, CancellationToken cancellationToken)
        {
            ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);
            var homes = aged.GroupBy(l => map.GetShardId(l.Bucket)).ToList();
            IReadOnlyList<ShardResourceKey>[] existing = await Task.WhenAll(
                homes.Select(g => _getStore(g.Key).GetExistingResourceKeysAsync(g.Select(l => new ShardResourceKey(l.ResourceType, l.ResourceId)).ToList(), cancellationToken)));

            var found = existing.SelectMany(e => e).ToHashSet();
            var orphans = aged.Select(l => new ShardResourceKey(l.ResourceType, l.ResourceId)).Where(k => !found.Contains(k)).ToList();
            if (orphans.Count > 0)
            {
                await _local.DeleteAgedResourceLocatorsAsync(orphans, _gracePeriodSeconds, cancellationToken);
            }

            return orphans.Count;
        }

        private async Task<int> DeleteOrphanedPointersAsync(IReadOnlyList<CompartmentPointerEntry> aged, CancellationToken cancellationToken)
        {
            ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);
            var homes = aged.GroupBy(p => map.GetShardId(p.HomeBucket)).ToList();
            IReadOnlyList<PatientReferenceEntry>[] references = await Task.WhenAll(
                homes.Select(g => _getStore(g.Key).GetPatientReferencesAsync(g.Select(p => new ShardResourceKey(p.ResourceType, p.ResourceId)).Distinct().ToList(), cancellationToken)));

            // A soft-deleted current version has no references, so its pointers go, as on the write path.
            var valid = references.SelectMany(r => r).ToHashSet();
            var orphans = aged.Where(p => !valid.Contains(new PatientReferenceEntry(new ShardResourceKey(p.ResourceType, p.ResourceId), p.PatientId))).ToList();
            if (orphans.Count > 0)
            {
                await _local.DeleteAgedCompartmentPointersAsync(orphans, _gracePeriodSeconds, cancellationToken);
            }

            return orphans.Count;
        }

        private async Task<SweepCursor> LoadCursorAsync(string cursorId, CancellationToken cancellationToken)
        {
            string text = await _local.GetParameterTextAsync(cursorId, cancellationToken);
            if (!string.IsNullOrEmpty(text))
            {
                try
                {
                    SweepCursor cursor = JsonSerializer.Deserialize<SweepCursor>(text);
                    if (cursor != null && (cursor.ResourceType == null) == (cursor.ResourceId == null))
                    {
                        return cursor;
                    }
                }
                catch (JsonException)
                {
                }

                _logger.LogWarning("Orphan cleanup ignored the unreadable cursor {CursorId} on shard {ShardId} and restarts the pass.", cursorId, _local.ShardId);
            }

            return new SweepCursor { PassStart = _timeProvider.GetUtcNow() };
        }

        private Task SaveCursorAsync(string cursorId, SweepCursor cursor, CancellationToken cancellationToken)
            => _local.SetParameterTextAsync(cursorId, JsonSerializer.Serialize(cursor), cancellationToken);

        /// <summary>
        /// The persisted position of a pass: the key of the last row read, or no key at the start of a pass.
        /// </summary>
        private sealed class SweepCursor
        {
            public string PatientId { get; set; }

            public string ResourceType { get; set; }

            public string ResourceId { get; set; }

            public DateTimeOffset PassStart { get; set; }
        }
    }
}
