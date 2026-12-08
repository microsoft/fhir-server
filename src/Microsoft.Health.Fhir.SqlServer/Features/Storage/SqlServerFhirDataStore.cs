// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using EnsureThat;
using Hl7.FhirPath.Sprache;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Abstractions.Features.Transactions;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Conformance;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration.Merge;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.IO;
using Microsoft.SqlServer.Management.XEvent;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage
{
    /// <summary>
    /// A SQL Server-backed <see cref="IFhirDataStore"/>.
    /// </summary>
    internal class SqlServerFhirDataStore : IFhirDataStore, IProvideCapability
    {
        private const string InitialVersion = "1";
        internal const string MergeApplicationName = "MergeResources";

        internal const string ShardedTransactionSpansDatabasesMessage =
            "Transaction bundles that write to more than one database are not supported when SQL sharding is enabled. Split the bundle, or send it as a batch.";

        internal const string ShardedSequentialTransactionMessage =
            "Sequential transaction bundles are not supported for sharded resources. Send the bundle with the header 'x-bundle-processing-logic: parallel'.";

        private const string ShardWriteFailedMessage = "The write to shard {0} failed or was abandoned after another shard failed. Its entries may not have been saved.";

        private readonly RequestContextAccessor<IFhirRequestContext> _requestContextAccessor;
        private readonly SqlServerFhirModel _model;
        private readonly SearchParameterToSearchValueTypeMap _searchParameterTypeMap;
        private readonly RecyclableMemoryStreamManager _memoryStreamManager;
        private readonly IBundleOrchestrator _bundleOrchestrator;
        private readonly CoreFeatureConfiguration _coreFeatures;
        private readonly ISqlRetryService _sqlRetryService;
        private readonly SqlStoreClient _sqlStoreClient;
        private readonly SqlConnectionWrapperFactory _sqlConnectionWrapperFactory;
        private readonly SqlTransactionHandler _sqlTransactionHandler;
        private readonly ICompressedRawResourceConverter _compressedRawResourceConverter;
        private readonly ILogger<SqlServerFhirDataStore> _logger;
        private readonly SchemaInformation _schemaInformation;
        private readonly IModelInfoProvider _modelInfoProvider;
        private readonly IImportErrorSerializer _importErrorSerializer;
        private readonly IResourceWrapperFactory _resourceWrapperFactory;
        private readonly IShardRouter _shardRouter;
        private readonly IShardSqlClientFactory _shardSqlClientFactory;
        private readonly IShardedMergeCoordinator _shardedMergeCoordinator;
        private static CachedParameter<SqlServerFhirDataStore> _ignoreInputLastUpdated;
        private static CachedParameter<SqlServerFhirDataStore> _ignoreInputVersion;
        private static CachedParameter<SqlServerFhirDataStore> _rawResourceDeduping;
        private static readonly object _flagLocker = new object();

        public SqlServerFhirDataStore(
            SqlServerFhirModel model,
            SearchParameterToSearchValueTypeMap searchParameterTypeMap,
            IOptions<CoreFeatureConfiguration> coreFeatures,
            IBundleOrchestrator bundleOrchestrator,
            ISqlRetryService sqlRetryService,
            SqlConnectionWrapperFactory sqlConnectionWrapperFactory,
            SqlTransactionHandler sqlTransactionHandler,
            ICompressedRawResourceConverter compressedRawResourceConverter,
            ILogger<SqlServerFhirDataStore> logger,
            SchemaInformation schemaInformation,
            IModelInfoProvider modelInfoProvider,
            RequestContextAccessor<IFhirRequestContext> requestContextAccessor,
            IImportErrorSerializer importErrorSerializer,
            SqlStoreClient storeClient,
            IResourceWrapperFactory resourceWrapperFactory,
            IShardRouter shardRouter = null,
            IShardSqlClientFactory shardSqlClientFactory = null,
            IShardedMergeCoordinator shardedMergeCoordinator = null)
        {
            _model = EnsureArg.IsNotNull(model, nameof(model));
            _searchParameterTypeMap = EnsureArg.IsNotNull(searchParameterTypeMap, nameof(searchParameterTypeMap));
            _coreFeatures = EnsureArg.IsNotNull(coreFeatures?.Value, nameof(coreFeatures));
            _bundleOrchestrator = EnsureArg.IsNotNull(bundleOrchestrator, nameof(bundleOrchestrator));
            _sqlRetryService = EnsureArg.IsNotNull(sqlRetryService, nameof(sqlRetryService));
            _sqlStoreClient = EnsureArg.IsNotNull(storeClient, nameof(storeClient));
            _sqlConnectionWrapperFactory = EnsureArg.IsNotNull(sqlConnectionWrapperFactory, nameof(sqlConnectionWrapperFactory));
            _sqlTransactionHandler = EnsureArg.IsNotNull(sqlTransactionHandler, nameof(sqlTransactionHandler));
            _compressedRawResourceConverter = EnsureArg.IsNotNull(compressedRawResourceConverter, nameof(compressedRawResourceConverter));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
            _schemaInformation = EnsureArg.IsNotNull(schemaInformation, nameof(schemaInformation));
            _modelInfoProvider = EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider));
            _requestContextAccessor = EnsureArg.IsNotNull(requestContextAccessor, nameof(requestContextAccessor));
            _importErrorSerializer = EnsureArg.IsNotNull(importErrorSerializer, nameof(importErrorSerializer));
            _resourceWrapperFactory = EnsureArg.IsNotNull(resourceWrapperFactory, nameof(resourceWrapperFactory));
            _shardRouter = shardRouter;
            _shardSqlClientFactory = shardSqlClientFactory;
            _shardedMergeCoordinator = shardedMergeCoordinator;

            if (_shardRouter?.IsEnabled == true)
            {
                EnsureArg.IsNotNull(_shardSqlClientFactory, nameof(shardSqlClientFactory));
                EnsureArg.IsNotNull(_shardedMergeCoordinator, nameof(shardedMergeCoordinator));
            }

            _memoryStreamManager = new RecyclableMemoryStreamManager();

            if (_ignoreInputLastUpdated == null)
            {
                lock (_flagLocker)
                {
                    _ignoreInputLastUpdated ??= new CachedParameter<SqlServerFhirDataStore>("MergeResources.IgnoreInputLastUpdated.IsEnabled", 0, _logger);
                }
            }

            if (_ignoreInputVersion == null)
            {
                lock (_flagLocker)
                {
                    _ignoreInputVersion ??= new CachedParameter<SqlServerFhirDataStore>("MergeResources.IgnoreInputVersion.IsEnabled", 0, _logger);
                }
            }

            if (_rawResourceDeduping == null)
            {
                lock (_flagLocker)
                {
                    _rawResourceDeduping ??= new CachedParameter<SqlServerFhirDataStore>("MergeResources.RawResourceDeduping.IsEnabled", 1, _logger);
                }
            }
        }

        internal SqlStoreClient StoreClient => _sqlStoreClient;

        private bool IsShardingEnabled => _shardRouter?.IsEnabled == true;

        internal static TimeSpan MergeResourcesTransactionHeartbeatPeriod => TimeSpan.FromSeconds(10);

        private SqlStoreClient GetStoreClientForShard(int shardId)
        {
            return IsShardingEnabled
                ? _shardSqlClientFactory.GetStoreClient(shardId)
                : _sqlStoreClient;
        }

        /// <summary>
        /// Store client owning <paramref name="key"/> when sharding is enabled: SearchParameter resources live on the
        /// Control DB, everything else on the shard chosen by resource id.
        /// </summary>
        private SqlStoreClient GetStoreClientForKey(ResourceKey key)
        {
            return IsPinnedToControlDb(key.ResourceType)
                ? _sqlStoreClient
                : GetStoreClientForShard(_shardRouter.GetShardId(key.Id));
        }

        private ISqlRetryService GetSqlRetryServiceForShard(int shardId)
        {
            return IsShardingEnabled
                ? _shardSqlClientFactory.GetSqlRetryService(shardId)
                : _sqlRetryService;
        }

        /// <summary>
        /// Token for retry loops and retry delays. In a multi-shard write it is also cancelled when a sibling shard fails,
        /// so this shard stops retrying. Without a shard context it is the request token (non-sharded behavior is unchanged).
        /// </summary>
        private static CancellationToken GetRetryCancellationToken(ShardMergeContext shardMergeContext, CancellationToken cancellationToken)
        {
            return shardMergeContext != null && shardMergeContext.RetryCancellationToken.CanBeCanceled
                ? shardMergeContext.RetryCancellationToken
                : cancellationToken;
        }

        public async Task TryLogEvent(string process, string status, string text, DateTime? startDate, CancellationToken cancellationToken)
        {
            await _sqlRetryService.TryLogEvent(process, status, text, startDate, cancellationToken);
        }

        public async Task<MergeOutcome> MergeAsync(IReadOnlyList<ResourceWrapperOperation> resources, CancellationToken cancellationToken)
        {
            return await MergeAsync(resources, MergeOptions.Default, cancellationToken);
        }

        public async Task<MergeOutcome> MergeAsync(IReadOnlyList<ResourceWrapperOperation> resources, MergeOptions mergeOptions, CancellationToken cancellationToken)
        {
            if (!IsShardingEnabled)
            {
                return await MergeWithRetryAsync(resources, mergeOptions, shardMergeContext: null, cancellationToken);
            }

            if (resources == null || resources.Count == 0)
            {
                return MergeOutcome.Empty;
            }

            (IReadOnlyList<ResourceWrapperOperation> controlResources, IReadOnlyList<ResourceWrapperOperation> shardResources) =
                SplitControlDbPinned(resources, r => r.Wrapper.ResourceTypeName);

            IReadOnlyList<ShardBatch<ResourceWrapperOperation>> shardBatches = ShardBatchPartitioner.Partition(
                shardResources,
                r => r.Wrapper.ResourceId,
                _shardRouter);

            if (mergeOptions.EnlistInTransaction || mergeOptions.IsBundleTransaction)
            {
                EnsureTransactionTargetsSingleDatabase(controlResources.Count > 0, shardBatches.Count, mergeOptions);
            }

            // SearchParameter resources (and their pending status rows) stay on the Control DB, where the status store,
            // the JobQueue reindex-conflict checks and the existing enlisted-transaction path live.
            MergeOutcome controlOutcome = controlResources.Count > 0
                ? await MergeWithRetryAsync(controlResources, mergeOptions, shardMergeContext: null, cancellationToken)
                : null;

            if (shardBatches.Count == 0)
            {
                return controlOutcome;
            }

            IReadOnlyList<MergeOutcome> shardOutcomes;
            try
            {
                shardOutcomes = await _shardedMergeCoordinator.ExecuteAsync(
                    shardBatches,
                    (batch, context, ct) => MergeWithRetryAsync(batch.Items, mergeOptions, context, ct),
                    cancellationToken);
            }
            catch (Exception ex) when (controlOutcome != null || ex is ShardedOperationException<MergeOutcome>)
            {
                return HandlePartialShardMergeFailure(resources, controlOutcome, shardBatches, ex, cancellationToken);
            }

            return CombineMergeOutcomes(controlOutcome == null ? shardOutcomes : shardOutcomes.Prepend(controlOutcome).ToList());
        }

        /// <summary>
        /// Validates that a transaction bundle or enlisted write is supported by the active sharding coordinator.
        /// In <c>TransactionMode=None</c> (Branch 0), a transaction must target a single database.
        /// In <c>TransactionMode=Elastic2PC</c>, multi-shard parallel transaction bundles are allowed via the coordinator's
        /// ambient <see cref="TransactionScope"/>, while bundles mixing Control DB (<c>SearchParameter</c>) and shard resources
        /// remain rejected because the Control DB is not patched or enlisted in the shard 2PC scope.
        /// Sequential (enlisted) transaction bundles bound to the Control DB <see cref="SqlTransactionHandler"/> scope are always
        /// rejected if any resource targets a shard. The check runs before any write, so a rejected transaction leaves no data behind.
        /// </summary>
        private void EnsureTransactionTargetsSingleDatabase(bool touchesControlDb, int shardCount, MergeOptions mergeOptions)
        {
            if (touchesControlDb && shardCount > 0)
            {
                int databaseCount = 1 + shardCount;
                _logger.LogWarning("BadRequest: sharded transaction spans Control DB and {ShardCount} shard(s) ({DatabaseCount} databases).", shardCount, databaseCount);
                throw new BadRequestException(ShardedTransactionSpansDatabasesMessage);
            }

            if (shardCount > 1 && !_shardedMergeCoordinator.UsesAmbientTransaction)
            {
                _logger.LogWarning("BadRequest: sharded transaction spans {DatabaseCount} databases.", shardCount);
                throw new BadRequestException(ShardedTransactionSpansDatabasesMessage);
            }

            if (shardCount > 0 && mergeOptions.EnlistInTransaction && _sqlTransactionHandler.SqlTransactionScope != null)
            {
                _logger.LogWarning("BadRequest: sequential (enlisted) transaction targets {ShardCount} shard database(s).", shardCount);
                throw new BadRequestException(ShardedSequentialTransactionMessage);
            }
        }

        /// <summary>
        /// Some shards committed and others did not. For a batch bundle, report a per-entry outcome so committed entries are
        /// returned as successes and only the failed shard's entries fail. Other callers get the original exception.
        /// </summary>
        private MergeOutcome HandlePartialShardMergeFailure(
            IReadOnlyList<ResourceWrapperOperation> resources,
            MergeOutcome controlOutcome,
            IReadOnlyList<ShardBatch<ResourceWrapperOperation>> shardBatches,
            Exception exception,
            CancellationToken cancellationToken)
        {
            var shardedException = exception as ShardedOperationException<MergeOutcome>;
            Exception primaryFailure = shardedException?.InnerException ?? exception;

            _logger.LogError(
                primaryFailure,
                "Sharded merge partially failed. ControlDbCommitted={ControlDbCommitted} CommittedShards={CommittedShards} FailedShards={FailedShards}",
                controlOutcome != null,
                shardedException == null ? string.Empty : string.Join(",", shardedException.CompletedResults.Keys.Order()),
                shardedException == null ? string.Join(",", shardBatches.Select(b => b.ShardId)) : string.Join(",", shardedException.Failures.Keys.Order()));

            if (cancellationToken.IsCancellationRequested || !resources.All(r => r.BundleResourceContext != null))
            {
                ExceptionDispatchInfo.Throw(primaryFailure);
            }

            var outcomes = new List<MergeOutcome>();
            if (controlOutcome != null)
            {
                outcomes.Add(controlOutcome);
            }

            var failedResults = new Dictionary<DataStoreOperationIdentifier, DataStoreOperationOutcome>();
            foreach (ShardBatch<ResourceWrapperOperation> batch in shardBatches)
            {
                if (shardedException != null && shardedException.CompletedResults.TryGetValue(batch.ShardId, out MergeOutcome committed))
                {
                    outcomes.Add(committed);
                    continue;
                }

                Exception shardFailure = shardedException?.Failures[batch.ShardId] ?? exception;
                MicrosoftHealthException entryException = shardFailure as MicrosoftHealthException
                    ?? new ResourceSqlException(string.Format(CultureInfo.InvariantCulture, ShardWriteFailedMessage, batch.ShardId), shardFailure);

                foreach (ResourceWrapperOperation resource in batch.Items)
                {
                    failedResults.Add(resource.GetIdentifier(), new DataStoreOperationOutcome(entryException));
                }
            }

            outcomes.Add(new MergeOutcome(MergeOutcomeFinalState.CompletedWithFailures, failedResults));
            return CombineMergeOutcomes(outcomes);
        }

        private static bool IsPinnedToControlDb(string resourceTypeName)
        {
            return string.Equals(resourceTypeName, KnownResourceTypes.SearchParameter, StringComparison.Ordinal);
        }

        /// <summary>
        /// Splits items into those pinned to the Control DB (SearchParameter resources) and those routed to shards.
        /// Allocates nothing when no item is pinned.
        /// </summary>
        private static (IReadOnlyList<T> ControlItems, IReadOnlyList<T> ShardItems) SplitControlDbPinned<T>(IReadOnlyList<T> items, Func<T, string> resourceTypeSelector)
        {
            if (!items.Any(item => IsPinnedToControlDb(resourceTypeSelector(item))))
            {
                return (Array.Empty<T>(), items);
            }

            var controlItems = new List<T>();
            var shardItems = new List<T>();
            foreach (T item in items)
            {
                (IsPinnedToControlDb(resourceTypeSelector(item)) ? controlItems : shardItems).Add(item);
            }

            return (controlItems, shardItems);
        }

        private static MergeOutcome CombineMergeOutcomes(IReadOnlyList<MergeOutcome> shardOutcomes)
        {
            if (shardOutcomes.Count == 0)
            {
                return MergeOutcome.Empty;
            }

            if (shardOutcomes.Count == 1)
            {
                return shardOutcomes[0];
            }

            var combinedResults = new Dictionary<DataStoreOperationIdentifier, DataStoreOperationOutcome>();
            bool hasFailures = false;
            bool hasCompleted = false;

            foreach (MergeOutcome outcome in shardOutcomes)
            {
                if (outcome.State == MergeOutcomeFinalState.CompletedWithFailures)
                {
                    hasFailures = true;
                }
                else if (outcome.State == MergeOutcomeFinalState.Completed)
                {
                    hasCompleted = true;
                }

                foreach (KeyValuePair<DataStoreOperationIdentifier, DataStoreOperationOutcome> entry in outcome.Results)
                {
                    combinedResults.Add(entry.Key, entry.Value);
                }
            }

            MergeOutcomeFinalState finalState = hasFailures
                ? MergeOutcomeFinalState.CompletedWithFailures
                : (hasCompleted ? MergeOutcomeFinalState.Completed : MergeOutcomeFinalState.Unchanged);

            return new MergeOutcome(finalState, combinedResults);
        }

        private async Task<MergeOutcome> MergeWithRetryAsync(IReadOnlyList<ResourceWrapperOperation> resources, MergeOptions mergeOptions, ShardMergeContext shardMergeContext, CancellationToken cancellationToken)
        {
            const int maxRetries = 30;
            const int defaultRetryDelayInMilliseconds = 1000;

            var retries = 0;
            CancellationToken retryCancellationToken = GetRetryCancellationToken(shardMergeContext, cancellationToken);
            while (true)
            {
                retryCancellationToken.ThrowIfCancellationRequested();

                // Capture whether this attempt is enlisted in an ambient C# transaction (e.g. a sequential transaction bundle).
                bool wasEnlistedInAmbientTransaction = shardMergeContext != null
                    ? shardMergeContext.EnlistInAmbientTransaction
                    : (mergeOptions.EnlistInTransaction && _sqlTransactionHandler.SqlTransactionScope != null);

                try
                {
                    var results = await MergeInternalAsync(
                        resources,
                        keepLastUpdated: false,
                        keepAllDeleted: false,
                        shardMergeContext != null ? shardMergeContext.EnlistInAmbientTransaction : mergeOptions.EnlistInTransaction,
                        retries == 0,
                        eventualConsistency: false,
                        isBundleTransaction: mergeOptions.IsBundleTransaction,
                        cancellationToken,
                        addDatabaseMilliseconds: null,
                        shardMergeContext: shardMergeContext); // TODO: Pass correct retries value once we start supporting retries
                    return results;
                }
                catch (Exception e)
                {
                    var trueEx = e is AggregateException ? e.InnerException : e;
                    var sqlEx = trueEx as SqlException;
                    if (sqlEx != null)
                    {
                        // SQL Conflict (50409) - It indicates a conflict with another concurrent operation, which could be resolved by retrying.
                        // SQL Duplicated Key Conflict (50424) - Rare scenario. It indicates an issue with the surrogate ID generation. Regular API calls should not retry.

                        if (sqlEx.Number == SqlErrorCodes.Conflict)
                        {
                            if (wasEnlistedInAmbientTransaction)
                            {
                                // The ambient SqlTransaction is now zombied by this conflict; retrying within it is futile. Fail fast with a 409 so the client can retry the whole transaction bundle.
                                _logger.LogWarning(e, "Conflict: ResourceConcurrentUpdateConflict in ambient transaction; failing fast (SQL error {SqlErrorNumber}).", sqlEx.Number);
                                throw new ResourceConflictException(Resources.ResourceConcurrentUpdateConflict);
                            }

                            if (retries++ >= maxRetries)
                            {
                                _logger.LogInformation("PreconditionFailed: ResourceConcurrentUpdateConflict");
                                throw new PreconditionFailedException(Resources.ResourceConcurrentUpdateConflict);
                            }
                            else
                            {
                                _logger.LogWarning(e, $"Error from SQL database on {nameof(MergeAsync)} retries={{Retries}} (Conflict)", retries);
                                await _sqlRetryService.TryLogEvent(nameof(MergeAsync), "Warn", $"retries={retries}, error={e}, ", null, cancellationToken);

                                await Task.Delay(defaultRetryDelayInMilliseconds, retryCancellationToken);
                                continue;
                            }
                        }
                        else if (sqlEx.Number == FhirSqlErrorCodes.SurrogateIdCollision && !wasEnlistedInAmbientTransaction && retries++ < maxRetries)
                        {
                            _logger.LogWarning(e, $"Error from SQL database on {nameof(MergeAsync)} retries={{Retries}} (SurrogateIdCollision)", retries);
                            await _sqlRetryService.TryLogEvent(nameof(MergeAsync), "Warn", $"retries={retries}, error={e}, ", null, cancellationToken);

                            await Task.Delay(defaultRetryDelayInMilliseconds, retryCancellationToken);
                            continue;
                        }
                        else if (sqlEx.IsSearchParameterConcurrencyConflict())
                        {
                            _logger.LogWarning(sqlEx, "Optimistic concurrency conflict occurred while calling dbo.MergeResourcesAndSearchParams");
                            throw new BadRequestException(Core.Resources.SearchParameterConcurrencyConflict);
                        }
                        else if (sqlEx.IsReindexJobConflict())
                        {
                            _logger.LogWarning(sqlEx, $"Error calling dbo.MergeResourcesAndSearchParams. {sqlEx.Message}");
                            throw new JobConflictException(sqlEx.Message);
                        }
                    }

                    _logger.LogError(e, $"Error from SQL database on {nameof(MergeAsync)} retries={{Retries}}", retries);
                    await _sqlRetryService.TryLogEvent(nameof(MergeAsync), "Error", $"retries={retries}, error={trueEx}", null, cancellationToken);

                    throw trueEx;
                }
            }
        }

        /// <summary>
        /// Runs <paramref name="call"/>, adding its elapsed duration to <paramref name="addDatabaseMilliseconds"/> on success.
        /// </summary>
        private static async Task<T> ExecTime<T>(Func<Task<T>> call, Action<long?> addDatabaseMilliseconds)
        {
            var stopwatch = Stopwatch.StartNew();
            var result = await call();
            addDatabaseMilliseconds?.Invoke(stopwatch.ElapsedMilliseconds);
            return result;
        }

        /// <summary>
        /// Runs <paramref name="call"/>, adding its elapsed duration to <paramref name="addDatabaseMilliseconds"/> on success.
        /// </summary>
        private static async Task ExecTime(Func<Task> call, Action<long?> addDatabaseMilliseconds)
        {
            var stopwatch = Stopwatch.StartNew();
            await call();
            addDatabaseMilliseconds?.Invoke(stopwatch.ElapsedMilliseconds);
        }

        private static async Task<(long TransactionId, int Sequence)> BeginTransactionSuppressedAsync(
            SqlStoreClient storeClient,
            int resourceVersionCount,
            CancellationToken cancellationToken)
        {
            using var suppressedScope = new TransactionScope(
                TransactionScopeOption.Suppress,
                TransactionScopeAsyncFlowOption.Enabled);

            return await storeClient.MergeResourcesBeginTransactionAsync(resourceVersionCount, cancellationToken);
        }

        private static async Task AbortTransactionSuppressedAsync(
            SqlStoreClient storeClient,
            long transactionId,
            Exception failure)
        {
            using var suppressedScope = new TransactionScope(
                TransactionScopeOption.Suppress,
                TransactionScopeAsyncFlowOption.Enabled);

            string failureReason = failure != null
                ? $"Elastic2PC aborted: {failure.Message}"
                : "Elastic2PC aborted";

            await storeClient.MergeResourcesCommitTransactionAsync(transactionId, failureReason, CancellationToken.None);
        }

        private async Task<MergeOutcome> MergeInternalAsync(IReadOnlyList<ResourceWrapperOperation> resources, bool keepLastUpdated, bool keepAllDeleted, bool enlistInTransaction, bool useReplicasForReads, bool eventualConsistency, bool isBundleTransaction, CancellationToken cancellationToken, Action<long?> addDatabaseMilliseconds = null, ShardMergeContext shardMergeContext = null)
        {
            var results = new Dictionary<DataStoreOperationIdentifier, DataStoreOperationOutcome>();
            if (resources == null || resources.Count == 0)
            {
                return MergeOutcome.Empty;
            }

            SqlStoreClient targetStoreClient = shardMergeContext != null ? GetStoreClientForShard(shardMergeContext.ShardId) : _sqlStoreClient;
            ISqlRetryService targetSqlRetryService = shardMergeContext != null ? GetSqlRetryServiceForShard(shardMergeContext.ShardId) : _sqlRetryService;
            bool isEnlistedInAmbientShardTransaction = shardMergeContext?.EnlistInAmbientTransaction == true;
            string ambientApplicationName = isEnlistedInAmbientShardTransaction ? MergeApplicationName : null;

            var singleTransaction = enlistInTransaction || !eventualConsistency;

            // Ignore input resource version to get latest version from the store.
            // Include invisible records (true parameter), so version is correctly determined in case only invisible is left in store.
            var existingResources = (await ExecTime(() => GetForShardAsync(resources.Select(r => r.Wrapper.ToResourceKey(true)).Distinct().ToList(), true, useReplicasForReads, shardMergeContext, cancellationToken), addDatabaseMilliseconds)).ToDictionary(r => r.ToResourceKey(true), r => r);

            // Assume that most likely case is that all resources should be updated.
            // TODO: MergeResourcesBeginTransaction accepts new parameter allowing to throw exception on overload.
            // TODO: Set this parameter to true when 429 instead of intenal waits is desired. Make sure that exception is NOT thrown only for API calls.
            // When enlisted in an ambient cross-shard TransactionScope (Elastic 2PC), run MergeResourcesBeginTransaction
            // OUTSIDE the ambient transaction (Suppressed) so the dbo.Transactions row (IsCompleted=0) commits immediately
            // and MergeResourcesAdvanceTransactionVisibility cannot advance past it under RCSI.
            (var transactionId, var minSequenceId) = await ExecTime(
                () => isEnlistedInAmbientShardTransaction
                    ? BeginTransactionSuppressedAsync(targetStoreClient, resources.Count, cancellationToken)
                    : targetStoreClient.MergeResourcesBeginTransactionAsync(resources.Count, cancellationToken),
                addDatabaseMilliseconds);

            if (isEnlistedInAmbientShardTransaction)
            {
                shardMergeContext.RegisterAbortCleanup(failure =>
                    AbortTransactionSuppressedAsync(targetStoreClient, transactionId, failure));
            }

            using var heartbeatCancellationSource = new CancellationTokenSource();

            // Skip the background heartbeat when enlisted in an ambient TransactionScope: once MergeResources runs
            // MergeResourcesCommitTransaction inside the 2PC scope, the ambient transaction holds an X-lock on the
            // dbo.Transactions row until 2PC commit, so a separate heartbeat connection would block on it.
            Task heartbeatTask = isEnlistedInAmbientShardTransaction
                ? Task.CompletedTask
                : RunTransactionHeartbeatAsync(targetStoreClient, transactionId, heartbeatCancellationSource.Token);

            try
            {
                var index = 0;
                var mergeWrappersWithVersions = new List<(MergeResourceWrapper Wrapper, bool KeepVersion, int ResourceVersion, int? ExistingVersion)>();
                ResourceKey prevResourceKey = null;
                foreach (var resourceExt in resources) // if list contains more that one version per resource it must be sorted by id and last updated DESC.
                {
                    var metaHistory = true;
                    var resource = resourceExt.Wrapper;
                    var setAsHistory = prevResourceKey == resource.ToResourceKey(true); // this assumes that first resource version is the latest one
                                                                                        //// negative versions are historical by definition
                    if (resourceExt.KeepVersion && int.Parse(resource.Version) < 0)
                    {
                        setAsHistory = true;
                    }

                    var previousResourceKey = prevResourceKey;
                    prevResourceKey = resource.ToResourceKey(true);
                    var weakETag = resourceExt.WeakETag;
                    int? eTag = weakETag == null
                        ? null
                        : (int.TryParse(weakETag.VersionId, out var parsedETag) ? parsedETag : -1); // Set the etag to a sentinel value to enable expected failure paths when updating with both existing and nonexistent resources.

                    existingResources.TryGetValue(resource.ToResourceKey(true), out var existingResource);
                    var hasVersionToCompare = false;
                    var existingVersion = 0;
                    var isResurrection = false;

                    // Check for any validation errors
                    if (existingResource != null && eTag.HasValue && !string.Equals(eTag.ToString(), existingResource.Version, StringComparison.Ordinal))
                    {
                        // The backwards compatibility behavior of Stu3 is to return 409 Conflict instead of a 412 Precondition Failed
                        if (_modelInfoProvider.Version == FhirSpecification.Stu3)
                        {
                            results.Add(resourceExt.GetIdentifier(), new DataStoreOperationOutcome(new ResourceConflictException(weakETag)));
                            continue;
                        }

                        _logger.LogInformation("PreconditionFailed: ResourceVersionConflict");
                        results.Add(resourceExt.GetIdentifier(), new DataStoreOperationOutcome(new PreconditionFailedException(string.Format(Core.Resources.ResourceVersionConflict, weakETag.VersionId))));
                        continue;
                    }

                    // There is no previous version of this resource, check validations and then simply call SP to create new version
                    if (existingResource == null)
                    {
                        if (resource.IsDeleted && !keepAllDeleted)
                        {
                            // Don't bother marking the resource as deleted since it already does not exist and there are not any other resources in the batch that are not deleted
                            results.Add(resourceExt.GetIdentifier(), new DataStoreOperationOutcome(outcome: null));
                            continue;
                        }

                        if (eTag.HasValue)
                        {
                            // You can't update a resource with a specified version if the resource does not exist
                            results.Add(resourceExt.GetIdentifier(), new DataStoreOperationOutcome(new ResourceNotFoundException(string.Format(Core.Resources.ResourceNotFoundByIdAndVersion, resource.ResourceTypeName, resource.ResourceId, weakETag.VersionId))));
                            continue;
                        }

                        if (!resourceExt.AllowCreate)
                        {
                            results.Add(resourceExt.GetIdentifier(), new DataStoreOperationOutcome(new MethodNotAllowedException(Core.Resources.ResourceCreationNotAllowed)));
                            continue;
                        }

                        resource.Version = resourceExt.KeepVersion ? resource.Version : InitialVersion;
                        if (resource.Version == InitialVersion)
                        {
                            hasVersionToCompare = true;
                        }

                        resource.IsHistory = setAsHistory;
                    }
                    else
                    {
                        if (resourceExt.CreateOnly && !existingResource.IsDeleted)
                        {
                            _logger.LogInformation("Conflict: ResourceAlreadyExists");
                            results.Add(resourceExt.GetIdentifier(), new DataStoreOperationOutcome(new ResourceConflictException(string.Format(Core.Resources.ResourceAlreadyExists, resource.ResourceTypeName, resource.ResourceId))));
                            continue;
                        }

                        if (resourceExt.RequireETagOnUpdate && !eTag.HasValue)
                        {
                            // This is a versioned update and no version was specified
                            // TODO: Add this to SQL error codes in AB#88286
                            // The backwards compatibility behavior of Stu3 is to return 412 Precondition Failed instead of a 400 Bad Request
                            if (_modelInfoProvider.Version == FhirSpecification.Stu3)
                            {
                                _logger.LogInformation("PreconditionFailed: IfMatchHeaderRequiredForResource");
                                results.Add(resourceExt.GetIdentifier(), new DataStoreOperationOutcome(new PreconditionFailedException(string.Format(Core.Resources.IfMatchHeaderRequiredForResource, resource.ResourceTypeName))));
                                continue;
                            }

                            _logger.LogInformation("BadRequest: IfMatchHeaderRequiredForResource");
                            results.Add(resourceExt.GetIdentifier(), new DataStoreOperationOutcome(new BadRequestException(string.Format(Core.Resources.IfMatchHeaderRequiredForResource, resource.ResourceTypeName))));
                            continue;
                        }

                        if (resource.IsDeleted && existingResource.IsDeleted && !keepAllDeleted)
                        {
                            // Already deleted - don't create a new version
                            results.Add(resourceExt.GetIdentifier(), new DataStoreOperationOutcome(outcome: null));
                            continue;
                        }

                        // Replacing a deleted resource with a live one re-creates it (FHIR R4 HTTP Update: 201 Created).
                        isResurrection = existingResource.IsDeleted && !resource.IsDeleted;

                        // Check if resources are equal if its not a Delete action.
                        // A deleted existing resource must never be short-circuited, otherwise the tombstone would remain.
                        if (!resource.IsDeleted && !existingResource.IsDeleted)
                        {
                            // check if the new resource data is same as existing resource data
                            if (ExistingRawResourceIsEqualToInput(resource.RawResource, existingResource.RawResource, resourceExt.KeepVersion))
                            {
                                _logger.LogInformation("Update operation resulted in no changes for resource {ResourceType}/{ResourceId}.", resource.ResourceTypeName, resource.ResourceId);
                                if (resources.Count == 1)
                                {
                                    AddLongUriWriteWarning(resource);
                                }

                                // Send the existing resource in the response
                                results.Add(resourceExt.GetIdentifier(), new DataStoreOperationOutcome(new UpsertOutcome(existingResource, SaveOutcomeType.Updated)));
                                continue;
                            }
                            else if (!resourceExt.MetaHistory && ChangesAreOnlyInMetadata(resource, existingResource))
                            {
                                _logger.LogInformation("Update operation modified only meta fields for resource {ResourceType}/{ResourceId}.", resource.ResourceTypeName, resource.ResourceId);
                                metaHistory = false;
                            }
                        }

                        existingVersion = int.Parse(existingResource.Version);
                        var versionPlusOne = (existingVersion + 1).ToString(CultureInfo.InvariantCulture);
                        if (!resourceExt.KeepVersion) // version is set on input
                        {
                            resource.Version = versionPlusOne;
                        }

                        // This is not part of the above check to cover the case of importing data in version order.
                        if (resource.Version == versionPlusOne)
                        {
                            hasVersionToCompare = true;
                        }

                        if (int.Parse(resource.Version) < existingVersion || setAsHistory) // is history
                        {
                            resource.IsHistory = true;
                        }
                    }

                    // The URI search index compares only the first IndexedUriMaxLength characters, so two different values of the
                    // same search parameter that share them can't be indexed for one resource. Only the current version is indexed,
                    // so history versions are accepted. Reject the resource with 400.
                    string collidingSearchParameter = resource.IsHistory || resource.IsDeleted ? null : UriSearchParamListRowGenerator.FindCollidingUriSearchParameter(resource);
                    if (collidingSearchParameter != null)
                    {
                        _logger.LogWarning("BadRequest: CollidingUriSearchValues. ResourceType={ResourceType}, SearchParameter={SearchParameter}", resource.ResourceTypeName, collidingSearchParameter);
                        results.Add(resourceExt.GetIdentifier(), new DataStoreOperationOutcome(new BadRequestException(string.Format(CultureInfo.InvariantCulture, Resources.CollidingUriSearchValues, collidingSearchParameter, UriSearchParamListRowGenerator.IndexedUriMaxLength))));

                        // Not stored, so an older version of the same resource later in this batch can become current.
                        prevResourceKey = previousResourceKey;
                        continue;
                    }

                    long surrId;
                    if (!keepLastUpdated || _ignoreInputLastUpdated.IsEnabled(_sqlRetryService))
                    {
                        surrId = transactionId + index;
                        resource.LastModified = surrId.ToLastUpdated();
                        SyncVersionIdAndLastUpdatedInMeta(resource);
                    }
                    else
                    {
                        var surrIdBase = resource.LastModified.ToSurrogateId();
                        surrId = surrIdBase + minSequenceId + index;
                        SyncVersionIdInMeta(resource);
                        singleTransaction = true; // There is no way to rollback until TransactionId is added to Resource table
                    }

                    resource.ResourceSurrogateId = surrId;
                    if (resource.Version != InitialVersion) // Do not begin transaction if all creates
                    {
                        singleTransaction = true;
                    }

                    // exclude resources for search param deletes, as they are handled by reindex
                    if (resourceExt.PendingSearchParameterStatus == null
                        || (resourceExt.PendingSearchParameterStatus.Status != SearchParameterStatus.PendingDelete
                            && resourceExt.PendingSearchParameterStatus.Status != SearchParameterStatus.PendingHardDelete))
                    {
                        mergeWrappersWithVersions.Add((new MergeResourceWrapper(resource, resourceExt.KeepHistory && metaHistory, hasVersionToCompare), resourceExt.KeepVersion, int.Parse(resource.Version), existingVersion));
                    }

                    index++;
                    var saveOutcomeType = resource.Version == InitialVersion || (isResurrection && !resource.IsHistory)
                        ? SaveOutcomeType.Created
                        : SaveOutcomeType.Updated;
                    results.Add(resourceExt.GetIdentifier(), new DataStoreOperationOutcome(new UpsertOutcome(resource, saveOutcomeType)));
                }

                // In case the operation is atomic (i.e., bundle transaction) and there are validation errors, then nothing should be persisted at the database.
                // Instead, the errors should be reported and ensure the operation is atomic.
                if (isBundleTransaction && results.Where(r => !r.Value.IsOperationSuccessful).Any())
                {
                    if (isEnlistedInAmbientShardTransaction)
                    {
                        // Tell the 2PC coordinator to roll back the entire ambient scope (including sibling shards that
                        // already ran MergeResources) and run post-dispose abort cleanups for every allocated transactionId.
                        shardMergeContext.RequestRollback();
                    }

                    return new MergeOutcome(MergeOutcomeFinalState.CompletedWithFailures, results);
                }

                // Resources with input versions (keepVersion=true) might not have hasVersionToCompare set. Fix it here.
                // Resources with keepVersion=true must be in separate call, and not mixed with keepVersion=false ones.
                // Sort them in groups by resource id and order by version.
                // In each group find the smallest version higher then existing
                prevResourceKey = null;
                var notSetInResoureGroup = false;
                foreach (var mergeWrapper in mergeWrappersWithVersions.Where(x => x.KeepVersion && x.ExistingVersion != 0).OrderBy(x => x.Wrapper.ResourceWrapper.ToResourceKey(true)).ThenBy(x => x.ResourceVersion))
                {
                    if (prevResourceKey != mergeWrapper.Wrapper.ResourceWrapper.ToResourceKey(true)) // this should reset flag on each resource id group including first.
                    {
                        notSetInResoureGroup = true;
                    }

                    prevResourceKey = mergeWrapper.Wrapper.ResourceWrapper.ToResourceKey(true);

                    if (notSetInResoureGroup && mergeWrapper.ResourceVersion > mergeWrapper.ExistingVersion)
                    {
                        mergeWrapper.Wrapper.HasVersionToCompare = true;
                        notSetInResoureGroup = false;
                    }
                }

                var pendingStatuses = resources
                    .Where(resource => resource.PendingSearchParameterStatus != null
                        && results.TryGetValue(resource.GetIdentifier(), out var outcome)
                        && outcome.IsOperationSuccessful)
                    .Select(resource => resource.PendingSearchParameterStatus)
                    .ToList();
                if (mergeWrappersWithVersions.Count > 0 || pendingStatuses.Count > 0) // Do not call DB with empty input
                {
                    if (mergeWrappersWithVersions.Count > 0)
                    {
                        await _resourceWrapperFactory.UpdateVectorSearchIndicesAsync(
                            mergeWrappersWithVersions.Select(item => item.Wrapper.ResourceWrapper).ToList(),
                            cancellationToken);
                    }

                    var retries = 0;
                    var timeoutRetries = 0;
                    while (true)
                    {
                        try
                        {
                            await ExecTime(() => MergeResourcesWrapperAsync(transactionId, singleTransaction, mergeWrappersWithVersions.Select(_ => _.Wrapper).ToList(), enlistInTransaction, timeoutRetries, pendingStatuses, cancellationToken, targetSqlRetryService, shardMergeContext), addDatabaseMilliseconds);
                            break;
                        }
                        catch (Exception e)
                        {
                            // Any exception, including one followed by a successful retry, poisons the timing for this operation.
                            addDatabaseMilliseconds?.Invoke(null);

                            retries++;
                            if (!enlistInTransaction && (e.IsRetriable() || (e.IsExecutionTimeout() && timeoutRetries++ < 3)))
                            {
                                _logger.LogWarning(e, $"Error on {nameof(MergeInternalAsync)} retries={{Retries}} timeoutRetries={{TimeoutRetries}}", retries, timeoutRetries);
                                await _sqlRetryService.TryLogEvent(nameof(MergeInternalAsync), "Warn", $"retries={retries} timeoutRetries={timeoutRetries} error={e}", null, cancellationToken);
                                await Task.Delay(5000, GetRetryCancellationToken(shardMergeContext, cancellationToken));
                                continue;
                            }

                            if (singleTransaction && !isEnlistedInAmbientShardTransaction) // if not single SQL transaction, then let TransactionWatchdog to try rolling forward
                            {
                                await targetStoreClient.MergeResourcesCommitTransactionAsync(transactionId, e.Message, cancellationToken);
                            }

                            throw;
                        }
                    }
                }
                else
                {
                    await ExecTime(
                        () => targetStoreClient.MergeResourcesCommitTransactionAsync(
                            transactionId,
                            "0 resources",
                            cancellationToken,
                            disableRetries: isEnlistedInAmbientShardTransaction,
                            applicationName: ambientApplicationName),
                        addDatabaseMilliseconds);
                }

                // If this is not an atomic operations, even if there are unsuccessful results, the operation state will be set as 'Completed'.
                // For atomic operations, reaching this level means that all results are successful.
                return new MergeOutcome(MergeOutcomeFinalState.Completed, results);
            }
            finally
            {
                await heartbeatCancellationSource.CancelAsync();
                await heartbeatTask;
            }
        }

        // The heartbeat is best effort: the watchdog only acts after several missed periods, so one failed heartbeat
        // (for example, a timeout under SQL pressure) is logged and retried rather than failing the write.
        private async Task RunTransactionHeartbeatAsync(SqlStoreClient storeClient, long transactionId, CancellationToken cancellationToken)
        {
            try
            {
                TimeSpan initialDelay = TimeSpan.FromSeconds(RandomNumberGenerator.GetInt32(100) / 100.0 * MergeResourcesTransactionHeartbeatPeriod.TotalSeconds);
                await Task.Delay(initialDelay, cancellationToken);

                while (true)
                {
                    try
                    {
                        await storeClient.MergeResourcesPutTransactionHeartbeatAsync(transactionId, MergeResourcesTransactionHeartbeatPeriod, cancellationToken);
                    }
                    catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                    {
                        _logger.LogWarning(e, $"Error from SQL database on {nameof(SqlStoreClient.MergeResourcesPutTransactionHeartbeatAsync)}");
                    }

                    await Task.Delay(MergeResourcesTransactionHeartbeatPeriod, cancellationToken);
                }
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // SqlClient can report cancellation of an in-flight heartbeat as SqlException.
            }
        }

        internal async Task<(IReadOnlyList<string> Errors, long? DatabaseMilliseconds, IReadOnlyList<OverlongReferenceIdCount> OverlongReferenceIds)> ImportResourcesAsync(IReadOnlyList<ImportResource> resources, ImportMode importMode, bool allowNegativeVersions, bool eventualConsistency, CancellationToken cancellationToken)
        {
            if (resources.Count == 0) // do not go to the database
            {
                return (new List<string>(), 0, Array.Empty<OverlongReferenceIdCount>());
            }

            if (!IsShardingEnabled)
            {
                return await ImportResourcesForShardAsync(resources, importMode, allowNegativeVersions, eventualConsistency, shardMergeContext: null, cancellationToken);
            }

            (IReadOnlyList<ImportResource> controlResources, IReadOnlyList<ImportResource> shardResources) =
                SplitControlDbPinned(resources, r => r.ResourceWrapper.ResourceTypeName);

            IReadOnlyList<ShardBatch<ImportResource>> shardBatches = ShardBatchPartitioner.Partition(
                shardResources,
                r => r.ResourceWrapper.ResourceId,
                _shardRouter);

            var shardResults = new List<(IReadOnlyList<string> Errors, long? DatabaseMilliseconds, IReadOnlyList<OverlongReferenceIdCount> OverlongReferenceIds)>();
            if (controlResources.Count > 0)
            {
                // SearchParameter resources are pinned to the Control DB (see MergeAsync).
                shardResults.Add(await ImportResourcesForShardAsync(controlResources, importMode, allowNegativeVersions, eventualConsistency, shardMergeContext: null, cancellationToken));
            }

            if (shardBatches.Count > 0)
            {
                var outerMaxRetries = GetImportMaxRetries(resources, importMode);
                var outerRetries = 0;
                while (true)
                {
                    try
                    {
                        shardResults.AddRange(
                            await _shardedMergeCoordinator.ExecuteAsync(
                                shardBatches,
                                (batch, context, ct) => ImportResourcesForShardAsync(batch.Items, importMode, allowNegativeVersions, eventualConsistency, context, ct),
                                cancellationToken));
                        break;
                    }
                    catch (ShardedOperationException<(IReadOnlyList<string> Errors, long? DatabaseMilliseconds, IReadOnlyList<OverlongReferenceIdCount> OverlongReferenceIds)> ex)
                    {
                        // Rethrow the original failure so the import job classifies it exactly as in non-sharded mode.
                        // Committed shards stay committed; a rerun reports their resources as already existing.
                        _logger.LogError(
                            ex.InnerException,
                            "Sharded import partially failed. CommittedShards={CommittedShards} FailedShards={FailedShards}",
                            string.Join(",", ex.CompletedResults.Keys.Order()),
                            string.Join(",", ex.Failures.Keys.Order()));
                        ExceptionDispatchInfo.Throw(ex.InnerException);
                    }
                    catch (Exception e) when (_shardedMergeCoordinator.UsesAmbientTransaction && shardBatches.Count > 1 && Transaction.Current == null)
                    {
                        var sqlEx = (e is SqlException ? e : e.InnerException) as SqlException;
                        if (sqlEx != null && sqlEx.Number == FhirSqlErrorCodes.MergeResourcesConcurrentCallsIsAboveOptimal)
                        {
                            var delayMs = RandomNumberGenerator.GetInt32(1000, 5000);
                            _logger.LogWarning(e, $"Throttling detected on {nameof(ImportResourcesAsync)}, backing off for {{DelayMs}}ms resources={{Resources}}", delayMs, resources.Count);
                            await Task.Delay(delayMs, cancellationToken);
                            continue;
                        }

                        if (sqlEx != null && (sqlEx.Number == SqlErrorCodes.Conflict || sqlEx.Number == FhirSqlErrorCodes.SurrogateIdCollision) && outerRetries++ < outerMaxRetries)
                        {
                            _logger.LogWarning(e, $"Error on {nameof(ImportResourcesAsync)} retries={{Retries}} resources={{Resources}} error={{SqlErrorCode}}", outerRetries, resources.Count, sqlEx.Number);
                            await Task.Delay(outerRetries > 3 ? 10 : 1000, cancellationToken);
                            continue;
                        }

                        // A cross-shard deadlock is invisible to each shard's deadlock detector, so it only ends when the
                        // distributed transaction times out. The whole 2PC batch rolled back, so it is safe to rerun it.
                        if (IsAbortedDistributedTransaction(e) && !cancellationToken.IsCancellationRequested && outerRetries++ < outerMaxRetries)
                        {
                            var delayMs = RandomNumberGenerator.GetInt32(100, 2000);
                            _logger.LogWarning(e, $"Aborted cross-shard transaction on {nameof(ImportResourcesAsync)}, retrying retries={{Retries}} resources={{Resources}} delayMs={{DelayMs}}", outerRetries, resources.Count, delayMs);
                            await Task.Delay(delayMs, cancellationToken);
                            continue;
                        }

                        throw;
                    }
                }
            }

            if (shardResults.Count == 1)
            {
                return shardResults[0];
            }

            var combinedErrors = new List<string>();
            var combinedOverlongReferenceIds = new List<OverlongReferenceIdCount>();
            long? maxDatabaseMilliseconds = 0;

            foreach (var shardResult in shardResults)
            {
                combinedErrors.AddRange(shardResult.Errors);
                OverlongReferenceIdCount.Merge(combinedOverlongReferenceIds, shardResult.OverlongReferenceIds);

                if (maxDatabaseMilliseconds.HasValue)
                {
                    if (shardResult.DatabaseMilliseconds.HasValue)
                    {
                        maxDatabaseMilliseconds = Math.Max(maxDatabaseMilliseconds.Value, shardResult.DatabaseMilliseconds.Value);
                    }
                    else
                    {
                        maxDatabaseMilliseconds = null;
                    }
                }
            }

            return (combinedErrors, maxDatabaseMilliseconds, combinedOverlongReferenceIds);
        }

        /// <summary>
        /// Returns true when an Elastic 2PC batch failed because the distributed transaction was aborted
        /// (timeout, MS DTC cancellation, deadlock or lock timeout) rather than because of the data itself.
        /// </summary>
        internal static bool IsAbortedDistributedTransaction(Exception exception)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is TransactionAbortedException)
                {
                    return true;
                }

                if (current is SqlException sqlException
                    && (sqlException.Number == FhirSqlErrorCodes.DistributedTransactionCancelled
                        || sqlException.Number == FhirSqlErrorCodes.Deadlock
                        || sqlException.Number == FhirSqlErrorCodes.LockTimeout
                        || sqlException.Number == FhirSqlErrorCodes.ExecutionTimeout))
                {
                    return true;
                }
            }

            return false;
        }

        private static int GetImportMaxRetries(IReadOnlyList<ImportResource> resources, ImportMode importMode)
        {
            return importMode == ImportMode.IncrementalLoad && resources.Any(_ => _.KeepLastUpdated) ? 80000 / resources.Count : 30; // 80K is id sequence rollover
        }

        private async Task<(IReadOnlyList<string> Errors, long? DatabaseMilliseconds, IReadOnlyList<OverlongReferenceIdCount> OverlongReferenceIds)> ImportResourcesForShardAsync(IReadOnlyList<ImportResource> resources, ImportMode importMode, bool allowNegativeVersions, bool eventualConsistency, ShardMergeContext shardMergeContext, CancellationToken cancellationToken)
        {
            SqlStoreClient targetStoreClient = shardMergeContext != null ? GetStoreClientForShard(shardMergeContext.ShardId) : _sqlStoreClient;
            bool isEnlistedInAmbientTransaction = shardMergeContext?.EnlistInAmbientTransaction == true;
            string ambientApplicationName = isEnlistedInAmbientTransaction ? MergeApplicationName : null;
            long? databaseMilliseconds = 0;
            var rejectedCollisions = new List<ImportResource>();
            (List<ImportResource> Loaded, List<ImportResource> Conflicts) results;
            var maxRetries = GetImportMaxRetries(resources, importMode);
            var retries = 0;
            while (true)
            {
                try
                {
                    results = await ImportResourcesInternalAsync(retries == 0);
                    break;
                }
                catch (Exception e)
                {
                    databaseMilliseconds = null; // do not report a partial/inflated duration on exception
                    var sqlEx = (e is SqlException ? e : e.InnerException) as SqlException;
                    if (!isEnlistedInAmbientTransaction && sqlEx != null && sqlEx.Number == FhirSqlErrorCodes.MergeResourcesConcurrentCallsIsAboveOptimal)
                    {
                        var delayMs = RandomNumberGenerator.GetInt32(1000, 5000);
                        _logger.LogWarning(e, $"Throttling detected on {nameof(ImportResourcesInternalAsync)}, backing off for {{DelayMs}}ms resources={{Resources}}", delayMs, resources.Count);
                        await Task.Delay(delayMs, GetRetryCancellationToken(shardMergeContext, cancellationToken));
                        continue;
                    }

                    if (!isEnlistedInAmbientTransaction && sqlEx != null && (sqlEx.Number == SqlErrorCodes.Conflict || sqlEx.Number == FhirSqlErrorCodes.SurrogateIdCollision) && retries++ < maxRetries)
                    {
                        _logger.LogWarning(e, $"Error on {nameof(ImportResourcesInternalAsync)} retries={{Retries}} resources={{Resources}} error={{SqlErrorCode}}", retries, resources.Count, sqlEx.Number);
                        await Task.Delay(retries > 3 ? 10 : 1000, GetRetryCancellationToken(shardMergeContext, cancellationToken)); // if >3 assume that it is id generation problem
                        continue;
                    }

                    _logger.LogError(e, $"Error on {nameof(ImportResourcesInternalAsync)} retries={{Retries}} resources={{Resources}}", retries, resources.Count);
                    await StoreClient.TryLogEvent(nameof(ImportResourcesInternalAsync), "Error", $"retries={retries} resources={resources.Count} error={e}", null, cancellationToken);

                    throw;
                }
            }

            var dups = resources.Except(results.Loaded).Except(results.Conflicts).Except(rejectedCollisions)?.ToList();

            // Only loaded current versions are indexed, so only they count as affected by truncated reference ids.
            var overlongReferenceIds = new List<OverlongReferenceIdCount>();
            foreach (ImportResource resource in results.Loaded)
            {
                OverlongReferenceIdCount.Add(overlongReferenceIds, resource.ResourceWrapper);
            }

            return (GetCollisionErrors().Concat(GetErrors(dups, results.Conflicts)).ToList(), databaseMilliseconds, overlongReferenceIds);

            List<string> GetCollisionErrors()
            {
                if (rejectedCollisions.Count > 0)
                {
                    _logger.LogWarning("Import rejected {Count} resource(s) with URI search values that are identical in their first {IndexedLength} characters.", rejectedCollisions.Count, UriSearchParamListRowGenerator.IndexedUriMaxLength);
                }

                return rejectedCollisions
                    .Select(resource => _importErrorSerializer.Serialize(
                        resource.Index,
                        string.Format(CultureInfo.InvariantCulture, Resources.FailedToImportCollidingUriSearchValues, UriSearchParamListRowGenerator.FindCollidingUriSearchParameter(resource.ResourceWrapper), UriSearchParamListRowGenerator.IndexedUriMaxLength, resource.ResourceWrapper.ResourceId, resource.Index),
                        resource.Offset))
                    .ToList();
            }

            List<string> GetErrors(IReadOnlyCollection<ImportResource> dups, IReadOnlyCollection<ImportResource> conflicts)
            {
                var errors = new List<string>();
                foreach (var resource in dups)
                {
                    errors.Add(_importErrorSerializer.Serialize(resource.Index, string.Format(Resources.FailedToImportDuplicate, resource.ResourceWrapper.ResourceId, resource.Index), resource.Offset));
                }

                foreach (var resource in conflicts)
                {
                    errors.Add(_importErrorSerializer.Serialize(resource.Index, string.Format(Resources.FailedToImportConflictingVersion, resource.ResourceWrapper.ResourceId, resource.Index), resource.Offset));
                }

                return errors;
            }

            async Task<(List<ImportResource> Loaded, List<ImportResource> Conflicts)> ImportResourcesInternalAsync(bool useReplicasForReads)
            {
                rejectedCollisions.Clear();
                var loaded = new List<ImportResource>();
                var conflicts = new List<ImportResource>();
                if (importMode == ImportMode.InitialLoad)
                {
                    var inputsDedupped = resources.GroupBy(_ => _.ResourceWrapper.ToResourceKey(true)).Select(_ => _.OrderBy(_ => _.ResourceWrapper.LastModified).First()).ToList();
                    var current = new HashSet<ResourceKey>((await ExecTime(() => GetForShardAsync(inputsDedupped.Select(_ => _.ResourceWrapper.ToResourceKey(true)).ToList(), false, true, shardMergeContext, cancellationToken), ms => databaseMilliseconds += ms)).Select(_ => _.ToResourceKey(true)));

                    loaded.AddRange(inputsDedupped.Where(i => !current.TryGetValue(i.ResourceWrapper.ToResourceKey(true), out _)));
                    await Merge(loaded, false, useReplicasForReads);
                }
                else if (importMode == ImportMode.IncrementalLoad)
                {
                    if (_ignoreInputVersion.IsEnabled(_sqlRetryService))
                    {
                        foreach (var resource in resources)
                        {
                            resource.KeepVersion = false;
                            ReplaceVersionId(resource.ResourceWrapper, InitialVersion);
                        }
                    }

                    // Dedup by last updated - take first version for single last updated, prefer large version.
                    // for records without explicit last updated dedup on resource id only.
                    // Note: Surrogate id on ResourceWrapper remains 0 at this point.
                    var inputsDedupped = resources
                        .GroupBy(_ => new ResourceDateKey(
                                             _model.GetResourceTypeId(_.ResourceWrapper.ResourceTypeName),
                                             _.ResourceWrapper.ResourceId,
                                             _.KeepLastUpdated ? _.ResourceWrapper.LastModified.ToSurrogateId() : 0,
                                             null))
                        .Select(_ => _.OrderByDescending(_ => _.ResourceWrapper.Version).First())
                        .ToList();

                    // Dedup on lastUpdated against database
                    var matchedOnLastUpdated =
                        (await ExecTime(() => targetStoreClient.GetResourceVersionsAsync(inputsDedupped.Where(_ => _.KeepLastUpdated).Select(_ => _.ResourceWrapper.ToResourceDateKey(_model.GetResourceTypeId, true)).ToList(), _compressedRawResourceConverter.ReadCompressedRawResource, cancellationToken, disableRetries: isEnlistedInAmbientTransaction, applicationName: ambientApplicationName), ms => databaseMilliseconds += ms))
                            .Where(_ => _.Key.VersionId == "0")
                            .ToDictionary(_ => new ResourceDateKey(_.Key.ResourceTypeId, _.Key.Id, _.Key.ResourceSurrogateId, null), _ => _);
                    var fullyDedupped = new List<ImportResource>();
                    foreach (var input in inputsDedupped)
                    {
                        if (matchedOnLastUpdated.TryGetValue(input.ResourceWrapper.ToResourceDateKey(_model.GetResourceTypeId, ignoreVersion: true), out var existing))
                        {
                            if (((input.KeepVersion && input.ResourceWrapper.Version == existing.Matched.Version) || !input.KeepVersion)
                                && ExistingRawResourceIsEqualToInput(input.ResourceWrapper.RawResource, existing.Matched.RawResource, false))
                            {
                                loaded.Add(input);
                            }
                            else
                            {
                                conflicts.Add(input);
                            }
                        }
                        else
                        {
                            fullyDedupped.Add(input);
                        }
                    }

                    // make sure that data with explicit and default last updated are merged separately
                    await MergeVersioned(fullyDedupped.Where(_ => _.KeepVersion).ToList(), useReplicasForReads); // if keep version is true, keep last updated is true too.

                    await MergeUnversioned(fullyDedupped.Where(_ => _.KeepLastUpdated && !_.KeepVersion).ToList(), true, useReplicasForReads);

                    await MergeUnversioned(fullyDedupped.Where(_ => !_.KeepLastUpdated && !_.KeepVersion).ToList(), false, useReplicasForReads);
                }

                loaded.RemoveAll(rejectedCollisions.Contains);
                return (loaded, conflicts);

                List<ImportResource> RemoveVersionOutOfSyncWithLastUpdatedConflicts(IEnumerable<ImportResource> inputs)
                {
                    // Remove conflicts where versions and last updated are out of order
                    ResourceKey prevResourceKey = null;
                    var prevVersion = int.MaxValue;
                    var inputsWithVersion = new List<ImportResource>();
                    foreach (var input in inputs.OrderBy(_ => _.ResourceWrapper.ToResourceKey(true)).ThenByDescending(_ => _.ResourceWrapper.LastModified))
                    {
                        if (prevResourceKey != input.ResourceWrapper.ToResourceKey(true))
                        {
                            prevVersion = int.MaxValue;
                        }

                        var inputVersion = int.Parse(input.ResourceWrapper.Version);
                        if (inputVersion < 0) // negatives shoud not participate in this logic
                        {
                            if (allowNegativeVersions)
                            {
                                inputsWithVersion.Add(input);
                            }
                            else
                            {
                                conflicts.Add(input);
                            }

                            continue;
                        }

                        if (inputVersion >= prevVersion)
                        {
                            conflicts.Add(input);
                        }
                        else
                        {
                            inputsWithVersion.Add(input);
                        }

                        prevResourceKey = input.ResourceWrapper.ToResourceKey(true);
                        prevVersion = inputVersion;
                    }

                    return inputsWithVersion;
                }

                async Task MergeVersioned(List<ImportResource> inputs, bool useReplicasForReads)
                {
                    // Dedup by version via ToResourceKey - prefer latest dates.
                    var inputsWithVersionTemp = inputs.GroupBy(_ => _.ResourceWrapper.ToResourceKey()).Select(_ => _.OrderByDescending(_ => _.ResourceWrapper.LastModified).First());

                    var inputsWithVersion = RemoveVersionOutOfSyncWithLastUpdatedConflicts(inputsWithVersionTemp);

                    // Search the db for versions that match the import resources with version so we can filter duplicates from the import.
                    var versionsInDb = (await ExecTime(() => GetForShardAsync(inputsWithVersion.Select(_ => _.ResourceWrapper.ToResourceKey()).ToList(), false, true, shardMergeContext, cancellationToken), ms => databaseMilliseconds += ms)).ToDictionary(_ => _.ToResourceKey(), _ => _);

                    // If resources are identical consider already loaded. We should compare both last updated and raw resource
                    // if dates or raw resource do not match consider as conflict
                    var loadCandidates = new List<ImportResource>();
                    foreach (var input in inputsWithVersion)
                    {
                        if (versionsInDb.TryGetValue(input.ResourceWrapper.ToResourceKey(), out var versionInDb))
                        {
                            conflicts.Add(input); // Ckecks on lastUpdated were already run above.
                        }
                        else
                        {
                            loadCandidates.Add(input);
                        }
                    }

                    // check whether input last updated and version are in sync with the database. skip for negatives.
                    var loadCandidatesWithIntVersion = loadCandidates.Select(_ => new { Resource = _, IntVersion = int.Parse(_.ResourceWrapper.Version) }).ToList();
                    var toBeLoaded = loadCandidatesWithIntVersion.Where(_ => _.IntVersion < 0).ToList();
                    var currentInDb = (await ExecTime(() => GetForShardAsync(loadCandidatesWithIntVersion.Where(_ => _.IntVersion > 0).Select(_ => _.Resource.ResourceWrapper.ToResourceKey(true)).Distinct().ToList(), false, true, shardMergeContext, cancellationToken), ms => databaseMilliseconds += ms)).ToDictionary(_ => _.ToResourceKey(true), _ => new { Resource = _, IntVersion = int.Parse(_.Version) });
                    foreach (var input in loadCandidatesWithIntVersion.Where(_ => _.IntVersion > 0))
                    {
                        if (currentInDb.TryGetValue(input.Resource.ResourceWrapper.ToResourceKey(true), out var inDb)
                            && ((inDb.Resource.LastModified > input.Resource.ResourceWrapper.LastModified && inDb.IntVersion < input.IntVersion)
                                || (inDb.Resource.LastModified < input.Resource.ResourceWrapper.LastModified && inDb.IntVersion > input.IntVersion)))
                        {
                            conflicts.Add(input.Resource); // version and last updated are not aligned
                        }
                        else
                        {
                            toBeLoaded.Add(input);
                        }
                    }

                    // Import resource versions that don't exist in the db.
                    // Sorting is used in merge to set isHistory - don't change it without updating that method!
                    // negative versions should be last
                    await Merge(toBeLoaded.OrderBy(_ => _.Resource.ResourceWrapper.ResourceId).ThenBy(_ => _.IntVersion < 0).ThenByDescending(_ => _.Resource.ResourceWrapper.LastModified).Select(_ => _.Resource), true, useReplicasForReads);
                    loaded.AddRange(toBeLoaded.Select(_ => _.Resource));
                }

                async Task MergeUnversioned(List<ImportResource> inputs, bool keepLastUpdated, bool useReplicasForReads)
                {
                    // Check curent version in the database.
                    var currentInDb = (await ExecTime(() => GetForShardAsync(inputs.Select(_ => _.ResourceWrapper.ToResourceKey(true)).Distinct().ToList(), false, true, shardMergeContext, cancellationToken), ms => databaseMilliseconds += ms)).ToDictionary(_ => _.ToResourceKey(true), _ => _);

                    // If last updated on input resource is below current, then need to check the "fit".
                    var inputsNoVersionForCheck = new List<ImportResource>();
                    foreach (var input in inputs)
                    {
                        // Include inputs only with explicit lastUpdated (input.KeepLastUpdated = true)
                        if (currentInDb.TryGetValue(input.ResourceWrapper.ToResourceKey(true), out var current) && input.KeepLastUpdated && input.ResourceWrapper.LastModified < current.LastModified)
                        {
                            inputsNoVersionForCheck.Add(input);
                        }
                    }

                    // Ensure that the imported resources can "fit" in the db. We want to keep versionId alinged to lastUpdated and sequential if possible.
                    // Note: surrogate id is populated from last updated by ToResourceDateKey(), therefore we can trust this value as part of dictionary key.
                    var versionSlots = (await ExecTime(() => targetStoreClient.GetResourceVersionsAsync(inputsNoVersionForCheck.Select(_ => _.ResourceWrapper.ToResourceDateKey(_model.GetResourceTypeId, true)).ToList(), _compressedRawResourceConverter.ReadCompressedRawResource, cancellationToken, disableRetries: isEnlistedInAmbientTransaction, applicationName: ambientApplicationName), ms => databaseMilliseconds += ms)).ToDictionary(_ => new ResourceDateKey(_.Key.ResourceTypeId, _.Key.Id, _.Key.ResourceSurrogateId, null), _ => _);
                    foreach (var input in inputsNoVersionForCheck.OrderBy(_ => _.ResourceWrapper.ToResourceKey(true)).ThenByDescending(_ => _.ResourceWrapper.LastModified))
                    {
                        var resourceDateKey = input.ResourceWrapper.ToResourceDateKey(_model.GetResourceTypeId, true);
                        versionSlots.TryGetValue(resourceDateKey, out var existing);
                        input.KeepVersion = true;
                        var versionIdInt = int.Parse(existing.Key.VersionId);
                        if (versionIdInt == 0) // though this check was done above, racing conditions can stil lead to extra matches
                        {
                            if (ExistingRawResourceIsEqualToInput(input.ResourceWrapper.RawResource, existing.Matched.RawResource, false))
                            {
                                loaded.Add(input);
                            }
                            else
                            {
                                conflicts.Add(input);
                            }
                        }
                        else if (versionIdInt > 0)
                        {
                            input.ResourceWrapper.Version = existing.Key.VersionId;
                        }
                        else
                        {
                            if (allowNegativeVersions)
                            {
                                input.ResourceWrapper.Version = existing.Key.VersionId;
                            }
                            else
                            {
                                conflicts.Add(input); // no version slot available and negative versions are not allowed
                            }
                        }
                    }

                    var inputNoConflict = inputs.Except(conflicts).Except(loaded);

                    // Make sure that version is incremented taking into account current state in the database.
                    ResourceKey prevResourceKey = null;
                    var version = 0;
                    foreach (var input in inputNoConflict.Where(_ => _.KeepLastUpdated && !_.KeepVersion).OrderBy(_ => _.ResourceWrapper.ToResourceKey(true)).ThenBy(_ => _.ResourceWrapper.LastModified))
                    {
                        if (prevResourceKey != input.ResourceWrapper.ToResourceKey(true))
                        {
                            version = currentInDb.TryGetValue(input.ResourceWrapper.ToResourceKey(true), out var current) ? int.Parse(current.Version) : 0;
                        }

                        input.ResourceWrapper.Version = (++version).ToString();
                        input.KeepVersion = true;
                        prevResourceKey = input.ResourceWrapper.ToResourceKey(true);
                    }

                    // Finally merge the resources to the db.
                    await Merge(inputNoConflict.OrderBy(_ => _.ResourceWrapper.ToResourceKey(true)).ThenByDescending(_ => int.Parse(_.ResourceWrapper.Version)), keepLastUpdated, useReplicasForReads);
                    loaded.AddRange(inputNoConflict);
                }
            }

            async Task Merge(IEnumerable<ImportResource> resources, bool keepLastUpdated, bool useReplicasForReads)
            {
                var inputResources = resources.ToList();
                var input = inputResources.Select(_ => new ResourceWrapperOperation(_.ResourceWrapper, true, true, null, false, _.KeepVersion, null)).ToList();
                MergeOutcome outcome = await MergeInternalAsync(
                    input,
                    keepLastUpdated,
                    true,
                    isEnlistedInAmbientTransaction,
                    !isEnlistedInAmbientTransaction && useReplicasForReads,
                    eventualConsistency,
                    false,
                    cancellationToken,
                    elapsed => databaseMilliseconds += elapsed,
                    shardMergeContext);

                // Current versions whose URI search values can't be told apart by the index are rejected by the merge.
                for (int i = 0; i < input.Count; i++)
                {
                    if (outcome.Results.TryGetValue(input[i].GetIdentifier(), out DataStoreOperationOutcome result) && result.Exception is BadRequestException)
                    {
                        rejectedCollisions.Add(inputResources[i]);
                    }
                }
            }
        }

        internal async Task MergeResourcesWrapperAsync(long transactionId, bool singleTransaction, IReadOnlyList<MergeResourceWrapper> mergeWrappers, bool enlistInTransaction, int timeoutRetries, IReadOnlyList<ResourceSearchParameterStatus> pendingStatuses, CancellationToken cancellationToken, ISqlRetryService shardSqlRetryService = null, ShardMergeContext shardMergeContext = null)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                using var cmd = new SqlCommand();
                //// Do not use auto generated tvp generator as it does not allow to skip compartment tvp and paramters with default values
                cmd.CommandType = CommandType.StoredProcedure;

                if (pendingStatuses?.Count > 0)
                {
                    cmd.CommandText = "dbo.MergeResourcesAndSearchParams";
                    new SearchParamListTableValuedParameterDefinition("@SearchParams").AddParameter(cmd.Parameters, new SearchParamListRowGenerator().GenerateRows(pendingStatuses));
                }
                else
                {
                    cmd.CommandText = "dbo.MergeResources";
                    cmd.Parameters.AddWithValue("@SingleTransaction", singleTransaction);
                }

                cmd.Parameters.AddWithValue("@IsResourceChangeCaptureEnabled", _coreFeatures.SupportsResourceChangeCapture);
                cmd.Parameters.AddWithValue("@TransactionId", transactionId);

                new ResourceListTableValuedParameterDefinition("@Resources").AddParameter(cmd.Parameters, new ResourceListRowGenerator(_model, _compressedRawResourceConverter).GenerateRows(mergeWrappers));
                new ResourceWriteClaimListTableValuedParameterDefinition("@ResourceWriteClaims").AddParameter(cmd.Parameters, new ResourceWriteClaimListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                ReferenceSearchParamListRowGenerator.LogTruncatedReferences(mergeWrappers, _model.ResourceIdPolicy.MaxLength, _logger);
                new ReferenceSearchParamListTableValuedParameterDefinition("@ReferenceSearchParams").AddParameter(cmd.Parameters, new ReferenceSearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenSearchParamListTableValuedParameterDefinition("@TokenSearchParams").AddParameter(cmd.Parameters, new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenTextListTableValuedParameterDefinition("@TokenTexts").AddParameter(cmd.Parameters, new TokenTextListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new StringSearchParamListTableValuedParameterDefinition("@StringSearchParams").AddParameter(cmd.Parameters, new StringSearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                UriSearchParamListRowGenerator.LogTruncatedUris(mergeWrappers, _logger);
                AddLongUriWriteWarning(mergeWrappers);
                new UriSearchParamListTableValuedParameterDefinition("@UriSearchParams").AddParameter(cmd.Parameters, new UriSearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new NumberSearchParamListTableValuedParameterDefinition("@NumberSearchParams").AddParameter(cmd.Parameters, new NumberSearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new QuantitySearchParamListTableValuedParameterDefinition("@QuantitySearchParams").AddParameter(cmd.Parameters, new QuantitySearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new DateTimeSearchParamListTableValuedParameterDefinition("@DateTimeSearchParms").AddParameter(cmd.Parameters, new DateTimeSearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                if (_schemaInformation.Current >= SchemaVersionConstants.VectorSearchVersion)
                {
                    new VectorSearchParamListTableValuedParameterDefinition("@VectorSearchParams").AddParameter(cmd.Parameters, new VectorSearchParamListRowGenerator(_model, _compressedRawResourceConverter).GenerateRows(mergeWrappers));
                }

                new ReferenceTokenCompositeSearchParamListTableValuedParameterDefinition("@ReferenceTokenCompositeSearchParams").AddParameter(cmd.Parameters, new ReferenceTokenCompositeSearchParamListRowGenerator(_model, new ReferenceSearchParamListRowGenerator(_model, _searchParameterTypeMap), new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap), _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenTokenCompositeSearchParamListTableValuedParameterDefinition("@TokenTokenCompositeSearchParams").AddParameter(cmd.Parameters, new TokenTokenCompositeSearchParamListRowGenerator(_model, new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap), _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenDateTimeCompositeSearchParamListTableValuedParameterDefinition("@TokenDateTimeCompositeSearchParams").AddParameter(cmd.Parameters, new TokenDateTimeCompositeSearchParamListRowGenerator(_model, new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap), new DateTimeSearchParamListRowGenerator(_model, _searchParameterTypeMap), _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenQuantityCompositeSearchParamListTableValuedParameterDefinition("@TokenQuantityCompositeSearchParams").AddParameter(cmd.Parameters, new TokenQuantityCompositeSearchParamListRowGenerator(_model, new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap), new QuantitySearchParamListRowGenerator(_model, _searchParameterTypeMap), _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenStringCompositeSearchParamListTableValuedParameterDefinition("@TokenStringCompositeSearchParams").AddParameter(cmd.Parameters, new TokenStringCompositeSearchParamListRowGenerator(_model, new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap), new StringSearchParamListRowGenerator(_model, _searchParameterTypeMap), _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenNumberNumberCompositeSearchParamListTableValuedParameterDefinition("@TokenNumberNumberCompositeSearchParams").AddParameter(cmd.Parameters, new TokenNumberNumberCompositeSearchParamListRowGenerator(_model, new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap), new NumberSearchParamListRowGenerator(_model, _searchParameterTypeMap), _searchParameterTypeMap).GenerateRows(mergeWrappers));
                var commandTimeout = 300 + (int)(3600.0 / 10000 * (timeoutRetries + 1) * mergeWrappers.Count);
                cmd.CommandTimeout = commandTimeout;

                ISqlRetryService effectiveSqlRetryService = shardSqlRetryService ?? _sqlRetryService;

                if (shardMergeContext != null)
                {
                    await cmd.ExecuteNonQueryAsync(effectiveSqlRetryService, _logger, cancellationToken, disableRetries: true, applicationName: MergeApplicationName);
                }
                else if (enlistInTransaction && _sqlTransactionHandler.SqlTransactionScope != null)
                {
                    using var conn = await _sqlConnectionWrapperFactory.ObtainSqlConnectionWrapperAsync(cancellationToken, enlistInTransaction);
                    cmd.Connection = conn.SqlConnection;
                    cmd.Transaction = conn.SqlTransaction;
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }
                else
                {
                    await cmd.ExecuteNonQueryAsync(effectiveSqlRetryService, _logger, cancellationToken, disableRetries: true, applicationName: MergeApplicationName);
                }

                _logger.LogInformation($"MergeResourcesWrapperAsync: resources={mergeWrappers.Count}, searchParams={pendingStatuses?.Count ?? 0} transactionId={transactionId}, singleTransaction={singleTransaction}, enlistInTran={enlistInTransaction}, commandTimeout={commandTimeout}, elapsed={sw.Elapsed.TotalMilliseconds} ms.");
            }
            catch (SqlDecimalValueOutOfRangeException)
            {
                _logger.LogWarning("One or more resources in the request contain search parameter values that exceed the SQL DECIMAL(36,18) limit used for search indexing.");
                throw new BadRequestException("One or more resources in the request contain search parameter values that exceed the SQL DECIMAL(36,18) limit used for search indexing.");
            }
        }

        private void SetAndClearPendingSearchParameterStatus(ResourceWrapperOperation resource)
        {
            if (_requestContextAccessor?.RequestContext?.Properties?.TryGetValue(SearchParameterRequestContextPropertyNames.PendingStatus, out object value) == true)
            {
                resource.PendingSearchParameterStatus = (ResourceSearchParameterStatus)value;
                _requestContextAccessor.RequestContext.Properties.Remove(SearchParameterRequestContextPropertyNames.PendingStatus);
                _logger.LogInformation($"SetAndClearPendingSearchParameterStatus: uri={resource.PendingSearchParameterStatus.Uri} status={resource.PendingSearchParameterStatus.Status} previousUri={resource.PendingSearchParameterStatus.PreviousUri}");
            }
        }

        public async Task<UpsertOutcome> UpsertAsync(ResourceWrapperOperation resource, CancellationToken cancellationToken)
        {
            bool isBundleParallelOperation =
                resource.BundleResourceContext != null &&
                resource.BundleResourceContext.IsParallelBundle;

            bool isBundleTransaction =
                resource.BundleResourceContext != null &&
                resource.BundleResourceContext.IsTransactionalBundle;

            // Extract pending statuses now so they are merged with the resource.
            // This is applicable for any bundle types.
            SetAndClearPendingSearchParameterStatus(resource);

            if (isBundleParallelOperation)
            {
                // Parallel operations:
                // - EnlistTransaction: should be always false, and rely on SQL transactions.
                IBundleOrchestratorOperation bundleOperation = _bundleOrchestrator.GetOperation(resource.BundleResourceContext.BundleOperationId);
                return await bundleOperation.AppendResourceAsync(resource, this, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Sequential operations:
                // - EnlistTransaction: set to true only in sequential transaction bundles (as they rely on C# transactions). Standalone operations should not enlist transactions (as they rely on SQL transactions).
                MergeOptions mergeOptions = new MergeOptions(
                    enlistTransaction: isBundleTransaction,
                    isBundleTransaction: isBundleTransaction);
                var mergeOutcome = await MergeAsync(new[] { resource }, mergeOptions, cancellationToken);
                DataStoreOperationOutcome dataStoreOperationOutcome = mergeOutcome.Results.First().Value;

                if (dataStoreOperationOutcome.IsOperationSuccessful)
                {
                    return dataStoreOperationOutcome.UpsertOutcome;
                }
                else
                {
                    throw dataStoreOperationOutcome.Exception;
                }
            }
        }

        public async Task<IReadOnlyList<ResourceWrapper>> GetAsync(IReadOnlyList<ResourceKey> keys, CancellationToken cancellationToken)
        {
            return await GetAsync(keys, false, true, cancellationToken); // do not return invisible records in public interface
        }

        private async Task<IReadOnlyList<ResourceWrapper>> GetAsync(IReadOnlyList<ResourceKey> keys, bool includeInvisible, bool isReadOnly, CancellationToken cancellationToken)
        {
            if (!IsShardingEnabled)
            {
                return await _sqlStoreClient.GetAsync(keys, _model.GetResourceTypeId, _compressedRawResourceConverter.ReadCompressedRawResource, _model.GetResourceTypeName, isReadOnly, cancellationToken, includeInvisible);
            }

            if (keys == null || keys.Count == 0)
            {
                return Array.Empty<ResourceWrapper>();
            }

            if (keys.Count == 1)
            {
                return await GetStoreClientForKey(keys[0]).GetAsync(keys, _model.GetResourceTypeId, _compressedRawResourceConverter.ReadCompressedRawResource, _model.GetResourceTypeName, isReadOnly, cancellationToken, includeInvisible);
            }

            (IReadOnlyList<ResourceKey> controlKeys, IReadOnlyList<ResourceKey> shardKeys) = SplitControlDbPinned(keys, k => k.ResourceType);
            IReadOnlyList<ShardBatch<ResourceKey>> shardBatches = ShardBatchPartitioner.Partition(shardKeys, k => k.Id, _shardRouter);
            if (shardBatches.Count == 1 && controlKeys.Count == 0)
            {
                return await GetStoreClientForShard(shardBatches[0].ShardId).GetAsync(shardBatches[0].Items, _model.GetResourceTypeId, _compressedRawResourceConverter.ReadCompressedRawResource, _model.GetResourceTypeName, isReadOnly, cancellationToken, includeInvisible);
            }

            var tasks = new List<Task<IReadOnlyList<ResourceWrapper>>>(shardBatches.Count + 1);
            if (controlKeys.Count > 0)
            {
                tasks.Add(_sqlStoreClient.GetAsync(controlKeys, _model.GetResourceTypeId, _compressedRawResourceConverter.ReadCompressedRawResource, _model.GetResourceTypeName, isReadOnly, cancellationToken, includeInvisible));
            }

            foreach (ShardBatch<ResourceKey> batch in shardBatches)
            {
                tasks.Add(GetStoreClientForShard(batch.ShardId).GetAsync(batch.Items, _model.GetResourceTypeId, _compressedRawResourceConverter.ReadCompressedRawResource, _model.GetResourceTypeName, isReadOnly, cancellationToken, includeInvisible));
            }

            IReadOnlyList<ResourceWrapper>[] shardResults = await Task.WhenAll(tasks);
            var combined = new List<ResourceWrapper>();
            foreach (IReadOnlyList<ResourceWrapper> shardResult in shardResults)
            {
                combined.AddRange(shardResult);
            }

            return combined;
        }

        private async Task<IReadOnlyList<ResourceWrapper>> GetForShardAsync(IReadOnlyList<ResourceKey> keys, bool includeInvisible, bool isReadOnly, ShardMergeContext shardMergeContext, CancellationToken cancellationToken)
        {
            if (shardMergeContext == null)
            {
                return await GetAsync(keys, includeInvisible, isReadOnly, cancellationToken);
            }

            bool isEnlistedInAmbientTransaction = shardMergeContext.EnlistInAmbientTransaction;
            return await GetStoreClientForShard(shardMergeContext.ShardId).GetAsync(
                keys,
                _model.GetResourceTypeId,
                _compressedRawResourceConverter.ReadCompressedRawResource,
                _model.GetResourceTypeName,
                isReadOnly: !isEnlistedInAmbientTransaction && isReadOnly,
                cancellationToken,
                includeInvisible,
                disableRetries: isEnlistedInAmbientTransaction,
                applicationName: isEnlistedInAmbientTransaction ? MergeApplicationName : null);
        }

        public async Task<ResourceWrapper> GetAsync(ResourceKey key, CancellationToken cancellationToken)
        {
            var results = await GetAsync(new[] { key }, cancellationToken);
            return results.Count == 0 ? null : results[0];
        }

        public async Task HardDeleteAsync(ResourceKey key, bool keepCurrentVersion, bool allowPartialSuccess, CancellationToken cancellationToken)
        {
            SqlStoreClient targetStoreClient = IsShardingEnabled
                ? GetStoreClientForKey(key)
                : _sqlStoreClient;

            await targetStoreClient.HardDeleteAsync(_model.GetResourceTypeId(key.ResourceType), key.Id, keepCurrentVersion, _coreFeatures.SupportsResourceChangeCapture, cancellationToken);
        }

        public async Task<IReadOnlyList<string>> BulkUpdateSearchParameterIndicesAsync(IReadOnlyCollection<ResourceWrapper> resources, CancellationToken cancellationToken)
        {
            if (resources.Count == 0)
            {
                return Array.Empty<string>();
            }

            IReadOnlyList<string> warnings = ExcludeCollidingUriSearchValues(resources, _logger);

            int? failedResourceCount;
            try
            {
                // This logic relies on surrogate id in ResourceWrapper populated using database values
                var mergeWrappers = resources.Select(_ => new MergeResourceWrapper(_, false, false)).ToList();
                var vectorMergeWrappers = mergeWrappers.Where(resource => resource.ResourceWrapper.VectorSearchIndicesUpdated).ToList();
                bool updateVectorSearchIndices = ShouldUpdateVectorSearchIndices(resources, _schemaInformation.Current);

                using SqlCommand cmd = CreateBulkUpdateSearchParameterIndicesCommand(mergeWrappers.Count);
                new ResourceListTableValuedParameterDefinition("@Resources").AddParameter(cmd.Parameters, new ResourceListRowGenerator(_model, _compressedRawResourceConverter).GenerateRows(mergeWrappers));
                new ResourceWriteClaimListTableValuedParameterDefinition("@ResourceWriteClaims").AddParameter(cmd.Parameters, new ResourceWriteClaimListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                ReferenceSearchParamListRowGenerator.LogTruncatedReferences(mergeWrappers, _model.ResourceIdPolicy.MaxLength, _logger);
                new ReferenceSearchParamListTableValuedParameterDefinition("@ReferenceSearchParams").AddParameter(cmd.Parameters, new ReferenceSearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenSearchParamListTableValuedParameterDefinition("@TokenSearchParams").AddParameter(cmd.Parameters, new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenTextListTableValuedParameterDefinition("@TokenTexts").AddParameter(cmd.Parameters, new TokenTextListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new StringSearchParamListTableValuedParameterDefinition("@StringSearchParams").AddParameter(cmd.Parameters, new StringSearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                UriSearchParamListRowGenerator.LogTruncatedUris(mergeWrappers, _logger);
                new UriSearchParamListTableValuedParameterDefinition("@UriSearchParams").AddParameter(cmd.Parameters, new UriSearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new NumberSearchParamListTableValuedParameterDefinition("@NumberSearchParams").AddParameter(cmd.Parameters, new NumberSearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new QuantitySearchParamListTableValuedParameterDefinition("@QuantitySearchParams").AddParameter(cmd.Parameters, new QuantitySearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new DateTimeSearchParamListTableValuedParameterDefinition("@DateTimeSearchParams").AddParameter(cmd.Parameters, new DateTimeSearchParamListRowGenerator(_model, _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new ReferenceTokenCompositeSearchParamListTableValuedParameterDefinition("@ReferenceTokenCompositeSearchParams").AddParameter(cmd.Parameters, new ReferenceTokenCompositeSearchParamListRowGenerator(_model, new ReferenceSearchParamListRowGenerator(_model, _searchParameterTypeMap), new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap), _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenTokenCompositeSearchParamListTableValuedParameterDefinition("@TokenTokenCompositeSearchParams").AddParameter(cmd.Parameters, new TokenTokenCompositeSearchParamListRowGenerator(_model, new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap), _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenDateTimeCompositeSearchParamListTableValuedParameterDefinition("@TokenDateTimeCompositeSearchParams").AddParameter(cmd.Parameters, new TokenDateTimeCompositeSearchParamListRowGenerator(_model, new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap), new DateTimeSearchParamListRowGenerator(_model, _searchParameterTypeMap), _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenQuantityCompositeSearchParamListTableValuedParameterDefinition("@TokenQuantityCompositeSearchParams").AddParameter(cmd.Parameters, new TokenQuantityCompositeSearchParamListRowGenerator(_model, new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap), new QuantitySearchParamListRowGenerator(_model, _searchParameterTypeMap), _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenStringCompositeSearchParamListTableValuedParameterDefinition("@TokenStringCompositeSearchParams").AddParameter(cmd.Parameters, new TokenStringCompositeSearchParamListRowGenerator(_model, new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap), new StringSearchParamListRowGenerator(_model, _searchParameterTypeMap), _searchParameterTypeMap).GenerateRows(mergeWrappers));
                new TokenNumberNumberCompositeSearchParamListTableValuedParameterDefinition("@TokenNumberNumberCompositeSearchParams").AddParameter(cmd.Parameters, new TokenNumberNumberCompositeSearchParamListRowGenerator(_model, new TokenSearchParamListRowGenerator(_model, _searchParameterTypeMap), new NumberSearchParamListRowGenerator(_model, _searchParameterTypeMap), _searchParameterTypeMap).GenerateRows(mergeWrappers));
                if (updateVectorSearchIndices)
                {
                    new ResourceListTableValuedParameterDefinition("@VectorSearchResources").AddParameter(cmd.Parameters, new ResourceListRowGenerator(_model, _compressedRawResourceConverter).GenerateRows(vectorMergeWrappers));
                    new VectorSearchParamListTableValuedParameterDefinition("@VectorSearchParams").AddParameter(cmd.Parameters, new VectorSearchParamListRowGenerator(_model, _compressedRawResourceConverter).GenerateRows(vectorMergeWrappers));
                }

                var failedResourcesParam = new SqlParameter("@FailedResources", SqlDbType.Int) { Direction = ParameterDirection.Output };
                cmd.Parameters.Add(failedResourcesParam);
                await cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken);
                failedResourceCount = (int)failedResourcesParam.Value;
            }
            catch (SqlException e)
            {
                _logger.LogError(e, "Error from SQL database on reindex.");
                throw;
            }

            if (failedResourceCount != 0)
            {
                _logger.LogWarning(string.Format(Core.Resources.ReindexingResourceVersionConflictWithCount, failedResourceCount) + " " + Core.Resources.ReindexingUserAction);
            }

            return warnings;
        }

        /// <summary>
        /// When a single resource is written with URI values longer than the indexed length, adds the long URI warning to the
        /// request context, so the API can return it to the caller. Writes of several resources at once (import, bulk update,
        /// parallel bundles) only log, because the request context can't be tied to one resource.
        /// </summary>
        /// <param name="mergeWrappers">The resources being written.</param>
        private void AddLongUriWriteWarning(IReadOnlyList<MergeResourceWrapper> mergeWrappers)
        {
            List<MergeResourceWrapper> current = mergeWrappers.Where(w => !w.ResourceWrapper.IsHistory).Take(2).ToList();
            if (current.Count == 1)
            {
                AddLongUriWriteWarning(current[0].ResourceWrapper);
            }
        }

        /// <summary>
        /// Adds the long URI warning to the request context if <paramref name="resource"/> has URI values longer than the indexed length.
        /// </summary>
        /// <param name="resource">The single resource written by the request.</param>
        private void AddLongUriWriteWarning(ResourceWrapper resource)
        {
            IFhirRequestContext requestContext = _requestContextAccessor.RequestContext;
            IList<OperationOutcomeIssue> issues = requestContext?.BundleIssues;
            if (issues == null || IsParallelBundleRequest(requestContext))
            {
                return;
            }

            IReadOnlyList<string> codes = UriSearchParamListRowGenerator.GetTruncatedUriSearchParameterCodes(resource);
            if (codes.Count > 0)
            {
                LongUriSearchValueIssue.AddOrMerge(issues, codes, UriSearchParamListRowGenerator.IndexedUriMaxLength);
            }
        }

        /// <summary>
        /// Parallel bundles merge several entries in one call, under the request context of one of them, so a write warning
        /// could be attached to the wrong entry.
        /// </summary>
        private static bool IsParallelBundleRequest(IFhirRequestContext requestContext)
        {
            return requestContext.Properties != null &&
                requestContext.Properties.TryGetValue(BundleOrchestratorNamingConventions.HttpBundleInnerRequestExecutionContext, out object value) &&
                value is BundleResourceContext { IsParallelBundle: true };
        }

        /// <summary>
        /// Removes the values of URI search parameters that the index can't tell apart (two values of the same parameter that are
        /// identical in their first <see cref="UriSearchParamListRowGenerator.IndexedUriMaxLength"/> characters) from the resources
        /// being reindexed. New writes with such values are rejected, but resources stored before a URI search parameter was added
        /// can still have them. The rest of the resource is indexed, so one resource doesn't fail the whole reindex.
        /// </summary>
        /// <param name="resources">The resources being reindexed.</param>
        /// <param name="logger">The logger.</param>
        /// <returns>A warning for each excluded resource and search parameter.</returns>
        internal static List<string> ExcludeCollidingUriSearchValues(IReadOnlyCollection<ResourceWrapper> resources, ILogger logger)
        {
            // The warnings are shown in the reindex job status, which only requires the Reindex permission, so they name the
            // resource type and search parameter but not resource ids. The ids are logged for support.
            var warnings = new List<string>();
            foreach (ResourceWrapper resource in resources)
            {
                IReadOnlyList<SearchParameterInfo> colliding = UriSearchParamListRowGenerator.GetCollidingUriSearchParameters(resource);
                if (colliding.Count == 0)
                {
                    continue;
                }

                var collidingUrls = colliding.Select(p => p.Url).ToHashSet();
                resource.UpdateSearchIndices(resource.SearchIndices.Where(e => !(e.Value is UriSearchValue && collidingUrls.Contains(e.SearchParameter.Url))).ToList());

                foreach (SearchParameterInfo searchParameter in colliding)
                {
                    logger.LogWarning(
                        "Reindex excluded URI search values that are identical in their indexed characters. ResourceType={ResourceType}, ResourceId={ResourceId}, SearchParameter={SearchParameter}, IndexedLength={IndexedLength}",
                        resource.ResourceTypeName,
                        resource.ResourceId,
                        searchParameter.Url,
                        UriSearchParamListRowGenerator.IndexedUriMaxLength);

                    string warning = string.Format(
                        CultureInfo.InvariantCulture,
                        Resources.ReindexSkippedCollidingUriSearchValues,
                        resource.ResourceTypeName,
                        searchParameter.Code ?? searchParameter.Url?.ToString(),
                        UriSearchParamListRowGenerator.IndexedUriMaxLength);
                    if (!warnings.Contains(warning))
                    {
                        warnings.Add(warning);
                    }
                }
            }

            return warnings;
        }

        internal static bool ShouldUpdateVectorSearchIndices(IReadOnlyCollection<ResourceWrapper> resources, int? currentSchemaVersion)
        {
            return currentSchemaVersion >= SchemaVersionConstants.VectorSearchVersion && resources.Any(resource => resource.VectorSearchIndicesUpdated);
        }

        internal static SqlCommand CreateBulkUpdateSearchParameterIndicesCommand(int resourceCount)
        {
            var command = new SqlCommand
            {
                CommandText = "dbo.UpdateResourceSearchParams",
                CommandType = CommandType.StoredProcedure,
                CommandTimeout = 300 + (int)(3600.0 / 10000 * resourceCount),
            };

            return command;
        }

        private static string RemoveTrailingZerosFromMillisecondsForAGivenDate(DateTimeOffset date)
        {
            // 0000000+ -> +, 0010000+ -> 001+, 0100000+ -> 01+, 0180000+ -> 018+, 1000000 -> 1+, 1100000+ -> 11+, 1010000+ -> 101+
            // ToString("o") - Formats to 2022-03-09T01:40:52.0690000+02:00 but serialized value to string in dB is 2022-03-09T01:40:52.069+02:00
            var formattedDate = date.ToString("o", CultureInfo.InvariantCulture);
            var milliseconds = formattedDate.Substring(20, 7); // get 0690000
            var trimmedMilliseconds = milliseconds.TrimEnd('0'); // get 069
            if (milliseconds.Equals("0000000", StringComparison.Ordinal))
            {
                // When date = 2022-03-09T01:40:52.0000000+02:00, value in dB is 2022-03-09T01:40:52+02:00, we need to replace the . after second
                return formattedDate.Replace("." + milliseconds, string.Empty, StringComparison.Ordinal);
            }

            return formattedDate.Replace(milliseconds, trimmedMilliseconds, StringComparison.Ordinal);
        }

        private void ReplaceVersionId(ResourceWrapper resourceWrapper, string version)
        {
            resourceWrapper.Version = version;
            var currentVersion = GetJsonValue(resourceWrapper.RawResource.Data, "versionId", false);
            var rawResourceData = resourceWrapper.RawResource.Data.Replace($"\"versionId\":\"{currentVersion}\"", $"\"versionId\":\"{resourceWrapper.Version}\"", StringComparison.Ordinal);
            resourceWrapper.RawResource = new RawResource(rawResourceData, FhirResourceFormat.Json, true);
        }

        private void SyncVersionIdInMeta(ResourceWrapper resourceWrapper)
        {
            if (resourceWrapper.Version == InitialVersion) // version is already correct
            {
                return;
            }

            var version = GetJsonValue(resourceWrapper.RawResource.Data, "versionId", false);
            var rawResourceData = resourceWrapper.RawResource.Data.Replace($"\"versionId\":\"{version}\"", $"\"versionId\":\"{resourceWrapper.Version}\"", StringComparison.Ordinal);
            resourceWrapper.RawResource = new RawResource(rawResourceData, FhirResourceFormat.Json, true);
        }

        private void SyncVersionIdAndLastUpdatedInMeta(ResourceWrapper resourceWrapper)
        {
            var date = GetJsonValue(resourceWrapper.RawResource.Data, "lastUpdated", false);

            if (!resourceWrapper.RawResource.Data.Contains($"\"lastUpdated\":\"{date}\"", StringComparison.Ordinal))
            {
                _logger.LogWarning("Cannot parse lastUpdated value from input raw resource when trying to sync lastUpdated in meta.");
                throw new ArgumentException("Cannot parse lastUpdated value from input raw resource when trying to sync lastUpdated in meta.");
            }

            string rawResourceData;
            if (resourceWrapper.Version == InitialVersion) // version is already correct
            {
                rawResourceData = resourceWrapper.RawResource.Data
                                    .Replace($"\"lastUpdated\":\"{date}\"", $"\"lastUpdated\":\"{RemoveTrailingZerosFromMillisecondsForAGivenDate(resourceWrapper.LastModified)}\"", StringComparison.Ordinal);
            }
            else
            {
                var version = GetJsonValue(resourceWrapper.RawResource.Data, "versionId", false);

                if (!resourceWrapper.RawResource.Data.Contains($"\"versionId\":\"{version}\"", StringComparison.Ordinal))
                {
                    _logger.LogWarning("Cannot parse versionId value from input raw resource when trying to sync version in meta. Inserting version based on lastUpdated location.");
                    rawResourceData = resourceWrapper.RawResource.Data
                                        .Replace($"\"lastUpdated\":\"{date}\"", $"\"versionId\":\"{resourceWrapper.Version}\",\"lastUpdated\":\"{RemoveTrailingZerosFromMillisecondsForAGivenDate(resourceWrapper.LastModified)}\"", StringComparison.Ordinal);
                }
                else
                {
                    rawResourceData = resourceWrapper.RawResource.Data
                                        .Replace($"\"versionId\":\"{version}\"", $"\"versionId\":\"{resourceWrapper.Version}\"", StringComparison.Ordinal)
                                        .Replace($"\"lastUpdated\":\"{date}\"", $"\"lastUpdated\":\"{RemoveTrailingZerosFromMillisecondsForAGivenDate(resourceWrapper.LastModified)}\"", StringComparison.Ordinal);
                }
            }

            resourceWrapper.RawResource = new RawResource(rawResourceData, FhirResourceFormat.Json, true);
        }

        private bool ExistingRawResourceIsEqualToInput(RawResource input, RawResource existing, bool keepVersion)
        {
            if (!_rawResourceDeduping.IsEnabled(_sqlRetryService))
            {
                return false;
            }

            if (keepVersion)
            {
                return input.Data == existing.Data;
            }

            var inputDate = GetJsonValue(input.Data, "lastUpdated", false);
            var inputVersion = GetJsonValue(input.Data, "versionId", true);
            var existingDate = GetJsonValue(existing.Data, "lastUpdated", true);
            var existingVersion = GetJsonValue(existing.Data, "versionId", true);
            if (inputVersion == existingVersion)
            {
                if (inputDate == existingDate)
                {
                    return input.Data == existing.Data;
                }

                return input.Data == existing.Data.Replace($"\"lastUpdated\":\"{existingDate}\"", $"\"lastUpdated\":\"{inputDate}\"", StringComparison.Ordinal);
            }
            else
            {
                if (inputDate == existingDate)
                {
                    return input.Data == existing.Data.Replace($"\"versionId\":\"{existingVersion}\"", $"\"versionId\":\"{inputVersion}\"", StringComparison.Ordinal);
                }

                return input.Data
                            == existing.Data
                                .Replace($"\"versionId\":\"{existingVersion}\"", $"\"versionId\":\"{inputVersion}\"", StringComparison.Ordinal)
                                .Replace($"\"lastUpdated\":\"{existingDate}\"", $"\"lastUpdated\":\"{inputDate}\"", StringComparison.Ordinal);
            }
        }

        private static bool ChangesAreOnlyInMetadata(ResourceWrapper inputWrapper, ResourceWrapper existingWrapper)
        {
            var inputData = inputWrapper.RawResource.Data;
            var existingData = existingWrapper.RawResource.Data;

            var inputMetaStartIndex = inputData.IndexOf("\"meta\":", StringComparison.Ordinal);
            var existingMetaStartIndex = existingData.IndexOf("\"meta\":", StringComparison.Ordinal);

            var inputDataWithoutMeta = inputData;
            var existingDataWithoutMeta = existingData;

            if (inputMetaStartIndex != -1)
            {
                var inputMeta = inputData.GetJsonSection(inputMetaStartIndex);
                inputDataWithoutMeta = inputData.Replace(inputMeta, string.Empty, StringComparison.Ordinal);
            }

            if (existingMetaStartIndex != -1)
            {
                var existingMeta = existingData.GetJsonSection(existingMetaStartIndex);
                existingDataWithoutMeta = existingData.Replace(existingMeta, string.Empty, StringComparison.Ordinal);
            }

            return inputDataWithoutMeta.Equals(existingDataWithoutMeta, StringComparison.Ordinal);
        }

        // This method relies on current raw resource string formatting, i.e. no extra spaces.
        // This logic should be removed once "resource.meta not available" bug is fixed.
        private string GetJsonValue(string json, string propName, bool isExisting)
        {
            var startIndex = json.IndexOf($"\"{propName}\":\"", StringComparison.Ordinal);
            if (startIndex == -1)
            {
                // I think this should be a warning because it happens every time a resource is deleted. Maybe even info.
                _logger.LogWarning($"Cannot parse {propName} value from {(isExisting ? "existing" : "input")}");
                return string.Empty;
            }

            startIndex = startIndex + propName.Length + 4;
            var endIndex = json.IndexOf("\"", startIndex, StringComparison.Ordinal);
            if (endIndex == -1)
            {
                _logger.LogWarning($"Cannot parse {propName} value from {(isExisting ? "existing" : "input")}");
                return string.Empty;
            }

            var value = json.Substring(startIndex, endIndex - startIndex);

            return value;
        }

        public async Task BuildAsync(ICapabilityStatementBuilder builder, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(builder, nameof(builder));

            await builder.PopulateDefaultResourceInteractions()
                .SyncSearchParameters()
                .AddGlobalSearchParameters()
                .SyncProfilesAsync(cancellationToken);

            if (_coreFeatures.SupportsBatch)
            {
                // Batch supported added in listedCapability
                builder.AddGlobalInteraction(SystemRestfulInteraction.Batch);
            }

            if (_coreFeatures.SupportsTransaction)
            {
                // Transaction supported added in listedCapability
                builder.AddGlobalInteraction(SystemRestfulInteraction.Transaction);
            }
        }

        internal async Task<IReadOnlyList<ResourceWrapper>> GetResourcesByTransactionIdAsync(long transactionId, CancellationToken cancellationToken)
        {
            return await _sqlStoreClient.GetResourcesByTransactionIdAsync(transactionId, _compressedRawResourceConverter.ReadCompressedRawResource, _model.GetResourceTypeName, cancellationToken);
        }

        public async Task<ResourceWrapper> UpdateSearchParameterIndicesAsync(ResourceWrapper resource, CancellationToken cancellationToken)
        {
            await BulkUpdateSearchParameterIndicesAsync(new[] { resource }, cancellationToken);
            return resource;
        }

        public async Task<int?> GetProvisionedDataStoreCapacityAsync(CancellationToken cancellationToken = default)
        {
            return await Task.FromResult((int?)null);
        }
    }
}
