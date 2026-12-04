// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// An <see cref="IFhirDataStore"/> that routes each resource to its home shard (ADR 2611 sections 1 to 4).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>The home bucket is computed for Patient and hashed types, and read from the locator row for located types. A new
    /// located resource is placed on its first write, and a concurrent first write of the same resource adopts the winning locator.</item>
    /// <item>Compartment pointers to secondary patients in other buckets are written before the resource and removed after it.</item>
    /// <item>Replicated types and SearchParameter resources are copied to every other shard after the home write commits. A failed
    /// copy never fails the client write: it is queued in the catalog for <see cref="ReplicaRepairWorker"/>.</item>
    /// <item>SearchParameter resources live in the catalog database, which owns search parameter status.</item>
    /// </list>
    /// </remarks>
    internal sealed class ShardedFhirDataStore : IFhirDataStore
    {
        private readonly IShardStoreProvider _stores;
        private readonly IShardMap _shardMap;
        private readonly ResourcePlacementPolicy _placement;
        private readonly IShardCatalogStore _catalogStore;
        private readonly ISqlServerFhirModel _model;
        private readonly ShardReadiness _readiness;
        private readonly IBundleOrchestrator _bundleOrchestrator;
        private readonly RequestContextAccessor<IFhirRequestContext> _requestContextAccessor;
        private readonly ISqlRetryService _catalogRetryService;
        private readonly ShardingMetrics _metrics;
        private readonly ICrossShardTransactionFactory _transactionFactory;
        private readonly ICrossShardTransactionContext _transactionContext;
        private readonly ShardingResponseHeaders _responseHeaders;
        private readonly ShardingConfiguration _configuration;
        private readonly ILogger<ShardedFhirDataStore> _logger;
        private readonly ConcurrentDictionary<ShardResourceKey, short> _homeBuckets = new();

        public ShardedFhirDataStore(
            IShardStoreProvider stores,
            IShardMap shardMap,
            ResourcePlacementPolicy placement,
            IShardCatalogStore catalogStore,
            ISqlServerFhirModel model,
            ShardReadiness readiness,
            IBundleOrchestrator bundleOrchestrator,
            RequestContextAccessor<IFhirRequestContext> requestContextAccessor,
            ISqlRetryService catalogRetryService,
            ShardingMetrics metrics,
            ICrossShardTransactionFactory transactionFactory,
            ICrossShardTransactionContext transactionContext,
            ShardingResponseHeaders responseHeaders,
            IOptions<ShardingConfiguration> configuration,
            ILogger<ShardedFhirDataStore> logger)
        {
            _stores = EnsureArg.IsNotNull(stores, nameof(stores));
            _shardMap = EnsureArg.IsNotNull(shardMap, nameof(shardMap));
            _placement = EnsureArg.IsNotNull(placement, nameof(placement));
            _catalogStore = EnsureArg.IsNotNull(catalogStore, nameof(catalogStore));
            _model = EnsureArg.IsNotNull(model, nameof(model));
            _readiness = EnsureArg.IsNotNull(readiness, nameof(readiness));
            _bundleOrchestrator = EnsureArg.IsNotNull(bundleOrchestrator, nameof(bundleOrchestrator));
            _requestContextAccessor = EnsureArg.IsNotNull(requestContextAccessor, nameof(requestContextAccessor));
            _catalogRetryService = EnsureArg.IsNotNull(catalogRetryService, nameof(catalogRetryService));
            _metrics = EnsureArg.IsNotNull(metrics, nameof(metrics));
            _transactionFactory = EnsureArg.IsNotNull(transactionFactory, nameof(transactionFactory));
            _transactionContext = EnsureArg.IsNotNull(transactionContext, nameof(transactionContext));
            _responseHeaders = EnsureArg.IsNotNull(responseHeaders, nameof(responseHeaders));
            _configuration = EnsureArg.IsNotNull(configuration?.Value, nameof(configuration));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        /// <summary>
        /// Determines whether a resource type is stored in the catalog database and copied to every shard.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <returns><c>true</c> for SearchParameter.</returns>
        internal static bool IsCatalogHomed(string resourceType) => string.Equals(resourceType, KnownResourceTypes.SearchParameter, StringComparison.Ordinal);

        public async Task TryLogEvent(string process, string status, string text, DateTime? startDate, CancellationToken cancellationToken)
        {
            await _catalogRetryService.TryLogEvent(process, status, text, startDate, cancellationToken);
        }

        public async Task<MergeOutcome> MergeAsync(IReadOnlyList<ResourceWrapperOperation> resources, CancellationToken cancellationToken)
        {
            return await MergeAsync(resources, MergeOptions.Default, cancellationToken);
        }

        public async Task<MergeOutcome> MergeAsync(IReadOnlyList<ResourceWrapperOperation> resources, MergeOptions mergeOptions, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resources, nameof(resources));
            EnsureArg.IsNotNull(mergeOptions, nameof(mergeOptions));

            if (resources.Count == 0)
            {
                return new MergeOutcome(MergeOutcomeFinalState.Completed, new Dictionary<DataStoreOperationIdentifier, DataStoreOperationOutcome>());
            }

            await _readiness.EnsureReadyAsync(cancellationToken);
            ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);

            // Locators of new resources are reserved before the merge, outside its transaction (they usually live on another
            // shard than the resource). Every path that fails to write a resource releases the locators it reserved.
            List<WriteRoute> routes = await RouteWritesAsync(resources, map, cancellationToken);

            ICrossShardTransaction current = mergeOptions.EnlistInTransaction ? _transactionContext.Current : null;
            if (current != null)
            {
                current.OnRolledBack(_ => ReleaseFailedPlacementsAsync(routes, map));
                await PreparePointersAsync(routes, map, cancellationToken);
                return await MergeInCurrentTransactionAsync(current, routes, routes.GroupBy(r => r.ShardId).ToList(), mergeOptions, map, cancellationToken);
            }

            bool released = false;
            try
            {
                await PreparePointersAsync(routes, map, cancellationToken);

                // Both merge paths release their own failed placements. Only a cross-shard transaction knows whether a failed
                // commit is in doubt, and a merge without one must keep the placements of the resources it did write.
                released = true;
                List<IGrouping<short, WriteRoute>> groups = routes.GroupBy(r => r.ShardId).ToList();
                if ((mergeOptions.EnlistInTransaction || mergeOptions.IsBundleTransaction) && groups.Count > 1)
                {
                    return await MergeInOwnTransactionAsync(routes, groups, mergeOptions, map, cancellationToken);
                }

                return await MergeWithoutCrossShardTransactionAsync(resources, routes, groups, mergeOptions, map, cancellationToken);
            }
            catch (Exception) when (!released)
            {
                await ReleaseFailedPlacementsAsync(routes, map);
                throw;
            }
        }

        /// <summary>
        /// Writes resources without a cross-shard transaction: each shard's group commits on its own. A transaction bundle takes
        /// this path only when all its resources live in one database.
        /// </summary>
        private async Task<MergeOutcome> MergeWithoutCrossShardTransactionAsync(
            IReadOnlyList<ResourceWrapperOperation> resources,
            List<WriteRoute> routes,
            List<IGrouping<short, WriteRoute>> groups,
            MergeOptions mergeOptions,
            ShardMapSnapshot map,
            CancellationToken cancellationToken)
        {
            var outcomes = new List<MergeOutcome>(groups.Count);
            Exception failure = null;
            if (groups.Count == 1)
            {
                try
                {
                    outcomes.Add(await GetStore(groups[0].Key).MergeAsync(resources, mergeOptions, cancellationToken));
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }
            else
            {
                Task<MergeOutcome>[] tasks = groups
                    .Select(g => GetStore(g.Key).MergeAsync(g.Select(r => r.Operation).ToList(), mergeOptions, cancellationToken))
                    .ToArray();

                try
                {
                    await Task.WhenAll(tasks);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                // Shards that committed still need their pointers cleaned up and their replicas written.
                outcomes.AddRange(tasks.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result));
                failure = tasks.FirstOrDefault(t => t.IsFaulted)?.Exception?.InnerException ?? failure;
            }

            MergeOutcome outcome = Combine(outcomes);

            if (failure == null && mergeOptions.IsBundleTransaction)
            {
                // A parallel transaction bundle whose resources all live in one database commits in that database's own transaction.
                bool committed = outcome.State != MergeOutcomeFinalState.CompletedWithFailures;
                _metrics.TransactionCompleted(1, committed);
                _responseHeaders.SetTransaction(retries: 0, shards: 1);
            }

            await CompleteCommittedWritesAsync(routes, outcome, map, cancellationToken);

            if (failure != null || outcome.State == MergeOutcomeFinalState.CompletedWithFailures)
            {
                // A transaction bundle that failed wrote none of its resources; otherwise only the failed writes (including
                // those of shards that threw) are released. Either way, a placement is released only if its resource doesn't exist.
                bool allFailed = mergeOptions.IsBundleTransaction;
                await ReleaseFailedPlacementsAsync(routes.Where(r => allFailed || !TryGetSuccess(outcome, r.Operation, out _)), map);
            }

            if (failure != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }

            return outcome;
        }

        /// <summary>
        /// Writes inside the request's open cross-shard transaction (a sequential transaction bundle). Shard and catalog writes
        /// enlist in it, so they commit or roll back together. Work that must only see committed data (pointer cleanup and
        /// replica copies) runs after the commit.
        /// </summary>
        private async Task<MergeOutcome> MergeInCurrentTransactionAsync(
            ICrossShardTransaction transaction,
            List<WriteRoute> routes,
            List<IGrouping<short, WriteRoute>> groups,
            MergeOptions mergeOptions,
            ShardMapSnapshot map,
            CancellationToken cancellationToken)
        {
            var outcomes = new List<MergeOutcome>(groups.Count);
            try
            {
                foreach (IGrouping<short, WriteRoute> group in groups)
                {
                    IReadOnlyList<ResourceWrapperOperation> operations = group.Select(r => r.Operation).ToList();
                    outcomes.Add(await GetStore(group.Key).MergeInTransactionAsync(operations, mergeOptions, transaction, cancellationToken));
                }
            }
            catch (Exception ex) when (transaction.TimedOut && ex is not RequestTimeoutException)
            {
                throw ElasticCrossShardTransaction.CreateTimeoutException(ex);
            }
            catch (Exception ex) when (IsDistributedTransactionCancelled(ex))
            {
                throw CreateCancelledTransactionConflict(ex);
            }

            MergeOutcome outcome = Combine(outcomes);
            transaction.OnCommitted(ct => CompleteCommittedWritesAsync(routes, outcome, map, ct));

            return outcome;
        }

        /// <summary>
        /// Writes resources that live in more than one database atomically, in a cross-shard transaction that this call owns
        /// (a parallel transaction bundle). A conflict or transient failure retries the whole transaction.
        /// </summary>
        private async Task<MergeOutcome> MergeInOwnTransactionAsync(
            List<WriteRoute> routes,
            List<IGrouping<short, WriteRoute>> groups,
            MergeOptions mergeOptions,
            ShardMapSnapshot map,
            CancellationToken cancellationToken)
        {
            bool outcomeUnknown = false;
            try
            {
                if (_configuration.CrossShardTransactionMode == CrossShardTransactionMode.Disabled)
                {
                    throw new BadRequestException("A transaction can't write resources that are stored in different shards on this server.");
                }

                for (int attempt = 0; ; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool committed = false;
                    using ICrossShardTransaction transaction = _transactionFactory.Begin();
                    try
                    {
                        // Enlist in a fixed order, then write the shards in parallel. Each shard's merge uses only its own connection.
                        foreach (IGrouping<short, WriteRoute> group in groups.OrderBy(g => g.Key))
                        {
                            await transaction.GetConnectionAsync(group.Key, cancellationToken);
                        }

                        MergeOutcome[] results = await Task.WhenAll(groups.Select(g =>
                            GetStore(g.Key).MergeInTransactionAsync(g.Select(r => r.Operation).ToList(), mergeOptions, transaction, cancellationToken)));

                        MergeOutcome outcome = Combine(results.ToList());
                        if (outcome.State == MergeOutcomeFinalState.CompletedWithFailures)
                        {
                            transaction.Rollback();
                            await transaction.RunRolledBackActionsAsync(CancellationToken.None);
                            _metrics.TransactionCompleted(groups.Count, committed: false);
                            _responseHeaders.SetTransaction(attempt, groups.Count);
                            await ReleaseFailedPlacementsAsync(routes, map);
                            return outcome;
                        }

                        await transaction.CommitAsync(cancellationToken);
                        committed = true;
                        _metrics.TransactionCompleted(groups.Count, committed: true);
                        _responseHeaders.SetTransaction(attempt, groups.Count);

                        await Task.WhenAll(
                            transaction.RunCommittedActionsAsync(CancellationToken.None),
                            CompleteCommittedWritesAsync(routes, outcome, map, CancellationToken.None));
                        return outcome;
                    }
                    catch (Exception ex) when (!committed && !transaction.TimedOut && attempt < _configuration.MaxCrossShardTransactionRetries && IsRetriableTransactionFailure(ex) && !cancellationToken.IsCancellationRequested)
                    {
                        transaction.Rollback();
                        await transaction.RunRolledBackActionsAsync(CancellationToken.None);
                        _metrics.TransactionRetried();
                        _logger.LogWarning(ex, "Cross-shard transaction over {Shards} shards failed on attempt {Attempt}; retrying it.", groups.Count, attempt + 1);
                    }
                    catch (Exception ex) when (!committed)
                    {
                        transaction.Rollback();
                        await transaction.RunRolledBackActionsAsync(CancellationToken.None);
                        _metrics.TransactionCompleted(groups.Count, committed: false);
                        _responseHeaders.SetTransaction(attempt, groups.Count);
                        outcomeUnknown = transaction.OutcomeUnknown;
                        if (transaction.TimedOut && ex is not RequestTimeoutException)
                        {
                            throw ElasticCrossShardTransaction.CreateTimeoutException(ex);
                        }

                        if (!outcomeUnknown && IsDistributedTransactionCancelled(ex))
                        {
                            throw CreateCancelledTransactionConflict(ex);
                        }

                        throw;
                    }
                }
            }
            catch (Exception) when (!outcomeUnknown)
            {
                // An in-doubt commit may still apply, so its placements are kept. An unused locator is harmless: the next write
                // of the resource reuses it or, if the resource now places elsewhere, replaces it.
                await ReleaseFailedPlacementsAsync(routes, map);
                throw;
            }
        }

        private static bool IsRetriableTransactionFailure(Exception ex)
        {
            Exception inner = ex is AggregateException aggregate ? aggregate.InnerException : ex;

            // An in-doubt commit may have applied, so it is never retried. A failed promotion or an unknown outcome
            // (TransactionFailedException) isn't retried either.
            if (inner is System.Transactions.TransactionInDoubtException or Microsoft.Health.Abstractions.Exceptions.TransactionFailedException)
            {
                return false;
            }

            return inner is ResourceConflictException or System.Transactions.TransactionException || inner.IsRetriable() || IsDistributedTransactionCancelled(inner);
        }

        /// <summary>
        /// Whether a failure is SQL error 1206: the distributed transaction was cancelled, for example because another
        /// participant failed, so none of its work committed. A timed-out transaction also reports it; callers check
        /// <see cref="ICrossShardTransaction.TimedOut"/> first.
        /// </summary>
        internal static bool IsDistributedTransactionCancelled(Exception ex)
        {
            for (Exception current = ex; current != null; current = current.InnerException)
            {
                // A commit whose outcome is unknown may have applied; it is never reported as a rolled-back conflict.
                if (current is System.Transactions.TransactionInDoubtException or Microsoft.Health.Abstractions.Exceptions.TransactionFailedException)
                {
                    return false;
                }

                if (current is AggregateException aggregate)
                {
                    return aggregate.InnerExceptions.Any(IsDistributedTransactionCancelled);
                }

                if (current is Microsoft.Data.SqlClient.SqlException sqlException
                    && (sqlException.Number == FhirSqlErrorCodes.DistributedTransactionCancelled
                        || sqlException.Errors.Cast<Microsoft.Data.SqlClient.SqlError>().Any(e => e.Number == FhirSqlErrorCodes.DistributedTransactionCancelled)))
                {
                    return true;
                }
            }

            return false;
        }

        private ResourceConflictException CreateCancelledTransactionConflict(Exception ex)
        {
            // Nothing the transaction wrote committed, so the client can retry the whole bundle, as for a deadlock (1205).
            _logger.LogWarning(ex, "Conflict: the cross-shard transaction was cancelled (SQL error {SqlErrorNumber}).", FhirSqlErrorCodes.DistributedTransactionCancelled);
            return new ResourceConflictException(Resources.ResourceConcurrentUpdateConflict);
        }

        public async Task<UpsertOutcome> UpsertAsync(ResourceWrapperOperation resource, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resource, nameof(resource));

            bool isBundleParallelOperation = resource.BundleResourceContext?.IsParallelBundle == true;
            bool isBundleTransaction = resource.BundleResourceContext?.IsTransactionalBundle == true;

            SqlServerFhirDataStore.SetAndClearPendingSearchParameterStatus(_requestContextAccessor, resource, _logger);

            if (isBundleParallelOperation)
            {
                IBundleOrchestratorOperation bundleOperation = _bundleOrchestrator.GetOperation(resource.BundleResourceContext.BundleOperationId);
                return await bundleOperation.AppendResourceAsync(resource, this, cancellationToken).ConfigureAwait(false);
            }

            var mergeOptions = new MergeOptions(enlistTransaction: isBundleTransaction, isBundleTransaction: isBundleTransaction);
            MergeOutcome mergeOutcome = await MergeAsync(new[] { resource }, mergeOptions, cancellationToken);
            DataStoreOperationOutcome outcome = mergeOutcome.Results.First().Value;

            if (outcome.IsOperationSuccessful)
            {
                return outcome.UpsertOutcome;
            }

            throw outcome.Exception;
        }

        public async Task<IReadOnlyList<ResourceWrapper>> GetAsync(IReadOnlyList<ResourceKey> keys, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(keys, nameof(keys));
            if (keys.Count == 0)
            {
                return Array.Empty<ResourceWrapper>();
            }

            await _readiness.EnsureReadyAsync(cancellationToken);
            ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);

            IReadOnlyDictionary<ShardResourceKey, short> shards = await ResolveHomeShardsAsync(keys.Select(ToShardKey), map, cancellationToken);

            List<IGrouping<short, ResourceKey>> groups = keys
                .Where(k => shards.ContainsKey(ToShardKey(k)))
                .GroupBy(k => shards[ToShardKey(k)])
                .ToList();

            if (groups.Count == 1)
            {
                return await GetStore(groups[0].Key).GetAsync(groups[0].ToList(), cancellationToken);
            }

            IReadOnlyList<ResourceWrapper>[] results = await Task.WhenAll(groups.Select(g => GetStore(g.Key).GetAsync(g.ToList(), cancellationToken)));
            return results.SelectMany(r => r).ToList();
        }

        public async Task<ResourceWrapper> GetAsync(ResourceKey key, CancellationToken cancellationToken)
        {
            IReadOnlyList<ResourceWrapper> results = await GetAsync(new[] { key }, cancellationToken);
            return results.Count == 0 ? null : results[0];
        }

        public async Task HardDeleteAsync(ResourceKey key, bool keepCurrentVersion, bool allowPartialSuccess, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(key, nameof(key));

            await _readiness.EnsureReadyAsync(cancellationToken);
            ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);

            ShardResourceKey shardKey = ToShardKey(key);
            IReadOnlyDictionary<ShardResourceKey, short> shards = await ResolveHomeShardsAsync(new[] { shardKey }, map, cancellationToken);
            if (!shards.TryGetValue(shardKey, out short homeShardId))
            {
                // A located resource without a locator was never written.
                return;
            }

            IShardStore home = GetStore(homeShardId);
            short bucket = _homeBuckets[shardKey];

            if (IsCopiedToShards(key.ResourceType))
            {
                await home.HardDeleteAsync(key, keepCurrentVersion, allowPartialSuccess, cancellationToken);
                await ForEachReplicaShardAsync(
                    map,
                    homeShardId,
                    new[] { shardKey },
                    store => store.HardDeleteAsync(key, keepCurrentVersion, allowPartialSuccess, cancellationToken),
                    cancellationToken);
                return;
            }

            bool cleanUp = !keepCurrentVersion;
            IReadOnlyList<PatientReferenceEntry> references = cleanUp && _placement.HasCompartmentPointers(key.ResourceType)
                ? await home.GetPatientReferencesAsync(new[] { shardKey }, cancellationToken)
                : Array.Empty<PatientReferenceEntry>();

            await home.HardDeleteAsync(key, keepCurrentVersion, allowPartialSuccess, cancellationToken);

            if (!cleanUp)
            {
                return;
            }

            await DeletePointersAsync(
                references.Select(r => r.PatientId).Distinct(StringComparer.Ordinal).Select(p => new CompartmentPointerEntry(p, key.ResourceType, key.Id, bucket)),
                map,
                cancellationToken);

            if (_placement.IsLocated(key.ResourceType))
            {
                short locatorShardId = map.GetShardId(_placement.GetLocatorBucket(key.ResourceType, key.Id));
                await GetStore(locatorShardId).DeleteResourceLocatorsAsync(new[] { shardKey }, cancellationToken);
            }

            _homeBuckets.TryRemove(shardKey, out _);
        }

        public async Task<IReadOnlyList<string>> BulkUpdateSearchParameterIndicesAsync(IReadOnlyCollection<ResourceWrapper> resources, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(resources, nameof(resources));
            if (resources.Count == 0)
            {
                return Array.Empty<string>();
            }

            await _readiness.EnsureReadyAsync(cancellationToken);
            ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);

            var warnings = new List<string>();

            // Each copy of a replicated resource has its own surrogate id, so the copies are updated one database at a time.
            List<ResourceWrapper> copied = resources.Where(r => IsCopiedToShards(r.ResourceTypeName)).ToList();
            if (copied.Count > 0)
            {
                var databases = new List<short>(map.ShardIds);
                if (copied.Any(r => IsCatalogHomed(r.ResourceTypeName)))
                {
                    databases.Add(ShardStoreProvider.CatalogShardId);
                }

                foreach (short shardId in databases)
                {
                    List<ResourceWrapper> local = copied
                        .Where(r => shardId != ShardStoreProvider.CatalogShardId || IsCatalogHomed(r.ResourceTypeName))
                        .ToList();
                    warnings.AddRange(await UpdateCopiesAsync(GetStore(shardId), local, cancellationToken));
                }
            }

            List<ResourceWrapper> homed = resources.Where(r => !IsCopiedToShards(r.ResourceTypeName)).ToList();
            if (homed.Count > 0)
            {
                IReadOnlyDictionary<ShardResourceKey, short> shards = await ResolveHomeShardsAsync(homed.Select(ToShardKey), map, cancellationToken);
                foreach (IGrouping<short, ResourceWrapper> group in homed.Where(r => shards.ContainsKey(ToShardKey(r))).GroupBy(r => shards[ToShardKey(r)]))
                {
                    warnings.AddRange(await GetStore(group.Key).BulkUpdateSearchParameterIndicesAsync(group.ToList(), cancellationToken));
                }
            }

            return warnings;
        }

        public async Task<ResourceWrapper> UpdateSearchParameterIndicesAsync(ResourceWrapper resourceWrapper, CancellationToken cancellationToken)
        {
            await BulkUpdateSearchParameterIndicesAsync(new[] { resourceWrapper }, cancellationToken);
            return resourceWrapper;
        }

        public Task<int?> GetProvisionedDataStoreCapacityAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<int?>(null);
        }

        private static ShardResourceKey ToShardKey(ResourceKey key) => new(key.ResourceType, key.Id);

        private static ShardResourceKey ToShardKey(ResourceWrapper wrapper) => new(wrapper.ResourceTypeName, wrapper.ResourceId);

        private static MergeOutcome Combine(List<MergeOutcome> outcomes)
        {
            if (outcomes.Count == 1)
            {
                return outcomes[0];
            }

            var results = new Dictionary<DataStoreOperationIdentifier, DataStoreOperationOutcome>();
            foreach (KeyValuePair<DataStoreOperationIdentifier, DataStoreOperationOutcome> result in outcomes.SelectMany(o => o.Results))
            {
                results[result.Key] = result.Value;
            }

            MergeOutcomeFinalState state = outcomes.Any(o => o.State == MergeOutcomeFinalState.CompletedWithFailures)
                ? MergeOutcomeFinalState.CompletedWithFailures
                : outcomes.Count > 0 && outcomes.All(o => o.State == MergeOutcomeFinalState.Unchanged) ? MergeOutcomeFinalState.Unchanged : MergeOutcomeFinalState.Completed;

            return new MergeOutcome(state, results);
        }

        private static bool TryGetSuccess(MergeOutcome outcome, ResourceWrapperOperation operation, out DataStoreOperationOutcome result)
            => outcome.Results.TryGetValue(operation.GetIdentifier(), out result) && result.IsOperationSuccessful;

        private static ResourceWrapper WithSurrogateId(ResourceWrapper source, long resourceSurrogateId)
        {
            var wrapper = new ResourceWrapper(
                source.ResourceId,
                source.Version,
                source.ResourceTypeName,
                source.RawResource,
                source.Request,
                source.LastModified,
                source.IsDeleted,
                source.SearchIndices,
                source.CompartmentIndices,
                source.LastModifiedClaims,
                source.SearchParameterHash,
                resourceSurrogateId);

            if (source.VectorSearchIndicesUpdated)
            {
                wrapper.UpdateVectorSearchIndices(source.VectorSearchIndices);
            }

            return wrapper;
        }

        internal bool IsCopiedToShards(string resourceType) => IsCatalogHomed(resourceType) || _placement.IsReplicated(resourceType);

        private short GetPatientBucket(string patientId) => ShardPlacementHash.GetPatientBucket(patientId, _placement.BucketCount);

        private IShardStore GetStore(short shardId)
        {
            IShardStore store = shardId == ShardStoreProvider.CatalogShardId ? _stores.Catalog : _stores.GetShard(shardId);
            store.BucketIdProvider = GetBucketId;
            return store;
        }

        private short? GetBucketId(ResourceWrapper wrapper)
        {
            ShardResourceKey key = ToShardKey(wrapper);
            if (_homeBuckets.TryGetValue(key, out short bucket))
            {
                return bucket;
            }

            return _placement.TryGetComputedBucket(key.ResourceType, key.ResourceId, out bucket) ? bucket : null;
        }

        /// <summary>
        /// Resolves the home bucket of resources that are already placed. Located resources without a locator are omitted.
        /// </summary>
        internal async Task<IReadOnlyDictionary<ShardResourceKey, short>> ResolveHomeShardsAsync(IEnumerable<ShardResourceKey> keys, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            var shards = new Dictionary<ShardResourceKey, short>();
            var located = new List<ShardResourceKey>();

            foreach (ShardResourceKey key in keys.Distinct())
            {
                if (TryGetKnownBucket(key, out short bucket))
                {
                    shards[key] = IsCatalogHomed(key.ResourceType) ? ShardStoreProvider.CatalogShardId : map.GetShardId(bucket);
                }
                else
                {
                    located.Add(key);
                }
            }

            foreach ((ShardResourceKey key, short bucket) in await ReadLocatorsAsync(located, map, cancellationToken))
            {
                shards[key] = map.GetShardId(bucket);
            }

            return shards;
        }

        private bool TryGetKnownBucket(ShardResourceKey key, out short bucket)
        {
            if (_homeBuckets.TryGetValue(key, out bucket))
            {
                return true;
            }

            if (IsCatalogHomed(key.ResourceType))
            {
                bucket = _placement.GetLocatorBucket(key.ResourceType, key.ResourceId);
            }
            else if (!_placement.TryGetComputedBucket(key.ResourceType, key.ResourceId, out bucket))
            {
                return false;
            }

            _homeBuckets[key] = bucket;
            return true;
        }

        private async Task<IReadOnlyDictionary<ShardResourceKey, short>> ReadLocatorsAsync(List<ShardResourceKey> keys, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            var buckets = new Dictionary<ShardResourceKey, short>();
            if (keys.Count == 0)
            {
                return buckets;
            }

            List<IGrouping<short, ShardResourceKey>> groups = keys.GroupBy(k => map.GetShardId(_placement.GetLocatorBucket(k.ResourceType, k.ResourceId))).ToList();
            IReadOnlyList<ResourceLocatorEntry>[] found = await Task.WhenAll(groups.Select(g => GetStore(g.Key).GetResourceLocatorsAsync(g.ToList(), cancellationToken)));

            foreach (ResourceLocatorEntry locator in found.SelectMany(f => f))
            {
                var key = new ShardResourceKey(locator.ResourceType, locator.ResourceId);
                buckets[key] = locator.Bucket;
                _homeBuckets[key] = locator.Bucket;
            }

            return buckets;
        }

        private async Task<List<WriteRoute>> RouteWritesAsync(IReadOnlyList<ResourceWrapperOperation> resources, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            var routes = resources.Select(op => new WriteRoute(op, ToShardKey(op.Wrapper))).ToList();

            List<WriteRoute> unresolved = routes.Where(r => !TryGetKnownBucket(r.Key, out _)).ToList();

            // Placement is fixed on first write, so a key with a locator keeps it; the placement only matters to keys without one.
            // Computing it up front lets one round trip per locator shard both read the existing locators and reserve the new ones.
            var placements = new Dictionary<ShardResourceKey, short>();
            var lookups = new HashSet<ShardResourceKey>();
            foreach (WriteRoute route in unresolved)
            {
                ResourceWrapper wrapper = route.Operation.Wrapper;
                route.Bucket = _placement.Place(route.Key.ResourceType, route.Key.ResourceId, wrapper.SearchIndices ?? Array.Empty<Core.Features.Search.SearchIndexEntry>()).Bucket;
                if (wrapper.IsDeleted)
                {
                    lookups.Add(route.Key);
                }
                else
                {
                    placements.TryAdd(route.Key, route.Bucket);
                }
            }

            (IReadOnlyDictionary<ShardResourceKey, short> found, IReadOnlyDictionary<ShardResourceKey, short> effective) = await ReserveLocatorsAsync(lookups, placements, map, cancellationToken);

            var placed = placements.Where(p => !found.ContainsKey(p.Key)).ToDictionary(p => p.Key, p => p.Value);
            foreach (WriteRoute route in unresolved.Where(r => r.Operation.Wrapper.IsDeleted && !found.ContainsKey(r.Key)))
            {
                // Deleting a resource that was never written creates no locator.
                route.Unplaced = true;
            }

            IReadOnlyDictionary<ShardResourceKey, short> replaced = await ReplaceStaleLocatorsAsync(routes, placed, map, cancellationToken);

            foreach (WriteRoute route in routes)
            {
                if (route.Unplaced)
                {
                    route.ShardId = map.GetShardId(route.Bucket);
                    continue;
                }

                if (placed.TryGetValue(route.Key, out short placedBucket))
                {
                    route.Bucket = effective.TryGetValue(route.Key, out short winner) ? winner : placedBucket;
                    route.FirstWrite = route.Bucket == placedBucket;
                    _homeBuckets[route.Key] = route.Bucket;
                }
                else
                {
                    route.Bucket = _homeBuckets[route.Key];
                    route.FirstWrite = replaced.TryGetValue(route.Key, out short newBucket) && route.Bucket == newBucket;
                }

                route.ShardId = IsCatalogHomed(route.Key.ResourceType) ? ShardStoreProvider.CatalogShardId : map.GetShardId(route.Bucket);
            }

            return routes;
        }

        private async Task<(IReadOnlyDictionary<ShardResourceKey, short> Found, IReadOnlyDictionary<ShardResourceKey, short> Effective)> ReserveLocatorsAsync(
            HashSet<ShardResourceKey> lookups,
            Dictionary<ShardResourceKey, short> placements,
            ShardMapSnapshot map,
            CancellationToken cancellationToken)
        {
            var found = new Dictionary<ShardResourceKey, short>();
            var effective = new Dictionary<ShardResourceKey, short>();
            if (lookups.Count == 0 && placements.Count == 0)
            {
                return (found, effective);
            }

            List<IGrouping<short, (ShardResourceKey Key, short? Bucket)>> groups = lookups
                .Where(k => !placements.ContainsKey(k))
                .Select(k => (Key: k, Bucket: (short?)null))
                .Concat(placements.Select(p => (Key: p.Key, Bucket: (short?)p.Value)))
                .GroupBy(k => map.GetShardId(_placement.GetLocatorBucket(k.Key.ResourceType, k.Key.ResourceId)))
                .ToList();

            ResourceLocatorReservation[] results = await Task.WhenAll(groups.Select(g => GetStore(g.Key).ReserveResourceLocatorsAsync(
                g.Where(k => k.Bucket == null).Select(k => k.Key).ToList(),
                g.Where(k => k.Bucket != null).Select(k => new ResourceLocatorEntry(k.Key.ResourceType, k.Key.ResourceId, k.Bucket.Value)).ToList(),
                cancellationToken)));

            foreach (ResourceLocatorReservation result in results)
            {
                foreach (ResourceLocatorEntry locator in result.Existing)
                {
                    var key = new ShardResourceKey(locator.ResourceType, locator.ResourceId);
                    found[key] = locator.Bucket;
                    _homeBuckets[key] = locator.Bucket;
                }

                foreach (ResourceLocatorEntry locator in result.Effective)
                {
                    effective[new ShardResourceKey(locator.ResourceType, locator.ResourceId)] = locator.Bucket;
                }
            }

            return (found, effective);
        }

        /// <summary>
        /// Moves the locators of resources that don't exist to where the new versions place them. A locator whose resource was
        /// never written (or a stale one) must not keep routing a create to a bucket its content no longer places it in.
        /// </summary>
        /// <returns>The new bucket of each key whose locator was replaced; the effective bucket is in <see cref="_homeBuckets"/>.</returns>
        private async Task<IReadOnlyDictionary<ShardResourceKey, short>> ReplaceStaleLocatorsAsync(
            List<WriteRoute> routes,
            Dictionary<ShardResourceKey, short> placed,
            ShardMapSnapshot map,
            CancellationToken cancellationToken)
        {
            var replacements = new Dictionary<ShardResourceKey, ResourceLocatorReplacement>();
            foreach (WriteRoute route in routes)
            {
                ResourceWrapper wrapper = route.Operation.Wrapper;
                if (route.Unplaced
                    || wrapper.IsDeleted
                    || placed.ContainsKey(route.Key)
                    || replacements.ContainsKey(route.Key)
                    || !_placement.IsLocated(route.Key.ResourceType)
                    || !_homeBuckets.TryGetValue(route.Key, out short current))
                {
                    continue;
                }

                short bucket = _placement.Place(route.Key.ResourceType, route.Key.ResourceId, wrapper.SearchIndices ?? Array.Empty<Core.Features.Search.SearchIndexEntry>()).Bucket;
                if (bucket != current)
                {
                    replacements[route.Key] = new ResourceLocatorReplacement(route.Key.ResourceType, route.Key.ResourceId, current, bucket);
                }
            }

            var replaced = new Dictionary<ShardResourceKey, short>();
            if (replacements.Count == 0)
            {
                return replaced;
            }

            // A resource that exists keeps its home: placement is fixed on first write.
            HashSet<ShardResourceKey> existing;
            try
            {
                existing = await GetExistingAsync(replacements.Values.Select(r => (new ShardResourceKey(r.ResourceType, r.ResourceId), map.GetShardId(r.ExpectedBucket))), cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Routing by the current locator is still consistent with reads.
                _logger.LogWarning(ex, "Failed to check {Count} resources whose locators may be stale; keeping their locators.", replacements.Count);
                return replaced;
            }

            List<IGrouping<short, ResourceLocatorReplacement>> groups = replacements
                .Where(r => !existing.Contains(r.Key))
                .Select(r => r.Value)
                .GroupBy(r => map.GetShardId(_placement.GetLocatorBucket(r.ResourceType, r.ResourceId)))
                .ToList();
            if (groups.Count == 0)
            {
                return replaced;
            }

            var tasks = groups.Select(g => GetStore(g.Key).ReplaceResourceLocatorsAsync(g.ToList(), cancellationToken)).ToList();
            try
            {
                await Task.WhenAll(tasks);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // A shard whose replacement failed rolled it back, so its resources keep routing by their current locators.
                _logger.LogWarning(ex, "Failed to replace the locators of resources that don't exist on some shards; keeping those locators.");
            }

            foreach (ResourceLocatorEntry locator in tasks.Where(t => t.IsCompletedSuccessfully).SelectMany(t => t.Result))
            {
                var key = new ShardResourceKey(locator.ResourceType, locator.ResourceId);
                _homeBuckets[key] = locator.Bucket;
                replaced[key] = replacements[key].NewBucket;
            }

            int count = replaced.Count(r => _homeBuckets[r.Key] == r.Value);
            if (count > 0)
            {
                _metrics.LocatorsReplaced(count);
                _logger.LogInformation("Replaced {Count} locators of resources that don't exist.", count);
            }

            return replaced;
        }

        /// <summary>
        /// Releases the placements (locators and compartment pointers) reserved by first writes that didn't write their resource.
        /// Never throws: it runs on failure paths, and an unreleased locator only costs a wasted lookup until the resource is written.
        /// </summary>
        private async Task ReleaseFailedPlacementsAsync(IEnumerable<WriteRoute> candidates, ShardMapSnapshot map)
        {
            List<WriteRoute> failed = candidates.ToList();
            await ReleaseFailedUpdatePointersAsync(failed, map);

            List<WriteRoute> routes = failed.Where(r => r.FirstWrite).DistinctBy(r => r.Key).ToList();
            if (routes.Count == 0)
            {
                return;
            }

            try
            {
                // A concurrent write of the same resource may have committed through this placement.
                HashSet<ShardResourceKey> existing = await GetExistingAsync(routes.Select(r => (r.Key, r.ShardId)), CancellationToken.None);
                List<WriteRoute> unwritten = routes.Where(r => !existing.Contains(r.Key)).ToList();
                if (unwritten.Count == 0)
                {
                    return;
                }

                await DeletePointersAsync(
                    unwritten.SelectMany(r => r.NewPatients.Distinct(StringComparer.Ordinal).Select(p => new CompartmentPointerEntry(p, r.Key.ResourceType, r.Key.ResourceId, r.Bucket))),
                    map,
                    CancellationToken.None);

                await Task.WhenAll(unwritten
                    .GroupBy(r => map.GetShardId(_placement.GetLocatorBucket(r.Key.ResourceType, r.Key.ResourceId)))
                    .Select(g => GetStore(g.Key).DeleteResourceLocatorsAsync(g.Select(r => r.Key).ToList(), CancellationToken.None)));

                foreach (WriteRoute route in unwritten)
                {
                    _homeBuckets.TryRemove(route.Key, out _);
                }

                _metrics.LocatorsReleased(unwritten.Count);
                _logger.LogInformation("Released the placements of {Count} resources that weren't written.", unwritten.Count);
            }
            catch (Exception ex)
            {
                _metrics.LocatorReleaseFailed(routes.Count);
                _logger.LogWarning(ex, "Failed to release the placements of {Count} resources that weren't written.", routes.Count);
            }
        }

        /// <summary>
        /// Releases the compartment pointers that failed updates of existing resources wrote for patients they newly referenced.
        /// A pointer is kept if the resource's committed version references the patient (a concurrent write may have committed it).
        /// Never throws: a spare pointer only costs a wasted lookup, and the orphan cleanup watchdog removes it later.
        /// </summary>
        private async Task ReleaseFailedUpdatePointersAsync(List<WriteRoute> candidates, ShardMapSnapshot map)
        {
            List<WriteRoute> updates = candidates
                .Where(r => !r.FirstWrite
                    && !r.Unplaced
                    && r.NewPatients.Any(p => GetPatientBucket(p) != r.Bucket && r.OldPatients?.Contains(p) != true))
                .DistinctBy(r => r.Key)
                .ToList();
            if (updates.Count == 0)
            {
                return;
            }

            try
            {
                IReadOnlyList<PatientReferenceEntry>[] committed = await Task.WhenAll(updates
                    .GroupBy(r => r.ShardId)
                    .Select(g => GetStore(g.Key).GetPatientReferencesAsync(g.Select(r => r.Key).ToList(), CancellationToken.None)));
                ILookup<ShardResourceKey, string> referenced = committed.SelectMany(c => c).ToLookup(r => r.Key, r => r.PatientId);

                List<CompartmentPointerEntry> added = updates
                    .SelectMany(r => r.NewPatients
                        .Distinct(StringComparer.Ordinal)
                        .Where(p => r.OldPatients?.Contains(p) != true && !referenced[r.Key].Contains(p, StringComparer.Ordinal))
                        .Select(p => new CompartmentPointerEntry(p, r.Key.ResourceType, r.Key.ResourceId, r.Bucket)))
                    .ToList();

                await DeletePointersAsync(added, map, CancellationToken.None);
                if (added.Count > 0)
                {
                    _logger.LogInformation("Released {Count} compartment pointers added by updates that weren't written.", added.Count);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to release the compartment pointers added by {Count} updates that weren't written.", updates.Count);
            }
        }

        /// <summary>
        /// Gets the resources that exist (in any state, including deleted) on their shards.
        /// </summary>
        private async Task<HashSet<ShardResourceKey>> GetExistingAsync(IEnumerable<(ShardResourceKey Key, short ShardId)> keys, CancellationToken cancellationToken)
        {
            IReadOnlyList<ResourceWrapper>[] found = await Task.WhenAll(keys
                .GroupBy(k => k.ShardId, k => k.Key)
                .Select(g => GetStore(g.Key).GetAsync(g.Distinct().Select(k => new ResourceKey(k.ResourceType, k.ResourceId)).ToList(), cancellationToken)));

            return found.SelectMany(f => f).Select(ToShardKey).ToHashSet();
        }

        /// <summary>
        /// Reads the patients the current versions reference and writes the pointers the new versions need.
        /// </summary>
        private async Task PreparePointersAsync(List<WriteRoute> routes, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            List<WriteRoute> pointerRoutes = routes.Where(r => !r.Unplaced && _placement.HasCompartmentPointers(r.Key.ResourceType)).ToList();
            if (pointerRoutes.Count == 0)
            {
                return;
            }

            foreach (WriteRoute route in pointerRoutes)
            {
                ResourceWrapper wrapper = route.Operation.Wrapper;
                route.NewPatients = wrapper.IsDeleted || wrapper.SearchIndices == null
                    ? Array.Empty<string>()
                    : _placement.GetCompartmentPatients(route.Key.ResourceType, wrapper.SearchIndices);
            }

            List<IGrouping<short, WriteRoute>> existing = pointerRoutes.Where(r => !r.FirstWrite).GroupBy(r => r.ShardId).ToList();
            Task<IReadOnlyList<PatientReferenceEntry>[]> referencesTask = existing.Count == 0
                ? Task.FromResult(Array.Empty<IReadOnlyList<PatientReferenceEntry>>())
                : Task.WhenAll(existing.Select(g => GetStore(g.Key).GetPatientReferencesAsync(g.Select(r => r.Key).Distinct().ToList(), cancellationToken)));

            // The new pointers don't depend on the patients the current versions reference, so they're written while those are read.
            List<IGrouping<short, CompartmentPointerEntry>> puts = pointerRoutes
                .SelectMany(r => r.NewPatients
                    .Distinct(StringComparer.Ordinal)
                    .Where(p => GetPatientBucket(p) != r.Bucket)
                    .Select(p => new CompartmentPointerEntry(p, r.Key.ResourceType, r.Key.ResourceId, r.Bucket)))
                .GroupBy(p => map.GetShardId(GetPatientBucket(p.PatientId)))
                .ToList();
            Task putsTask = Task.WhenAll(puts.Select(g => GetStore(g.Key).PutCompartmentPointersAsync(g.ToList(), cancellationToken)));

            await Task.WhenAll(referencesTask, putsTask);

            ILookup<ShardResourceKey, string> byKey = (await referencesTask).SelectMany(r => r).ToLookup(r => r.Key, r => r.PatientId);
            foreach (WriteRoute route in existing.SelectMany(g => g))
            {
                route.OldPatients = byKey[route.Key].ToHashSet(StringComparer.Ordinal);
            }
        }

        /// <summary>
        /// Runs the work that follows a committed write. The steps touch different rows, so they run concurrently.
        /// </summary>
        private Task CompleteCommittedWritesAsync(List<WriteRoute> routes, MergeOutcome outcome, ShardMapSnapshot map, CancellationToken cancellationToken)
            => Task.WhenAll(
                ConfirmFoundLocatorsAsync(routes, outcome, map, cancellationToken),
                CleanUpPointersAsync(routes, outcome, map, cancellationToken),
                ReplicateAsync(routes, outcome, map, cancellationToken));

        /// <summary>
        /// Re-writes the locators of resources that this write created through a locator it found rather than one it reserved: a
        /// locator left by an earlier failed write. The shard's orphan cleanup watchdog may have removed it, since it had no resource,
        /// while this write was in flight; insert-if-absent puts it back. Never throws: the next write of the resource restores it.
        /// </summary>
        private async Task ConfirmFoundLocatorsAsync(List<WriteRoute> routes, MergeOutcome outcome, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            List<IGrouping<short, ResourceLocatorEntry>> groups = routes
                .Where(r => !r.Unplaced
                    && !r.FirstWrite
                    && _placement.IsLocated(r.Key.ResourceType)
                    && TryGetSuccess(outcome, r.Operation, out DataStoreOperationOutcome result)
                    && result.UpsertOutcome?.OutcomeType == SaveOutcomeType.Created)
                .DistinctBy(r => r.Key)
                .Select(r => new ResourceLocatorEntry(r.Key.ResourceType, r.Key.ResourceId, r.Bucket))
                .GroupBy(l => map.GetShardId(_placement.GetLocatorBucket(l.ResourceType, l.ResourceId)))
                .ToList();
            if (groups.Count == 0)
            {
                return;
            }

            try
            {
                IReadOnlyList<ResourceLocatorEntry>[] effective = await Task.WhenAll(groups.Select(g => GetStore(g.Key).PutResourceLocatorsAsync(g.ToList(), cancellationToken)));
                Dictionary<ShardResourceKey, short> expected = groups.SelectMany(g => g).ToDictionary(l => new ShardResourceKey(l.ResourceType, l.ResourceId), l => l.Bucket);
                int mismatched = effective.SelectMany(e => e).Count(l => expected[new ShardResourceKey(l.ResourceType, l.ResourceId)] != l.Bucket);
                if (mismatched > 0)
                {
                    _logger.LogError("{Count} created resources have locators that point to other buckets.", mismatched);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to confirm the locators of resources created through existing locators.");
            }
        }

        /// <summary>
        /// Deletes the pointers of patients the previous versions referenced and the new versions don't.
        /// </summary>
        private async Task CleanUpPointersAsync(List<WriteRoute> routes, MergeOutcome outcome, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            IEnumerable<CompartmentPointerEntry> stale = routes
                .Where(r => r.OldPatients != null && TryGetSuccess(outcome, r.Operation, out _))
                .SelectMany(r => r.OldPatients
                    .Except(r.NewPatients, StringComparer.Ordinal)
                    .Select(p => new CompartmentPointerEntry(p, r.Key.ResourceType, r.Key.ResourceId, r.Bucket)));

            try
            {
                await DeletePointersAsync(stale, map, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A stale pointer only costs a wasted lookup: compartment search re-checks the resource on its home shard.
                _logger.LogWarning(ex, "Failed to delete stale compartment pointers.");
            }
        }

        private async Task DeletePointersAsync(IEnumerable<CompartmentPointerEntry> pointers, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            List<IGrouping<short, CompartmentPointerEntry>> groups = pointers
                .Where(p => GetPatientBucket(p.PatientId) != p.HomeBucket)
                .GroupBy(p => map.GetShardId(GetPatientBucket(p.PatientId)))
                .ToList();

            await Task.WhenAll(groups.Select(g => GetStore(g.Key).DeleteCompartmentPointersAsync(g.ToList(), cancellationToken)));
        }

        /// <summary>
        /// Copies committed replicated resources to the other shards. Never throws: failed copies are queued for repair.
        /// </summary>
        private async Task ReplicateAsync(List<WriteRoute> routes, MergeOutcome outcome, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            var committed = new List<(short HomeShardId, ResourceWrapper Wrapper)>();
            foreach (WriteRoute route in routes.Where(r => IsCopiedToShards(r.Key.ResourceType)))
            {
                // A success without an upsert outcome (deleting a missing or already deleted resource) wrote nothing to copy.
                if (TryGetSuccess(outcome, route.Operation, out DataStoreOperationOutcome result) && result.UpsertOutcome?.Wrapper != null)
                {
                    committed.Add((route.ShardId, result.UpsertOutcome.Wrapper));
                }
            }

            if (committed.Count == 0)
            {
                return;
            }

            var stopwatch = Stopwatch.StartNew();
            await Task.WhenAll(map.ShardIds.Select(async shardId =>
            {
                List<ResourceWrapper> copies = committed.Where(c => c.HomeShardId != shardId).Select(c => c.Wrapper).ToList();
                if (copies.Count == 0)
                {
                    return;
                }

                await CopyToShardAsync(shardId, copies.Select(ToShardKey).ToList(), store => store.MergeReplicaAsync(copies, cancellationToken));
            }));

            _metrics.RecordReplicaLatency(stopwatch.Elapsed.TotalMilliseconds);
        }

        private async Task ForEachReplicaShardAsync(ShardMapSnapshot map, short homeShardId, IReadOnlyList<ShardResourceKey> keys, Func<IShardStore, Task> action, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.WhenAll(map.ShardIds.Where(s => s != homeShardId).Select(shardId => CopyToShardAsync(shardId, keys, action)));
        }

        private async Task CopyToShardAsync(short shardId, IReadOnlyList<ShardResourceKey> keys, Func<IShardStore, Task> action)
        {
            try
            {
                await action(GetStore(shardId));
                _metrics.ReplicaWritten(shardId, keys.Count);
            }
            catch (Exception ex)
            {
                _metrics.ReplicaFailed(shardId, keys.Count);
                _logger.LogWarning(ex, "Failed to write {Count} replica copies to shard {ShardId}; queueing them for repair.", keys.Count, shardId);

                foreach (ShardResourceKey key in keys)
                {
                    try
                    {
                        // The client write has committed, so the repair is queued even if the request was canceled.
                        await _catalogStore.EnqueueReplicaRepairAsync(_model.GetResourceTypeId(key.ResourceType), key.ResourceId, shardId, ex.Message, CancellationToken.None);
                    }
                    catch (Exception enqueueEx)
                    {
                        _logger.LogError(enqueueEx, "Failed to queue a replica repair of {ResourceType}/{ResourceId} on shard {ShardId}.", key.ResourceType, key.ResourceId, shardId);
                    }
                }
            }
        }

        private static async Task<IReadOnlyList<string>> UpdateCopiesAsync(IShardStore store, List<ResourceWrapper> resources, CancellationToken cancellationToken)
        {
            if (resources.Count == 0)
            {
                return Array.Empty<string>();
            }

            IReadOnlyList<ResourceWrapper> copies = await store.GetAsync(resources.Select(r => new ResourceKey(r.ResourceTypeName, r.ResourceId)).ToList(), cancellationToken);
            Dictionary<ShardResourceKey, ResourceWrapper> byKey = copies.ToDictionary(ToShardKey);

            // A copy at another version is stale and is rewritten by the replica repair.
            List<ResourceWrapper> updates = resources
                .Where(r => byKey.TryGetValue(ToShardKey(r), out ResourceWrapper copy) && string.Equals(copy.Version, r.Version, StringComparison.Ordinal))
                .Select(r => WithSurrogateId(r, byKey[ToShardKey(r)].ResourceSurrogateId))
                .ToList();

            return updates.Count == 0 ? Array.Empty<string>() : await store.BulkUpdateSearchParameterIndicesAsync(updates, cancellationToken);
        }

        private sealed class WriteRoute
        {
            public WriteRoute(ResourceWrapperOperation operation, ShardResourceKey key)
            {
                Operation = operation;
                Key = key;
            }

            public ResourceWrapperOperation Operation { get; }

            public ShardResourceKey Key { get; }

            public short Bucket { get; set; }

            public short ShardId { get; set; }

            /// <summary>
            /// Gets or sets a value indicating whether this write placed the resource, so it has no previous version.
            /// </summary>
            public bool FirstWrite { get; set; }

            /// <summary>
            /// Gets or sets a value indicating whether this is a delete of a resource that was never placed.
            /// </summary>
            public bool Unplaced { get; set; }

            public IReadOnlyList<string> NewPatients { get; set; } = Array.Empty<string>();

            public HashSet<string> OldPatients { get; set; }
        }
    }
}
