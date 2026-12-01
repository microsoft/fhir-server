// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// An <see cref="IImporter"/> that loads each batch of <c>$import</c> resources into their home shards (ADR 2611 section 6).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>Each resource is placed on its own, from its content, so input order doesn't matter: a Patient doesn't need to exist,
    /// or be in the same file, before the resources that reference it. When a batch holds several versions of a located resource,
    /// the earliest places it. A locator written by an earlier batch or request keeps its placement.</item>
    /// <item>Locators and compartment pointers are written before the resources, one call per shard. A pointer without its
    /// resource is harmless, because search re-checks the resource on its home shard.</item>
    /// <item>The resources of a batch are imported with one call per home shard, in parallel. A file that holds only one
    /// shard's resources is imported with one call.</item>
    /// <item>Incremental loads remove the pointers of patients the current versions no longer reference. Initial loads don't
    /// read or remove pointers.</item>
    /// <item>Replicated types and SearchParameter resources are copied to the other shards after they're imported. A failed copy
    /// never fails the import: it is queued for <see cref="ReplicaRepairWorker"/>.</item>
    /// </list>
    /// </remarks>
    internal sealed class ShardedImporter : IImporter
    {
        private readonly IShardStoreProvider _stores;
        private readonly IShardMap _shardMap;
        private readonly ResourcePlacementPolicy _placement;
        private readonly IShardCatalogStore _catalogStore;
        private readonly ISqlServerFhirModel _model;
        private readonly ShardReadiness _readiness;
        private readonly ShardingMetrics _metrics;
        private readonly ImportJobConfiguration _importConfiguration;
        private readonly ILogger<ShardedImporter> _logger;

        public ShardedImporter(
            IShardStoreProvider stores,
            IShardMap shardMap,
            ResourcePlacementPolicy placement,
            IShardCatalogStore catalogStore,
            ISqlServerFhirModel model,
            ShardReadiness readiness,
            ShardingMetrics metrics,
            IOptions<OperationsConfiguration> operationsConfiguration,
            ILogger<ShardedImporter> logger)
        {
            _stores = EnsureArg.IsNotNull(stores, nameof(stores));
            _shardMap = EnsureArg.IsNotNull(shardMap, nameof(shardMap));
            _placement = EnsureArg.IsNotNull(placement, nameof(placement));
            _catalogStore = EnsureArg.IsNotNull(catalogStore, nameof(catalogStore));
            _model = EnsureArg.IsNotNull(model, nameof(model));
            _readiness = EnsureArg.IsNotNull(readiness, nameof(readiness));
            _metrics = EnsureArg.IsNotNull(metrics, nameof(metrics));
            _importConfiguration = EnsureArg.IsNotNull(operationsConfiguration?.Value?.Import, nameof(operationsConfiguration));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        public async Task<ImportProcessingProgress> Import(Channel<ImportResource> inputChannel, IImportErrorStore importErrorStore, ImportMode importMode, bool allowNegativeVersions, bool eventualConsistency, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(inputChannel, nameof(inputChannel));
            EnsureArg.IsNotNull(importErrorStore, nameof(importErrorStore));

            await _readiness.EnsureReadyAsync(cancellationToken);

            long succeededCount = 0;
            long processedBytes = 0;
            long? databaseMilliseconds = 0;
            long currentIndex = -1;
            var errors = new List<string>();
            var overlongReferenceIds = new List<OverlongReferenceIdCount>();
            var batch = new List<ImportResource>();

            await foreach (ImportResource resource in inputChannel.Reader.ReadAllAsync(cancellationToken))
            {
                currentIndex = resource.Index;
                batch.Add(resource);
                if (batch.Count < _importConfiguration.TransactionSize)
                {
                    continue;
                }

                BatchResult batchResult = await ImportBatchAsync(batch, errors, overlongReferenceIds, importMode, allowNegativeVersions, eventualConsistency, cancellationToken);
                succeededCount += batchResult.LoadedCount;
                processedBytes += batchResult.ProcessedBytes;
                databaseMilliseconds += batchResult.DatabaseMilliseconds;
                batch.Clear();
            }

            BatchResult last = await ImportBatchAsync(batch, errors, overlongReferenceIds, importMode, allowNegativeVersions, eventualConsistency, cancellationToken);
            succeededCount += last.LoadedCount;
            processedBytes += last.ProcessedBytes;
            databaseMilliseconds += last.DatabaseMilliseconds;

            try
            {
                await importErrorStore.UploadErrorsAsync(errors.ToArray(), cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to upload error logs.");
                throw;
            }

            var progress = new ImportProcessingProgress
            {
                SucceededResources = succeededCount,
                FailedResources = errors.Count,
                ProcessedBytes = processedBytes,
                CurrentIndex = currentIndex + 1,
                DatabaseMilliseconds = databaseMilliseconds,
            };

            OverlongReferenceIdCount.Merge(progress.OverlongReferenceIds, overlongReferenceIds);
            return progress;
        }

        private static ShardResourceKey ToShardKey(ResourceWrapper wrapper) => new(wrapper.ResourceTypeName, wrapper.ResourceId);

        /// <summary>
        /// Selects the version that places a located resource: the earliest version that isn't a delete.
        /// </summary>
        private static ResourceWrapper SelectPlacementVersion(List<ImportResource> versions)
        {
            List<ImportResource> live = versions.Where(v => !v.ResourceWrapper.IsDeleted).ToList();
            return (live.Count > 0 ? live : versions)
                .OrderBy(v => v.KeepVersion && int.TryParse(v.ResourceWrapper.Version, NumberStyles.Integer, CultureInfo.InvariantCulture, out int version) ? version : int.MaxValue)
                .ThenBy(v => v.ResourceWrapper.LastModified)
                .ThenBy(v => v.Index)
                .First()
                .ResourceWrapper;
        }

        private static int ParseVersion(string version)
            => int.TryParse(version, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : int.MinValue;

        private async Task<BatchResult> ImportBatchAsync(
            List<ImportResource> resources,
            List<string> errors,
            List<OverlongReferenceIdCount> overlongReferenceIds,
            ImportMode importMode,
            bool allowNegativeVersions,
            bool eventualConsistency,
            CancellationToken cancellationToken)
        {
            long totalBytes = resources.Sum(r => (long)r.Length);
            errors.AddRange(resources.Where(r => !string.IsNullOrEmpty(r.ImportError)).Select(r => r.ImportError));
            List<ImportResource> valid = resources.Where(r => string.IsNullOrEmpty(r.ImportError)).ToList();
            if (valid.Count == 0)
            {
                return new BatchResult(0, totalBytes, 0);
            }

            ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);

            // Buckets are kept per batch, so memory doesn't grow with the size of the import.
            Dictionary<ShardResourceKey, List<ImportResource>> byKey = valid
                .GroupBy(r => ToShardKey(r.ResourceWrapper))
                .ToDictionary(g => g.Key, g => g.ToList());
            var firstPlaced = new HashSet<ShardResourceKey>();
            Dictionary<ShardResourceKey, short> buckets = await PlaceAsync(byKey, firstPlaced, map, cancellationToken);

            Dictionary<ShardResourceKey, HashSet<string>> newPatients = GetNewPatients(byKey);
            Dictionary<ShardResourceKey, HashSet<string>> oldPatients = null;
            if (importMode == ImportMode.IncrementalLoad)
            {
                oldPatients = await ReadPatientReferencesAsync(newPatients.Keys, buckets, map, cancellationToken);
            }

            await PutPointersAsync(newPatients, buckets, map, cancellationToken);

            List<IGrouping<short, ImportResource>> groups = valid.GroupBy(r => GetHomeShardId(ToShardKey(r.ResourceWrapper), buckets, map)).ToList();

            // The lambda is async so that a store failing synchronously still yields a faulted task, and the placements are released.
            Task<ShardImportResult>[] tasks = groups
                .Select(async g => await GetStore(g.Key, buckets).ImportResourcesAsync(g.ToList(), importMode, allowNegativeVersions, eventualConsistency, cancellationToken))
                .ToArray();

            Exception failure = null;
            try
            {
                await Task.WhenAll(tasks);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            var succeeded = new List<(short ShardId, ShardImportResult Result)>();
            for (int i = 0; i < groups.Count; i++)
            {
                if (tasks[i].IsCompletedSuccessfully)
                {
                    ShardImportResult result = await tasks[i];
                    succeeded.Add((groups[i].Key, result));
                    _metrics.ResourcesImported(groups[i].Key, result.Loaded.Count);
                }
            }

            // Shards that imported their resources still get their replicas copied and their stale pointers removed.
            await ReplicateAsync(succeeded, buckets, map, cancellationToken);
            if (oldPatients != null)
            {
                await CleanUpPointersAsync(succeeded.Select(s => s.ShardId).ToHashSet(), oldPatients, newPatients, buckets, map, cancellationToken);
            }

            if (failure != null)
            {
                await ReleaseFailedPlacementsAsync(
                    groups.Where((g, i) => !tasks[i].IsCompletedSuccessfully).Select(g => (g.Key, g.Select(r => ToShardKey(r.ResourceWrapper)).Where(firstPlaced.Contains).Distinct().ToList())).ToList(),
                    newPatients,
                    buckets,
                    map);

                Exception first = tasks.Where(t => t.IsFaulted).Select(t => t.Exception.InnerException).FirstOrDefault() ?? failure;
                Debug.Assert(first != null, "A failed import has an exception.");
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
            }

            long? databaseMilliseconds = 0;
            int errorCount = 0;
            foreach ((_, ShardImportResult result) in succeeded)
            {
                errors.AddRange(result.Errors);
                errorCount += result.Errors.Count;
                OverlongReferenceIdCount.Merge(overlongReferenceIds, result.OverlongReferenceIds);
                databaseMilliseconds += result.DatabaseMilliseconds;
            }

            _logger.LogInformation("Imported {Count} resources to {ShardCount} shards with {ErrorCount} errors.", valid.Count, groups.Count, errorCount);
            return new BatchResult(valid.Count - errorCount, totalBytes, databaseMilliseconds);
        }

        /// <summary>
        /// Resolves the home bucket of every resource of a batch, writing the locators of resources that aren't placed yet.
        /// </summary>
        /// <param name="byKey">The versions of each resource of the batch.</param>
        /// <param name="firstPlaced">Receives the resources whose locators this batch wrote.</param>
        /// <param name="map">The shard map.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The home bucket of each resource.</returns>
        private async Task<Dictionary<ShardResourceKey, short>> PlaceAsync(Dictionary<ShardResourceKey, List<ImportResource>> byKey, HashSet<ShardResourceKey> firstPlaced, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            var buckets = new Dictionary<ShardResourceKey, short>(byKey.Count);
            var placed = new List<ResourceLocatorEntry>();
            foreach ((ShardResourceKey key, List<ImportResource> versions) in byKey)
            {
                if (ShardedFhirDataStore.IsCatalogHomed(key.ResourceType))
                {
                    buckets[key] = _placement.GetLocatorBucket(key.ResourceType, key.ResourceId);
                }
                else if (_placement.TryGetComputedBucket(key.ResourceType, key.ResourceId, out short bucket))
                {
                    buckets[key] = bucket;
                }
                else
                {
                    ResourceWrapper wrapper = SelectPlacementVersion(versions);
                    short placedBucket = _placement.Place(key.ResourceType, key.ResourceId, wrapper.SearchIndices ?? Array.Empty<SearchIndexEntry>()).Bucket;
                    placed.Add(new ResourceLocatorEntry(key.ResourceType, key.ResourceId, placedBucket));
                    buckets[key] = placedBucket;
                }
            }

            if (placed.Count > 0)
            {
                // Locators are inserted if absent, so a resource placed earlier keeps its bucket.
                List<IGrouping<short, ResourceLocatorEntry>> groups = placed
                    .GroupBy(l => map.GetShardId(_placement.GetLocatorBucket(l.ResourceType, l.ResourceId)))
                    .ToList();
                IReadOnlyList<ResourceLocatorEntry>[] effective = await Task.WhenAll(groups.Select(g => GetStore(g.Key, buckets).PutResourceLocatorsAsync(g.ToList(), cancellationToken)));
                var placedBuckets = placed.ToDictionary(l => new ShardResourceKey(l.ResourceType, l.ResourceId), l => l.Bucket);
                foreach (ResourceLocatorEntry locator in effective.SelectMany(e => e))
                {
                    var key = new ShardResourceKey(locator.ResourceType, locator.ResourceId);
                    buckets[key] = locator.Bucket;
                    if (placedBuckets[key] == locator.Bucket)
                    {
                        firstPlaced.Add(key);
                    }
                }
            }

            return buckets;
        }

        /// <summary>
        /// Releases the locators and pointers that a batch wrote for resources that a failed shard import didn't write, so they
        /// don't outlive an import that is abandoned. Never throws: a retried import reuses them.
        /// </summary>
        private async Task ReleaseFailedPlacementsAsync(
            List<(short ShardId, List<ShardResourceKey> Keys)> failed,
            Dictionary<ShardResourceKey, HashSet<string>> newPatients,
            Dictionary<ShardResourceKey, short> buckets,
            ShardMapSnapshot map)
        {
            failed = failed.Where(f => f.Keys.Count > 0).ToList();
            if (failed.Count == 0)
            {
                return;
            }

            int count = failed.Sum(f => f.Keys.Count);
            try
            {
                // The failed shard may have committed some of its resources before it failed.
                IReadOnlyList<ResourceWrapper>[] found = await Task.WhenAll(failed.Select(f =>
                    GetStore(f.ShardId, buckets).GetAsync(f.Keys.Select(k => new ResourceKey(k.ResourceType, k.ResourceId)).ToList(), CancellationToken.None)));
                HashSet<ShardResourceKey> existing = found.SelectMany(f => f).Select(ToShardKey).ToHashSet();
                List<ShardResourceKey> unwritten = failed.SelectMany(f => f.Keys).Where(k => !existing.Contains(k)).ToList();
                if (unwritten.Count == 0)
                {
                    return;
                }

                await Task.WhenAll(ToPointers(unwritten.Where(newPatients.ContainsKey).Select(k => (k, (IEnumerable<string>)newPatients[k])), buckets)
                    .GroupBy(p => map.GetShardId(GetPatientBucket(p.PatientId)))
                    .Select(g => GetStore(g.Key, buckets).DeleteCompartmentPointersAsync(g.ToList(), CancellationToken.None)));

                await Task.WhenAll(unwritten
                    .GroupBy(k => map.GetShardId(_placement.GetLocatorBucket(k.ResourceType, k.ResourceId)))
                    .Select(g => GetStore(g.Key, buckets).DeleteResourceLocatorsAsync(g.ToList(), CancellationToken.None)));

                _metrics.LocatorsReleased(unwritten.Count);
                _logger.LogInformation("Released the placements of {Count} imported resources that weren't written.", unwritten.Count);
            }
            catch (Exception ex)
            {
                _metrics.LocatorReleaseFailed(count);
                _logger.LogWarning(ex, "Failed to release the placements of {Count} imported resources that weren't written.", count);
            }
        }

        /// <summary>
        /// Gets the patients referenced by any imported version of each resource that can have compartment pointers.
        /// </summary>
        private Dictionary<ShardResourceKey, HashSet<string>> GetNewPatients(Dictionary<ShardResourceKey, List<ImportResource>> byKey)
        {
            var patients = new Dictionary<ShardResourceKey, HashSet<string>>();
            foreach ((ShardResourceKey key, List<ImportResource> versions) in byKey)
            {
                if (!_placement.HasCompartmentPointers(key.ResourceType))
                {
                    continue;
                }

                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (ResourceWrapper wrapper in versions.Select(v => v.ResourceWrapper).Where(w => !w.IsDeleted && w.SearchIndices != null))
                {
                    ids.UnionWith(_placement.GetCompartmentPatients(key.ResourceType, wrapper.SearchIndices));
                }

                patients[key] = ids;
            }

            return patients;
        }

        private async Task<Dictionary<ShardResourceKey, HashSet<string>>> ReadPatientReferencesAsync(IEnumerable<ShardResourceKey> keys, Dictionary<ShardResourceKey, short> buckets, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            List<IGrouping<short, ShardResourceKey>> groups = keys.GroupBy(k => GetHomeShardId(k, buckets, map)).ToList();
            IReadOnlyList<PatientReferenceEntry>[] references = await Task.WhenAll(groups.Select(g => GetStore(g.Key, buckets).GetPatientReferencesAsync(g.ToList(), cancellationToken)));

            var patients = new Dictionary<ShardResourceKey, HashSet<string>>();
            foreach (PatientReferenceEntry reference in references.SelectMany(r => r))
            {
                if (!patients.TryGetValue(reference.Key, out HashSet<string> ids))
                {
                    ids = new HashSet<string>(StringComparer.Ordinal);
                    patients[reference.Key] = ids;
                }

                ids.Add(reference.PatientId);
            }

            return patients;
        }

        /// <summary>
        /// Writes the pointers of a batch, one call per patient shard, so a large fan-out (a Group with many members) costs one call per shard.
        /// </summary>
        private async Task PutPointersAsync(Dictionary<ShardResourceKey, HashSet<string>> newPatients, Dictionary<ShardResourceKey, short> buckets, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            List<IGrouping<short, CompartmentPointerEntry>> groups = ToPointers(newPatients.Select(p => (p.Key, (IEnumerable<string>)p.Value)), buckets)
                .GroupBy(p => map.GetShardId(GetPatientBucket(p.PatientId)))
                .ToList();

            await Task.WhenAll(groups.Select(g => GetStore(g.Key, buckets).PutCompartmentPointersAsync(g.ToList(), cancellationToken)));
        }

        /// <summary>
        /// Deletes the pointers of patients that the current versions of the imported resources no longer reference.
        /// </summary>
        private async Task CleanUpPointersAsync(
            HashSet<short> succeededShards,
            Dictionary<ShardResourceKey, HashSet<string>> oldPatients,
            Dictionary<ShardResourceKey, HashSet<string>> newPatients,
            Dictionary<ShardResourceKey, short> buckets,
            ShardMapSnapshot map,
            CancellationToken cancellationToken)
        {
            try
            {
                List<ShardResourceKey> keys = newPatients.Keys.Where(k => succeededShards.Contains(GetHomeShardId(k, buckets, map))).ToList();
                if (keys.Count == 0)
                {
                    return;
                }

                Dictionary<ShardResourceKey, HashSet<string>> current = await ReadPatientReferencesAsync(keys, buckets, map, cancellationToken);
                IEnumerable<(ShardResourceKey, IEnumerable<string>)> stale = keys.Select(k =>
                {
                    IEnumerable<string> candidates = newPatients[k].Concat(oldPatients.TryGetValue(k, out HashSet<string> old) ? old : Enumerable.Empty<string>());
                    HashSet<string> kept = current.TryGetValue(k, out HashSet<string> ids) ? ids : new HashSet<string>(StringComparer.Ordinal);
                    return (k, candidates.Where(p => !kept.Contains(p)));
                });

                List<IGrouping<short, CompartmentPointerEntry>> groups = ToPointers(stale, buckets)
                    .GroupBy(p => map.GetShardId(GetPatientBucket(p.PatientId)))
                    .ToList();

                await Task.WhenAll(groups.Select(g => GetStore(g.Key, buckets).DeleteCompartmentPointersAsync(g.ToList(), cancellationToken)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A stale pointer only costs a wasted lookup: compartment search re-checks the resource on its home shard.
                _logger.LogWarning(ex, "Failed to delete stale compartment pointers after an import batch.");
            }
        }

        private IEnumerable<CompartmentPointerEntry> ToPointers(IEnumerable<(ShardResourceKey Key, IEnumerable<string> Patients)> patients, Dictionary<ShardResourceKey, short> buckets)
            => patients.SelectMany(p => p.Patients
                .Distinct(StringComparer.Ordinal)
                .Where(patientId => GetPatientBucket(patientId) != buckets[p.Key])
                .Select(patientId => new CompartmentPointerEntry(patientId, p.Key.ResourceType, p.Key.ResourceId, buckets[p.Key])));

        /// <summary>
        /// Copies the imported replicated resources to the other shards. Never throws: failed copies are queued for repair.
        /// </summary>
        private async Task ReplicateAsync(List<(short ShardId, ShardImportResult Result)> succeeded, Dictionary<ShardResourceKey, short> buckets, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            var latest = new List<(short HomeShardId, ResourceWrapper Wrapper)>();
            foreach ((short shardId, ShardImportResult result) in succeeded)
            {
                latest.AddRange(result.Loaded
                    .Select(r => r.ResourceWrapper)
                    .Where(w => IsCopiedToShards(w.ResourceTypeName))
                    .GroupBy(ToShardKey)
                    .Select(g => (shardId, g.OrderByDescending(w => ParseVersion(w.Version)).First())));
            }

            if (latest.Count == 0)
            {
                return;
            }

            var stopwatch = Stopwatch.StartNew();
            var copies = new List<(short HomeShardId, ResourceWrapper Wrapper)>();
            var stale = new List<(short HomeShardId, ShardResourceKey Key)>();
            foreach (IGrouping<short, (short HomeShardId, ResourceWrapper Wrapper)> home in latest.GroupBy(l => l.HomeShardId))
            {
                // An imported version that isn't current (an older history version) is left to the replica repair, which copies the current one.
                Dictionary<ShardResourceKey, string> currentVersions;
                try
                {
                    IReadOnlyList<ResourceWrapper> current = await GetStore(home.Key, buckets).GetAsync(home.Select(h => new ResourceKey(h.Wrapper.ResourceTypeName, h.Wrapper.ResourceId)).ToList(), cancellationToken);
                    currentVersions = current.ToDictionary(ToShardKey, w => w.Version);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Failed to read the current versions of imported replicated resources on shard {ShardId}.", home.Key);
                    currentVersions = new Dictionary<ShardResourceKey, string>();
                }

                foreach ((short homeShardId, ResourceWrapper wrapper) in home)
                {
                    if (currentVersions.TryGetValue(ToShardKey(wrapper), out string version) && string.Equals(version, wrapper.Version, StringComparison.Ordinal))
                    {
                        copies.Add((homeShardId, wrapper));
                    }
                    else
                    {
                        stale.Add((homeShardId, ToShardKey(wrapper)));
                    }
                }
            }

            await Task.WhenAll(map.ShardIds.Select(async shardId =>
            {
                List<ResourceWrapper> shardCopies = copies.Where(c => c.HomeShardId != shardId).Select(c => c.Wrapper).ToList();
                List<ShardResourceKey> repairs = stale.Where(s => s.HomeShardId != shardId).Select(s => s.Key).ToList();
                if (shardCopies.Count > 0)
                {
                    try
                    {
                        await GetStore(shardId, buckets).MergeReplicaAsync(shardCopies, cancellationToken);
                        _metrics.ReplicaWritten(shardId, shardCopies.Count);
                    }
                    catch (Exception ex)
                    {
                        _metrics.ReplicaFailed(shardId, shardCopies.Count);
                        _logger.LogWarning(ex, "Failed to write {Count} imported replica copies to shard {ShardId}; queueing them for repair.", shardCopies.Count, shardId);
                        repairs.AddRange(shardCopies.Select(ToShardKey));
                    }
                }

                await EnqueueRepairsAsync(shardId, repairs);
            }));

            _metrics.RecordReplicaLatency(stopwatch.Elapsed.TotalMilliseconds);
        }

        private async Task EnqueueRepairsAsync(short shardId, List<ShardResourceKey> keys)
        {
            foreach (ShardResourceKey key in keys)
            {
                try
                {
                    // The import has committed on the home shard, so the repair is queued even if the job was canceled.
                    await _catalogStore.EnqueueReplicaRepairAsync(_model.GetResourceTypeId(key.ResourceType), key.ResourceId, shardId, "Imported", CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to queue a replica repair of {ResourceType}/{ResourceId} on shard {ShardId}.", key.ResourceType, key.ResourceId, shardId);
                }
            }
        }

        private bool IsCopiedToShards(string resourceType) => ShardedFhirDataStore.IsCatalogHomed(resourceType) || _placement.IsReplicated(resourceType);

        private short GetPatientBucket(string patientId) => ShardPlacementHash.GetPatientBucket(patientId, _placement.BucketCount);

        private static short GetHomeShardId(ShardResourceKey key, Dictionary<ShardResourceKey, short> buckets, ShardMapSnapshot map)
            => ShardedFhirDataStore.IsCatalogHomed(key.ResourceType) ? ShardStoreProvider.CatalogShardId : map.GetShardId(buckets[key]);

        private IShardStore GetStore(short shardId, Dictionary<ShardResourceKey, short> buckets)
        {
            IShardStore store = shardId == ShardStoreProvider.CatalogShardId ? _stores.Catalog : _stores.GetShard(shardId);
            store.BucketIdProvider = wrapper => buckets.TryGetValue(ToShardKey(wrapper), out short bucket) ? bucket : null;
            return store;
        }

        private readonly record struct BatchResult(long LoadedCount, long ProcessedBytes, long? DatabaseMilliseconds);
    }
}
