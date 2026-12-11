// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Hl7.Fhir.Rest;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Parameters;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Features.Search.SemanticSearch;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Search.SemanticSearch;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration.Merge;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Schema.Model;
using Microsoft.Health.SqlServer.Features.Storage;
using SortOrder = Microsoft.Health.Fhir.Core.Features.Search.SortOrder;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    /// <summary>Executes FHIR searches against SQL Server.</summary>
    internal partial class SqlServerSearchService : SearchService
    {
        internal const string ReuseQueryPlansParameterId = "Search.ReuseQueryPlans.IsEnabled";
        internal const string LongRunningQueryDetailsParameterId = "Search.LongRunningQueryDetails.IsEnabled";
        internal const string LongRunningQueryDetailsThresholdId = "Search.LongRunningQueryDetails.Threshold";
        internal const int LongRunningThresholdMillisecondsDefault = 5000;

        /// <summary>
        /// Feature flag that gates creation of the 3-column reference-type filtered statistic on the
        /// ReferenceSearchParam table (the stat that additionally filters on ReferenceResourceTypeId,
        /// i.e. <c>WHERE ResourceTypeId = .. AND SearchParamId = .. AND ReferenceResourceTypeId = ..</c>).
        /// Off by default: unless a row exists in the Parameters table with this Id set to an enabled
        /// value, these stats are not created and reference searches fall back to the broader 2-column
        /// filtered statistic (ResourceTypeId + SearchParamId).
        /// </summary>
        internal const string ReferenceResourceTypeFilteredStatsParameterId = "Search.ReferenceResourceTypeFilteredStats.IsEnabled";
        private const string SortValueColumnName = "SortValue";
        private const string SemanticDistanceColumnName = "SemanticDistance";

        private readonly ISqlServerFhirModel _model;
        private readonly SqlRootExpressionRewriter _sqlRootExpressionRewriter;
        private readonly InstantDateTimeRewriter _instantDateTimeRewriter;
        private readonly SearchParamTableExpressionQueryGeneratorFactory _queryGeneratorFactory;
        private readonly SortRewriter _sortRewriter;
        private readonly PartitionEliminationRewriter _partitionEliminationRewriter;
        private readonly CompartmentSearchRewriter _compartmentSearchRewriter;
        private readonly SmartCompartmentSearchRewriter _smartCompartmentSearchRewriter;
        private readonly ChainFlatteningRewriter _chainFlatteningRewriter;
        private readonly ILogger<SqlServerSearchService> _logger;
        private readonly BitColumn _isMatch = new BitColumn("IsMatch");
        private readonly BitColumn _isPartial = new BitColumn("IsPartial");
        private readonly ISqlRetryService _sqlRetryService;
        private readonly SqlServerDataStoreConfiguration _sqlServerDataStoreConfiguration;
        private readonly FhirSqlServerConfiguration _fhirSqlServerConfiguration;
        private readonly CoreFeatureConfiguration _coreFeatureConfiguration;
        private readonly SchemaInformation _schemaInformation;
        private readonly ICompressedRawResourceConverter _compressedRawResourceConverter;
        private readonly RequestContextAccessor<IFhirRequestContext> _requestContextAccessor;
        private readonly SearchParameterInfo _fakeLastUpdate = new SearchParameterInfo(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated);
        private readonly ISqlQueryHashCalculator _queryHashCalculator;
        private readonly IFhirDataStore _fhirDataStore;
        private readonly Lazy<byte> _numberOfShards;
        private readonly IQueryPlanReuseChecker _queryPlanReuseChecker;
        private readonly IVectorSearchQueryProcessor _vectorSearchQueryProcessor;
        private readonly IApproximateVectorSearchProvider _approximateVectorSearchProvider;

        private static readonly string[] NewLineSeparators = ["\r\n", "\n"];
        private static readonly Regex WhitespacePattern = new Regex(@"\s+", RegexOptions.Compiled);
        private static ResourceSearchParamStats _resourceSearchParamStats;
        private static object _locker = new object();

        /// <summary>
        /// Hard cap for the diagnostic query command timeout (seconds). The CancellationToken
        /// timeout (2s) is the first line of defense; this is a backup in case cancellation
        /// doesn't terminate the SQL command promptly. Set on a NEW connection — does not
        /// affect search query connections.
        /// </summary>
        internal const int QueryStoreLookupTimeoutSeconds = 5;

        /// <summary>
        /// Maximum number of diagnostic Query Store lookups allowed to run concurrently across the
        /// process. Each lookup opens its own SQL connection, so this caps the diagnostic feature's
        /// connection and CPU footprint. Slots are acquired with a zero-wait try-or-skip, so a burst
        /// of long-running queries can never storm the server with diagnostic lookups. Kept small
        /// because the backing database can be a shared elastic pool, where a large aggregate of
        /// concurrent diagnostic lookups (per pod) would compete with customer traffic.
        /// </summary>
        internal const int MaxConcurrentQueryStoreLookups = 5;
        private static readonly SemaphoreSlim _queryStoreLookupGate = new SemaphoreSlim(MaxConcurrentQueryStoreLookups, MaxConcurrentQueryStoreLookups);

        /// <summary>
        /// Number of consecutive Query Store lookup failures (errors or timeouts) that trips the
        /// diagnostic circuit breaker. Once tripped, Query Store enrichment is suspended for
        /// <see cref="QueryStoreCircuitBreakerCooldown"/> so a truly overloaded database is not
        /// compounded by diagnostic load. Any single successful lookup resets the counter to zero.
        /// </summary>
        internal const int QueryStoreCircuitBreakerFailureThreshold = 5;

        /// <summary>
        /// How long Query Store enrichment stays suspended after the circuit breaker trips. When the
        /// cooldown elapses, exactly one probe lookup is allowed through: if it succeeds the breaker
        /// resets, otherwise the cooldown restarts. Slow-query warnings are always logged regardless
        /// of breaker state — only the Query Store stats lookup is skipped.
        /// </summary>
        internal static readonly TimeSpan QueryStoreCircuitBreakerCooldown = TimeSpan.FromSeconds(10);

        // Circuit breaker state for the diagnostic Query Store lookups. Static (per-process/per-pod)
        // and mutated only through Interlocked/Volatile so no lock is needed on the hot search path.
        // _queryStoreConsecutiveFailures counts consecutive failures; when it reaches the threshold
        // the breaker is "open" until _queryStoreCircuitOpenUntilTicks (a DateTime.UtcNow.Ticks
        // deadline). A value of 0 means the breaker is closed.
        private static int _queryStoreConsecutiveFailures;
        private static long _queryStoreCircuitOpenUntilTicks;

        private static CachedParameter<SqlServerSearchService> _longRunningQueryDetails;
        private static CachedParameter<SqlServerSearchService> _longRunningThreshold;
        private static CachedParameter<SqlServerSearchService> _referenceResourceTypeFilteredStats;

        public SqlServerSearchService(
            ISearchOptionsFactory searchOptionsFactory,
            IFhirDataStore fhirDataStore,
            ISqlServerFhirModel model,
            SqlRootExpressionRewriter sqlRootExpressionRewriter,
            InstantDateTimeRewriter instantDateTimeRewriter,
            ChainFlatteningRewriter chainFlatteningRewriter,
            SortRewriter sortRewriter,
            PartitionEliminationRewriter partitionEliminationRewriter,
            CompartmentSearchRewriter compartmentSearchRewriter,
            SmartCompartmentSearchRewriter smartCompartmentSearchRewriter,
            SearchParamTableExpressionQueryGeneratorFactory queryGeneratorFactory,
            ISqlRetryService sqlRetryService,
            IOptions<SqlServerDataStoreConfiguration> sqlServerDataStoreConfiguration,
            FhirSqlServerConfiguration fhirSqlServerConfiguration,
            SchemaInformation schemaInformation,
            RequestContextAccessor<IFhirRequestContext> requestContextAccessor,
            ICompressedRawResourceConverter compressedRawResourceConverter,
            ISqlQueryHashCalculator queryHashCalculator,
            IQueryPlanReuseChecker queryPlanReuseChecker,
            IOptions<CoreFeatureConfiguration> coreFeatureConfiguration,
            ILogger<SqlServerSearchService> logger,
            IVectorSearchQueryProcessor vectorSearchQueryProcessor = null,
            IApproximateVectorSearchProvider approximateVectorSearchProvider = null)
            : base(searchOptionsFactory, fhirDataStore, logger)
        {
            EnsureArg.IsNotNull(sqlRootExpressionRewriter, nameof(sqlRootExpressionRewriter));
            EnsureArg.IsNotNull(instantDateTimeRewriter, nameof(instantDateTimeRewriter));
            EnsureArg.IsNotNull(chainFlatteningRewriter, nameof(chainFlatteningRewriter));
            EnsureArg.IsNotNull(sqlRetryService, nameof(sqlRetryService));
            EnsureArg.IsNotNull(schemaInformation, nameof(schemaInformation));
            EnsureArg.IsNotNull(partitionEliminationRewriter, nameof(partitionEliminationRewriter));
            EnsureArg.IsNotNull(compartmentSearchRewriter, nameof(compartmentSearchRewriter));
            EnsureArg.IsNotNull(smartCompartmentSearchRewriter, nameof(smartCompartmentSearchRewriter));
            EnsureArg.IsNotNull(queryGeneratorFactory, nameof(queryGeneratorFactory));
            EnsureArg.IsNotNull(requestContextAccessor, nameof(requestContextAccessor));
            EnsureArg.IsNotNull(queryPlanReuseChecker, nameof(queryPlanReuseChecker));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _sqlServerDataStoreConfiguration = EnsureArg.IsNotNull(sqlServerDataStoreConfiguration?.Value, nameof(sqlServerDataStoreConfiguration));
            _fhirSqlServerConfiguration = EnsureArg.IsNotNull(fhirSqlServerConfiguration, nameof(fhirSqlServerConfiguration));
            _coreFeatureConfiguration = EnsureArg.IsNotNull(coreFeatureConfiguration?.Value, nameof(coreFeatureConfiguration));
            _fhirDataStore = fhirDataStore;
            _numberOfShards = new Lazy<byte>(() => fhirDataStore is SqlServerFhirDataStore store ? store.GetNumberOfShards() : (byte)1);
            _model = model;
            _sqlRootExpressionRewriter = sqlRootExpressionRewriter;
            _instantDateTimeRewriter = instantDateTimeRewriter;
            _sortRewriter = sortRewriter;
            _queryGeneratorFactory = queryGeneratorFactory;
            _partitionEliminationRewriter = partitionEliminationRewriter;
            _compartmentSearchRewriter = compartmentSearchRewriter;
            _smartCompartmentSearchRewriter = smartCompartmentSearchRewriter;
            _chainFlatteningRewriter = chainFlatteningRewriter;
            _sqlRetryService = sqlRetryService;
            _queryHashCalculator = queryHashCalculator;
            _queryPlanReuseChecker = queryPlanReuseChecker;
            _vectorSearchQueryProcessor = vectorSearchQueryProcessor;
            _approximateVectorSearchProvider = approximateVectorSearchProvider;
            _logger = logger;

            _schemaInformation = schemaInformation;
            _requestContextAccessor = requestContextAccessor;
            _compressedRawResourceConverter = compressedRawResourceConverter;

            InitializeProcessingFlags(logger);
        }

        internal bool StoredProcedureLayerIsEnabled { get; set; } = true;

        internal ISqlServerFhirModel Model => _model;

        private static void InitializeProcessingFlags(ILogger<SqlServerSearchService> logger)
        {
            lock (_locker)
            {
                if (_longRunningQueryDetails == null)
                {
                    _longRunningQueryDetails = new CachedParameter<SqlServerSearchService>(LongRunningQueryDetailsParameterId, 1, logger);
                }

                if (_longRunningThreshold == null)
                {
                    _longRunningThreshold = new CachedParameter<SqlServerSearchService>(LongRunningQueryDetailsThresholdId, LongRunningThresholdMillisecondsDefault, logger);
                }

                if (_referenceResourceTypeFilteredStats == null)
                {
                    // Default 0 (disabled): the 3-column reference-type filtered stat is only created
                    // when an operator adds a row to the Parameters table with this Id enabled.
                    _referenceResourceTypeFilteredStats = new CachedParameter<SqlServerSearchService>(ReferenceResourceTypeFilteredStatsParameterId, 0, logger);
                }
            }
        }

        public override async Task<SearchResult> SearchAsync(SearchOptions searchOptions, CancellationToken cancellationToken)
        {
            AddLongUriSearchValueWarning(searchOptions.Expression, _requestContextAccessor.RequestContext, _logger);
            AddTruncatedSearchValueWarning(searchOptions.Expression, _requestContextAccessor.RequestContext, _logger);

            var isFirstPage = searchOptions.ContinuationToken == null;
            SqlSearchOptions sqlSearchOptions = new SqlSearchOptions(searchOptions);
            if (_numberOfShards.Value > 1)
            {
                ValidateShardedSearch(searchOptions);
            }

            if (_vectorSearchQueryProcessor != null)
            {
                sqlSearchOptions.PreparedVectorQuery = await _vectorSearchQueryProcessor.PrepareAsync(sqlSearchOptions.Expression, cancellationToken);
                if (sqlSearchOptions.PreparedVectorQuery != null && _approximateVectorSearchProvider != null)
                {
                    sqlSearchOptions.ApproximateVectorCandidateMultiplier = await _approximateVectorSearchProvider.GetCandidateMultiplierAsync(cancellationToken);
                }
            }

            if (sqlSearchOptions.IsIncludesOperation)
            {
                if (sqlSearchOptions.CountOnly)
                {
                    // The $includes count covers the whole original search in a single statement. It does not depend on the
                    // page or sort phase recorded in the includes continuation token, so no further phases are run.
                    try
                    {
                        return await RunSearch(sqlSearchOptions, cancellationToken);
                    }
                    catch (SqlException ex) when (ex.Number is SqlErrorCodes.TimeoutExpired or 1222)
                    {
                        // Translate only after the existing SQL retries have finished: -2 is the client command
                        // timeout; 1222 is the server lock-request timeout. Do not match exception messages.
                        _logger.LogWarning(ex, "$includes _summary=count failed with SQL timeout error {SqlErrorNumber}.", ex.Number);
                        throw new RequestTimeoutException(Resources.ExecutionTimeoutExpired, ex);
                    }
                    catch (SqlException ex) when (IsIncludesCountCapacityFailure(sqlSearchOptions, ex))
                    {
                        _logger.LogWarning(ex, "$includes _summary=count failed with SQL capacity error {SqlErrorNumber}.", ex.Number);
                        throw new ServiceUnavailableException(Resources.IncludesCountResourceExhausted, ex);
                    }
                }

                var includesContinuationToken = ParseIncludesContinuationToken(sqlSearchOptions);

                sqlSearchOptions.SortQuerySecondPhase = includesContinuationToken.SortQuerySecondPhase ?? false;

                SearchResult includesSearchResult = await RunSearch(sqlSearchOptions, cancellationToken);

                if (includesSearchResult.Results.Count() < sqlSearchOptions.IncludeCount
                    && includesSearchResult.IncludesContinuationToken == null
                    && includesContinuationToken.SecondPhaseContinuationToken != null)
                {
                    // Continue to second phase of includes
                    sqlSearchOptions.IncludesContinuationToken = includesContinuationToken.SecondPhaseContinuationToken.ToJson();
                    sqlSearchOptions.IncludeCount = sqlSearchOptions.IncludeCount - includesSearchResult.Results.Count();
                    sqlSearchOptions.SortQuerySecondPhase = true;

                    var secondPhaseIncludesSearchResult = await RunSearch(sqlSearchOptions, cancellationToken);

                    var finalResults = new List<SearchResultEntry>();
                    finalResults.AddRange(includesSearchResult.Results);
                    finalResults.AddRange(secondPhaseIncludesSearchResult.Results);
                    includesSearchResult = new SearchResult(
                        finalResults,
                        secondPhaseIncludesSearchResult.ContinuationToken,
                        secondPhaseIncludesSearchResult.SortOrder,
                        secondPhaseIncludesSearchResult.UnsupportedSearchParameters,
                        includesContinuationToken: secondPhaseIncludesSearchResult.IncludesContinuationToken);
                }
                else if (includesSearchResult.Results.Count() >= sqlSearchOptions.IncludeCount
                    && includesSearchResult.IncludesContinuationToken != null
                    && includesContinuationToken.SecondPhaseContinuationToken != null)
                {
                    // We have reached the requested include count but there are more includes to be fetched.
                    // We need to preserve the second phase continuation token.
                    var newIncludesContinuationToken = IncludesContinuationToken.FromString(includesSearchResult.IncludesContinuationToken);

                    var combinedIncludesContinuationToken = newIncludesContinuationToken
                        .WithSecondPhase(includesContinuationToken.SecondPhaseContinuationToken).ToJson();
                    includesSearchResult = new SearchResult(
                        includesSearchResult.Results,
                        includesSearchResult.ContinuationToken,
                        includesSearchResult.SortOrder,
                        includesSearchResult.UnsupportedSearchParameters,
                        includesContinuationToken: combinedIncludesContinuationToken);
                }
                else if (includesSearchResult.Results.Count() >= sqlSearchOptions.IncludeCount
                    && includesSearchResult.IncludesContinuationToken == null
                    && includesContinuationToken.SecondPhaseContinuationToken != null)
                {
                    // We have reached the requested include count and there are no more includes to be fetched.
                    // So the next page of results is from the second phase continuation token.

                    includesSearchResult = new SearchResult(
                        includesSearchResult.Results,
                        includesSearchResult.ContinuationToken,
                        includesSearchResult.SortOrder,
                        includesSearchResult.UnsupportedSearchParameters,
                        includesContinuationToken: includesContinuationToken.SecondPhaseContinuationToken.ToJson());
                }

                return includesSearchResult;
            }

            SearchResult searchResult = await RunSearch(sqlSearchOptions, cancellationToken);
            int resultCount = searchResult.Results.Count(r => r.SearchEntryMode == SearchEntryMode.Match);

            if (!sqlSearchOptions.IsSortWithFilter &&
                searchResult.ContinuationToken == null &&
                resultCount <= sqlSearchOptions.MaxItemCount &&
                sqlSearchOptions.Sort != null &&
                sqlSearchOptions.Sort.Count > 0 &&
                sqlSearchOptions.Sort[0].searchParameterInfo.Code != KnownQueryParameterNames.LastUpdated &&
                !IsScoreSort(sqlSearchOptions))
            {
                // We seem to have run a sort which has returned less results than what max we can return.
                // Let's determine whether we need to execute another query or not.
                if ((sqlSearchOptions.Sort[0].sortOrder == SortOrder.Ascending && sqlSearchOptions.DidWeSearchForSortValue.HasValue && !sqlSearchOptions.DidWeSearchForSortValue.Value) ||
                    (sqlSearchOptions.Sort[0].sortOrder == SortOrder.Descending && sqlSearchOptions.DidWeSearchForSortValue.HasValue && sqlSearchOptions.DidWeSearchForSortValue.Value && !sqlSearchOptions.SortHasMissingModifier) || (sqlSearchOptions.Sort[0].sortOrder == SortOrder.Descending && resultCount == 0 && sqlSearchOptions.DidWeSearchForSortValue != false && !sqlSearchOptions.CountOnly))
                {
                    if (sqlSearchOptions.MaxItemCount - resultCount == 0)
                    {
                        // Check if more resources to be retrieved.
                        sqlSearchOptions.SortQuerySecondPhase = true;
                        sqlSearchOptions.ContinuationToken = null;
                        sqlSearchOptions.MaxItemCount = 1;
                        var secondSearchResult = await RunSearch(sqlSearchOptions, cancellationToken);

                        // Since we are already returning MaxItemCount number of resources we don't want
                        // to execute another search right now just to drop all the resources. We will return
                        // a "special" ct so that we the subsequent request will be handled correctly.
                        var ct = (secondSearchResult.Results?.Any() ?? false) ? new ContinuationToken(new object[]
                            {
                                SqlSearchConstants.SortSentinelValueForCt,
                                0,
                            })
                            : null;

                        searchResult = new SearchResult(
                            searchResult.Results,
                            ct?.ToJson(),
                            searchResult.SortOrder,
                            searchResult.UnsupportedSearchParameters,
                            includesContinuationToken: searchResult.IncludesContinuationToken);
                    }
                    else
                    {
                        var finalResultsInOrder = new List<SearchResultEntry>();
                        finalResultsInOrder.AddRange(searchResult.Results);
                        sqlSearchOptions.SortQuerySecondPhase = true;

                        // The previous phase's surrogate cursor must not filter the next phase's matches.
                        sqlSearchOptions.ContinuationToken = null;
                        sqlSearchOptions.MaxItemCount -= resultCount;

                        var includesCount = searchResult.Results.Count(r => r.SearchEntryMode == SearchEntryMode.Include);
                        if (includesCount < sqlSearchOptions.IncludeCount)
                        {
                            sqlSearchOptions.IncludeCount -= includesCount;
                        }
                        else
                        {
                            sqlSearchOptions.IncludeContinuationTokenSearch = true;
                            sqlSearchOptions.IncludeCount = 0;
                        }

                        var secondSearchResult = await RunSearch(sqlSearchOptions, cancellationToken);

                        finalResultsInOrder.AddRange(secondSearchResult.Results);

                        var includesContinuationToken = searchResult.IncludesContinuationToken;

                        if (secondSearchResult.IncludesContinuationToken != null)
                        {
                            if (includesContinuationToken == null)
                            {
                                includesContinuationToken = secondSearchResult.IncludesContinuationToken;
                            }
                            else
                            {
                                var firstToken = IncludesContinuationToken.FromString(includesContinuationToken);
                                var secondToken = IncludesContinuationToken.FromString(secondSearchResult.IncludesContinuationToken);
                                includesContinuationToken = firstToken.WithSecondPhase(secondToken).ToJson();
                            }
                        }

                        searchResult = new SearchResult(
                            finalResultsInOrder,
                            secondSearchResult.ContinuationToken,
                            secondSearchResult.SortOrder,
                            secondSearchResult.UnsupportedSearchParameters,
                            includesContinuationToken: includesContinuationToken);
                    }
                }
            }

            // If we should include the total count of matching search results
            if (sqlSearchOptions.IncludeTotal == TotalType.Accurate && !sqlSearchOptions.CountOnly)
            {
                // If this is the first page and there aren't any more pages
                if (_numberOfShards.Value == 1 && isFirstPage && searchResult.ContinuationToken == null)
                {
                    // Count the match results on the page.
                    searchResult.TotalCount = searchResult.Results.Count(r => r.SearchEntryMode == SearchEntryMode.Match);
                }
                else
                {
                    try
                    {
                        // Otherwise, indicate that we'd like to get the count
                        sqlSearchOptions.CountOnly = true;

                        // And perform a second read.
                        var countOnlySearchResult = await RunSearch(sqlSearchOptions, cancellationToken);

                        searchResult.TotalCount = countOnlySearchResult.TotalCount;
                    }
                    finally
                    {
                        // Ensure search options is set to its original state.
                        sqlSearchOptions.CountOnly = false;
                    }
                }
            }

            return searchResult;
        }

        public override bool IsValidResourceType(string resourceType)
        {
            return _model.TryGetResourceTypeId(resourceType, out _);
        }

        /// <summary>
        /// Warns the caller when a URI search value is too long for the URI search index to tell apart from
        /// other values with the same prefix. The search still runs; this is a documented limitation.
        /// </summary>
        /// <param name="expression">The search expression, including any SMART scope restrictions.</param>
        /// <param name="requestContext">The current request context, or <c>null</c> outside of a request.</param>
        /// <param name="logger">The logger.</param>
        internal static void AddLongUriSearchValueWarning(Expression expression, IFhirRequestContext requestContext, ILogger logger)
        {
            IList<OperationOutcomeIssue> bundleIssues = requestContext?.BundleIssues;
            IReadOnlyCollection<string> parameterCodes = expression?.AcceptVisitor(LongUriSearchValueFinder.Instance, null);

            if (bundleIssues == null || parameterCodes == null || parameterCodes.Count == 0)
            {
                return;
            }

            // A request can run several searches (for example $everything) and writes, so keep a single warning naming all parameters.
            if (!LongUriSearchValueIssue.AddOrMerge(bundleIssues, parameterCodes, LongUriSearchValueFinder.IndexedUriMaxLength))
            {
                return;
            }

            logger.LogWarning(
                "Search used URI values of at least {IndexedLength} characters. SearchParameters={SearchParameters}",
                LongUriSearchValueFinder.IndexedUriMaxLength,
                string.Join(", ", parameterCodes));
        }

        /// <summary>
        /// Warns the caller when a token or quantity system, quantity code, or reference base URI search value is at least as
        /// long as the prefix the data store indexes, so results can be broader or incomplete. The search still runs.
        /// </summary>
        /// <param name="expression">The search expression, including any SMART scope restrictions.</param>
        /// <param name="requestContext">The current request context, or <c>null</c> outside of a request.</param>
        /// <param name="logger">The logger.</param>
        internal static void AddTruncatedSearchValueWarning(Expression expression, IFhirRequestContext requestContext, ILogger logger)
        {
            IList<OperationOutcomeIssue> bundleIssues = requestContext?.BundleIssues;
            IReadOnlyCollection<string> parameterCodes = expression?.AcceptVisitor(TruncatedSearchValueFinder.Instance, null);

            if (bundleIssues == null || parameterCodes == null || parameterCodes.Count == 0)
            {
                return;
            }

            if (!TruncatedSearchValueIssue.AddOrMerge(bundleIssues, parameterCodes))
            {
                return;
            }

            logger.LogWarning(
                "Search used system values of at least {SystemLength} characters, quantity codes of at least {QuantityCodeLength} characters, or reference base URIs of at least {BaseUriBytes} UTF-16 code units, the byte width the base URI index compares. SearchParameters={SearchParameters}",
                TruncatedSearchValueFinder.SystemComparedLength,
                TruncatedSearchValueFinder.QuantityCodeComparedLength,
                TruncatedSearchValueFinder.BaseUriComparedBytes,
                string.Join(", ", parameterCodes));
        }

        private async Task<SearchResult> RunSearch(SqlSearchOptions sqlSearchOptions, CancellationToken cancellationToken)
        {
            var fhirContext = _requestContextAccessor.RequestContext;
            if (fhirContext != null
                && fhirContext.Properties.TryGetValue(KnownQueryParameterNames.QueryCaching, out object useQueryCacheObj)
                && useQueryCacheObj != null)
            {
                var useQueryCache = Convert.ToString(useQueryCacheObj);
                if (string.Equals(useQueryCache, QueryCacheSetting.Enabled, StringComparison.OrdinalIgnoreCase))
                {
                    return await SearchImpl(sqlSearchOptions, true, cancellationToken);
                }
                else if (string.Equals(useQueryCache, QueryCacheSetting.Disabled, StringComparison.OrdinalIgnoreCase))
                {
                    return await SearchImpl(sqlSearchOptions, false, cancellationToken);
                }
                else if (string.Equals(useQueryCache, QueryCacheSetting.Both, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation("Running search with and without query cache.");
                    var stopwatch = Stopwatch.StartNew();

                    using var tokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var token = tokenSource.Token;

                    var tryWithQueryCache = SearchImpl(sqlSearchOptions, true, token);
                    var tryWithoutQueryCache = SearchImpl(sqlSearchOptions, false, token);

                    var result = await Task.WhenAny(tryWithQueryCache, tryWithoutQueryCache);
                    await tokenSource.CancelAsync();

                    _logger.LogInformation("First search completed in {ElapsedMilliseconds}ms, query cache enabled: {QueryCacheEnabled}.", stopwatch.ElapsedMilliseconds, result == tryWithQueryCache);
                    return await result;
                }
                else // equals default or an invalid value
                {
                    return await SearchImpl(sqlSearchOptions, _fhirSqlServerConfiguration.ReuseQueryPlans, cancellationToken);
                }
            }
            else
            {
                return await SearchImpl(sqlSearchOptions, _fhirSqlServerConfiguration.ReuseQueryPlans, cancellationToken);
            }
        }

        private static bool ContainsVectorSearch(Expression expression)
        {
            return expression?.AcceptVisitor(VectorSearchPresenceVisitor.Instance, context: null) ?? false;
        }

        private async Task<SearchResult> SearchImpl(SqlSearchOptions sqlSearchOptions, bool reuseQueryPlans, CancellationToken cancellationToken)
        {
            if (sqlSearchOptions.IsIncludesOperation)
            {
                return await SearchIncludeImpl(sqlSearchOptions, cancellationToken);
            }

            Stopwatch stopwatch = Stopwatch.StartNew();
            var matchContinuationToken = sqlSearchOptions.ContinuationToken;
            Expression searchExpression = AddContinuationToken(sqlSearchOptions);

            var originalSort = new List<(SearchParameterInfo, SortOrder)>(sqlSearchOptions.Sort);
            var clonedSearchOptions = UpdateSort(sqlSearchOptions, searchExpression);

            if (clonedSearchOptions.CountOnly)
            {
                // if we're only returning a count, discard any _include parameters since included resources are not counted.
                searchExpression = searchExpression?.AcceptVisitor(RemoveIncludesRewriter.Instance);
            }

            // ! - Trace
            SqlRootExpression expression = (SqlRootExpression)CreateDefaultSearchExpression(searchExpression, clonedSearchOptions)
                ?.AcceptVisitor(IncludeRewriter.Instance)
                ?? SqlRootExpression.WithResourceTableExpressions();
            expression = AttachSmartCompartmentMembership(expression, searchExpression, clonedSearchOptions);
            if (_numberOfShards.Value > 1 && clonedSearchOptions.IsSmartCompartmentSearch)
            {
                throw new BadRequestException("SMART compartment searches are not supported across shards.");
            }

            await CreateStats(expression, cancellationToken);

            // Reads by resource ids is handled directly via GetAsync().
            // Search result is set only on success, otherwise it is null.
            // SqlServerFhirDataStore uses the same retry class, so it is not needed to call this inside _sqlRetryService.ExecuteSql down below.
            if (_numberOfShards.Value == 1 && clonedSearchOptions.PreparedVectorQuery == null &&
                await GetResourcesByIdsAsync(expression, clonedSearchOptions, _fhirDataStore, cancellationToken) is SearchResult result)
            {
                _logger.LogInformation("Get resources by ids was handled via GetAsync()");
                return result;
            }

            SearchResult searchResult = null;
            await _sqlRetryService.ExecuteSql(
                async (connection, cancellationToken, sqlException) =>
                {
                    using (SqlCommand sqlCommand = connection.CreateCommand()) // WARNING, this code will not set sqlCommand.Transaction. Sql transactions via C#/.NET are not supported in this method.
                    {
                        sqlCommand.CommandTimeout = (int)_sqlServerDataStoreConfiguration.CommandTimeout.TotalSeconds;
                        var isSortValueNeeded = false;

                        var exportTimeTravel = clonedSearchOptions.QueryHints != null && ContainsStartSurrogateId(clonedSearchOptions);
                        if (exportTimeTravel)
                        {
                            PopulateSqlCommandFromQueryHints(clonedSearchOptions, sqlCommand);
                            sqlCommand.CommandTimeout = 1200; // set to 20 minutes, as dataset is usually large
                        }
                        else if (clonedSearchOptions.PreparedVectorQuery == null &&
                            TryExtractGetResourcesByTokensParams(expression, clonedSearchOptions, (SqlServerFhirModel)_model, out var resourceTypeId, out var searchParamId, out var tokens, out var top))
                        {
                            PopulateGetResourcesByTokensCommand(sqlCommand, resourceTypeId, searchParamId, tokens, top);
                        }
                        else
                        {
                            var stringBuilder = new IndentedStringBuilder(new StringBuilder());

                            EnableTimeAndIoMessageLogging(stringBuilder, connection);

                            var queryGenerator = new SqlQueryGenerator(
                                stringBuilder,
                                new HashingSqlQueryParameterManager(new SqlQueryParameterManager(sqlCommand.Parameters)),
                                _model,
                                _schemaInformation,
                                _queryGeneratorFactory,
                                reuseQueryPlans && _queryPlanReuseChecker.CanReuseQueryPlan(clonedSearchOptions),
                                sqlSearchOptions.IsAsyncOperation,
                                sqlException,
                                enableChainSourceDeduplication: _fhirSqlServerConfiguration.EnableChainSourceDeduplication,
                                logger: _logger);

                            expression.AcceptVisitor(queryGenerator, clonedSearchOptions);
                            isSortValueNeeded = queryGenerator.IsSortValueNeeded(clonedSearchOptions);

                            SqlCommandSimplifier.RemoveRedundantParameters(stringBuilder, sqlCommand.Parameters, _logger);

                            var queryText = stringBuilder.ToString();
                            queryText = queryGenerator.CalculateHashThenAddNormalizedQueryShape(queryText, clonedSearchOptions.NormalizedQueryShape, _queryHashCalculator, out var queryHash);
                            _logger.LogInformation("SQL Search Service query hash: {QueryHash}", queryHash);
                            var customQuery = CustomQueries.CheckQueryHash(connection, queryHash, _logger);

                            if (!string.IsNullOrEmpty(customQuery))
                            {
                                _logger.LogInformation("SQL Search Service, custom Query identified by hash {QueryHash}, {CustomQuery}", queryHash, customQuery);
                                queryText = customQuery;
                                sqlCommand.CommandType = CommandType.StoredProcedure;
                            }

                            // Command text contains no direct user input.
#pragma warning disable CA2100 // Review SQL queries for security vulnerabilities
                            sqlCommand.CommandText = queryText;
#pragma warning restore CA2100 // Review SQL queries for security vulnerabilities

                            _logger.LogInformation($"Query.SearchParamIds={string.Join(",", queryGenerator.SearchParamIds)}");
                        }

                        LogSqlCommand(sqlCommand);

                        var st = DateTime.UtcNow;
                        var executionStopwatch = Stopwatch.StartNew();

                        try
                        {
                            SqlSearchQueryResult queryResult = _numberOfShards.Value > 1 && TryGetPatientCityConditionQuery(sqlSearchOptions, out var patientQuery)
                                ? await ExecutePatientCityConditionQueryAsync(sqlCommand.Connection, clonedSearchOptions, patientQuery, cancellationToken)
                                : _numberOfShards.Value > 1
                                    ? await ExecuteShardedSearchCommandAsync(sqlCommand, clonedSearchOptions, exportTimeTravel, isSortValueNeeded, cancellationToken)
                                    : await ExecuteSearchCommandAsync(sqlCommand, clonedSearchOptions, exportTimeTravel, isSortValueNeeded, cancellationToken);
                            if (queryResult.TotalCount.HasValue)
                            {
                                searchResult = new SearchResult(queryResult.TotalCount.Value, clonedSearchOptions.UnsupportedSearchParams);
                                return;
                            }

                            var matchedResources = queryResult.MatchedResources;
                            var includedResources = queryResult.IncludedResources;
                            var newContinuationType = queryResult.ContinuationResourceTypeId;
                            var newContinuationId = queryResult.ContinuationResourceSurrogateId;
                            var matchedResourceSurrogateIdStart = queryResult.MatchedResourceSurrogateIdStart;
                            var matchCount = matchedResources.Count;
                            var sortValue = queryResult.SortValue;
                            var isResultPartial = queryResult.IsPartial;

                            ContinuationToken continuationToken = queryResult.MoreResults
                                    ? new ContinuationToken(
                                        clonedSearchOptions.Sort.Select(s =>
                                            s.searchParameterInfo.Name switch
                                            {
                                                SearchParameterNames.ResourceType => (object)newContinuationType,
                                                SearchParameterNames.LastUpdated => newContinuationId,
                                                _ => sortValue,
                                            }).ToArray())
                                    : null;
                            string includesContinuationTokenString = null;
                            if (clonedSearchOptions.IncludesOperationSupported
                                && clonedSearchOptions.Expression is MultiaryExpression
                                && ((MultiaryExpression)clonedSearchOptions.Expression).Expressions.Any(x => x is IncludeExpression)
                                && newContinuationType.HasValue
                                && newContinuationId.HasValue
                                && matchedResourceSurrogateIdStart.HasValue
                                && (isResultPartial || includedResources.Count > clonedSearchOptions.IncludeCount)
                                && !clonedSearchOptions.ContainsIterativeInclude)
                            {
                                object[] includeTokens =
                                {
                                    newContinuationType.Value,
                                    matchedResourceSurrogateIdStart.Value,
                                    newContinuationId.Value,
                                    null,
                                    null,
                                    sqlSearchOptions.SortQuerySecondPhase,
                                };
                                if (clonedSearchOptions.Sort.Any(s => s.searchParameterInfo.Name is not (SearchParameterNames.ResourceType or SearchParameterNames.LastUpdated)))
                                {
                                    // Custom sort order is unrelated to surrogate IDs. Replay the exact
                                    // match page (and phase), not an interval between its endpoint IDs.
                                    Array.Resize(ref includeTokens, 9);
                                    includeTokens[7] = matchContinuationToken;
                                    includeTokens[8] = matchCount;
                                }

                                clonedSearchOptions.IncludesContinuationToken = new IncludesContinuationToken(includeTokens).ToJson();

                                var includesSearchResult = await SearchIncludeImpl(clonedSearchOptions, cancellationToken);
                                includedResources.Clear();
                                includedResources.AddRange(includesSearchResult.Results);
                                includesContinuationTokenString = includesSearchResult.IncludesContinuationToken;
                                isResultPartial = !string.IsNullOrEmpty(includesSearchResult.IncludesContinuationToken);
                            }

                            if (isResultPartial)
                            {
                                _logger.LogWarning("Bundle Partial Result (TruncatedIncludeMessage)");
                                _requestContextAccessor.RequestContext.BundleIssues.Add(
                                    new OperationOutcomeIssue(
                                        OperationOutcomeConstants.IssueSeverity.Warning,
                                        OperationOutcomeConstants.IssueType.Incomplete,
                                        clonedSearchOptions.IncludesOperationSupported ? (clonedSearchOptions.ContainsIterativeInclude ? Core.Resources.TruncatedIncludeMessageForIterativeInclude : Core.Resources.TruncatedIncludeMessageForIncludes) : Core.Resources.TruncatedIncludeMessage));
                            }

                            // If this is a sort query, lets keep track of whether we actually searched for sort values.
                            if (clonedSearchOptions.Sort != null &&
                                clonedSearchOptions.Sort.Count > 0 &&
                                clonedSearchOptions.Sort[0].searchParameterInfo.Code != KnownQueryParameterNames.LastUpdated &&
                                !IsScoreSort(clonedSearchOptions))
                            {
                                // If there is an extra column for sort value, we know we have searched for sort values. If no results were returned, we don't know if we have searched for sort values so we need to assume we did so we run the second phase.
                                sqlSearchOptions.DidWeSearchForSortValue = isSortValueNeeded;
                            }

                            // This value is set inside the SortRewriter. If it is set, we need to pass
                            // this value back to the caller.
                            if (clonedSearchOptions.IsSortWithFilter)
                            {
                                sqlSearchOptions.IsSortWithFilter = true;
                            }

                            if (clonedSearchOptions.SortHasMissingModifier)
                            {
                                sqlSearchOptions.SortHasMissingModifier = true;
                            }

                            _logger.LogInformation("Continuation token is {ContinuationTokenPresent}returned. {MaxSurrogateId}", continuationToken != null ? string.Empty : "not ", newContinuationId);
                            _logger.LogInformation("Includes continuation token is {ContinuationTokenPresent}returned", includesContinuationTokenString != null ? string.Empty : "not ");

                            searchResult = new SearchResult(matchedResources.Concat(includedResources).ToList(), continuationToken?.ToJson(), originalSort, clonedSearchOptions.UnsupportedSearchParams, null, includesContinuationTokenString);
                        }
                        catch (SqlException e)
                        {
                            var id = Guid.NewGuid().ToString();
                            await _sqlRetryService.TryLogEvent($"Search-{id}", "Error", sqlCommand.CommandText, st, cancellationToken);
                            await _sqlRetryService.TryLogEvent($"Search-{id}", "Error", e.ToString(), st, cancellationToken);
                            throw;
                        }
                        finally
                        {
                            executionStopwatch.Stop();

                            if (executionStopwatch.ElapsedMilliseconds > _longRunningThreshold.GetValue(_sqlRetryService) && _longRunningQueryDetails.IsEnabled(_sqlRetryService))
                            {
                                // Capture query text and command type BEFORE the connection closes
                                string queryTextSnapshot = sqlCommand.CommandText;
                                bool isStoredProcSnapshot = sqlCommand.CommandType == CommandType.StoredProcedure;
                                long executionTimeSnapshot = executionStopwatch.ElapsedMilliseconds;

                                // Always records the long-running warning. Query Store enrichment is
                                // best-effort and appended asynchronously only when a diagnostic slot is free.
                                FireAndForgetQueryStoreLookup(queryTextSnapshot, isStoredProcSnapshot, executionTimeSnapshot);
                            }
                        }
                    }
                },
                _logger,
                cancellationToken,
                true); // this enables reads from replicas

            _logger.LogInformation("Search completed in {ElapsedMilliseconds}ms, query cache enabled: {QueryCacheEnabled}.", stopwatch.ElapsedMilliseconds, reuseQueryPlans);
            return searchResult;
        }

        internal static void ValidateShardedSearch(SearchOptions searchOptions)
        {
            if (!string.IsNullOrEmpty(searchOptions.ContinuationToken) || searchOptions.IsIncludesOperation)
            {
                throw new BadRequestException("Continuation tokens and $includes are not supported for sharded searches.");
            }

            if (searchOptions.Sort.Count > 1 || (searchOptions.Sort.Count == 1 && searchOptions.Sort[0].searchParameterInfo.Name != SearchParameterNames.LastUpdated))
            {
                throw new BadRequestException("Only sorting by _lastUpdated is supported for sharded searches.");
            }

            if (searchOptions.QueryHints != null || searchOptions.IsAsyncOperation ||
                ((searchOptions.Expression?.AcceptVisitor(UnsupportedShardedSearchVisitor.Instance, null) ?? false) &&
                 !TryGetPatientCityConditionQuery(searchOptions, out _)))
            {
                throw new BadRequestException("Query hints, asynchronous searches, includes, chained, SMART compartment and vector searches are not supported across shards.");
            }
        }

        private async Task<SqlSearchQueryResult> ExecuteShardedSearchCommandAsync(SqlCommand sqlCommand, SqlSearchOptions searchOptions, bool exportTimeTravel, bool isSortValueNeeded, CancellationToken cancellationToken)
        {
            if (_sqlRetryService is not SqlRetryService retryService)
            {
                throw new InvalidOperationException("Shard routing requires SqlRetryService.");
            }

            var tasks = new Task<SqlSearchQueryResult>[_numberOfShards.Value];
            for (int shardId = 1; shardId < tasks.Length; shardId++)
            {
                tasks[shardId] = ExecuteShardAsync(retryService.ForShard(shardId));
            }

            tasks[0] = ExecuteSearchCommandAsync(sqlCommand, searchOptions, exportTimeTravel, isSortValueNeeded, cancellationToken);
            SqlSearchQueryResult[] results = await Task.WhenAll(tasks);
            return MergeShardQueryResults(searchOptions, results);

            async Task<SqlSearchQueryResult> ExecuteShardAsync(ISqlRetryService shardRetryService)
            {
                using var command = CloneSearchCommand(sqlCommand);
                SqlSearchQueryResult result = null;
                await shardRetryService.ExecuteSql(
                    command,
                    async (cmd, cancel) => result = await ExecuteSearchCommandAsync(cmd, searchOptions, exportTimeTravel, isSortValueNeeded, cancel),
                    _logger,
                    null,
                    cancellationToken,
                    isReadOnly: true);
                return result;
            }
        }

        internal static SqlCommand CloneSearchCommand(SqlCommand command)
        {
            SqlCommand clone = command.Clone();
            clone.Connection = null;
            clone.Transaction = null;
            return clone;
        }

        internal SqlSearchQueryResult MergeShardQueryResults(SqlSearchOptions searchOptions, IReadOnlyList<SqlSearchQueryResult> shardResults)
        {
            if (searchOptions.CountOnly)
            {
                if (shardResults.Any(result => !result.TotalCount.HasValue))
                {
                    throw new InvalidOperationException("A shard did not return the requested search count.");
                }

                long count = shardResults.Sum(result => (long)result.TotalCount.Value);
                if (count > int.MaxValue)
                {
                    _logger.LogWarning("Invalid Search Operation (SearchCountResultsExceedLimit)");
                    throw new InvalidSearchOperationException(string.Format(Core.Resources.SearchCountResultsExceedLimit, count, int.MaxValue));
                }

                return new SqlSearchQueryResult { TotalCount = (int)count };
            }

            var comparer = Comparer<(SearchResultEntry Entry, int Shard)>.Create((left, right) =>
            {
                foreach (var (parameter, order) in searchOptions.Sort)
                {
                    int comparison = parameter.Name switch
                    {
                        SearchParameterNames.ResourceType => _model.GetResourceTypeId(left.Entry.Resource.ResourceTypeName).CompareTo(_model.GetResourceTypeId(right.Entry.Resource.ResourceTypeName)),
                        SearchParameterNames.LastUpdated => left.Entry.Resource.ResourceSurrogateId.CompareTo(right.Entry.Resource.ResourceSurrogateId),
                        _ => throw new InvalidOperationException("Unsupported sharded search sort."),
                    };
                    if (comparison != 0)
                    {
                        return order == SortOrder.Ascending ? comparison : -comparison;
                    }
                }

                return left.Shard.CompareTo(right.Shard);
            });
            var matches = shardResults.SelectMany((result, shard) => result.MatchedResources.Select(entry => (Entry: entry, Shard: shard)))
                .OrderBy(item => item, comparer)
                .Take(searchOptions.MaxItemCount)
                .Select(item => item.Entry)
                .ToList();

            // Sharded continuation tokens are not supported in this POC. Keep paging state local to each shard.
            return new SqlSearchQueryResult
            {
                MatchedResources = matches,
                IncludedResources = new List<SearchResultEntry>(),
                MatchedResourceSurrogateIdStart = matches.Count == 0 ? null : matches[0].Resource.ResourceSurrogateId,
                ContinuationResourceTypeId = matches.Count == 0 ? null : _model.GetResourceTypeId(matches[^1].Resource.ResourceTypeName),
                ContinuationResourceSurrogateId = matches.Count == 0 ? null : matches[^1].Resource.ResourceSurrogateId,
                IsPartial = shardResults.Any(result => result.IsPartial),
            };
        }

        /// <summary>
        /// Executes a prepared search command and consumes its reader, returning records and paging data without constructing a search result.
        /// </summary>
        private async Task<SqlSearchQueryResult> ExecuteSearchCommandAsync(SqlCommand sqlCommand, SqlSearchOptions searchOptions, bool exportTimeTravel, bool isSortValueNeeded, CancellationToken cancellationToken)
        {
            using var reader = await sqlCommand.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
            if (searchOptions.CountOnly)
            {
                await reader.ReadAsync(cancellationToken);
                long count = reader.GetInt64(0);
                if (count > int.MaxValue)
                {
                    _requestContextAccessor.RequestContext.BundleIssues.Add(
                        new OperationOutcomeIssue(
                            OperationOutcomeConstants.IssueSeverity.Error,
                            OperationOutcomeConstants.IssueType.NotSupported,
                            string.Format(Core.Resources.SearchCountResultsExceedLimit, count, int.MaxValue)));

                    _logger.LogWarning("Invalid Search Operation (SearchCountResultsExceedLimit)");
                    throw new InvalidSearchOperationException(string.Format(Core.Resources.SearchCountResultsExceedLimit, count, int.MaxValue));
                }

                await reader.NextResultAsync(cancellationToken);
                return new SqlSearchQueryResult { TotalCount = (int)count };
            }

            var matchedResources = new List<SearchResultEntry>(searchOptions.MaxItemCount);
            var includedResources = new List<SearchResultEntry>(searchOptions.IncludeCount);
            short? newContinuationType = null;
            long? newContinuationId = null;
            bool moreResults = false;
            int matchCount = 0;
            long? matchedResourceSurrogateIdStart = null;
            string sortValue = null;
            var isResultPartial = false;

            while (await reader.ReadAsync(cancellationToken))
            {
                ReadWrapper(
                    reader,
                    exportTimeTravel,
                    searchOptions.PreparedVectorQuery != null,
                    out short resourceTypeId,
                    out string resourceId,
                    out int version,
                    out bool isDeleted,
                    out long resourceSurrogateId,
                    out string requestMethod,
                    out bool isMatch,
                    out bool isPartialEntry,
                    out bool isRawResourceMetaSet,
                    out string searchParameterHash,
                    out byte[] rawResourceBytes,
                    out bool isInvisible,
                    out bool isHistory,
                    out double? semanticDistance);

                if (isInvisible)
                {
                    continue;
                }

                // The extra match signals that another page exists but is not returned.
                if (matchCount >= searchOptions.MaxItemCount && isMatch)
                {
                    moreResults = true;
                    continue;
                }

                Lazy<string> rawResource = new Lazy<string>(() => string.Empty);
                if (!searchOptions.OnlyIds)
                {
                    rawResource = new Lazy<string>(() =>
                    {
                        using var rawResourceStream = new MemoryStream(rawResourceBytes);
                        var decompressedResource = _compressedRawResourceConverter.ReadCompressedRawResource(rawResourceStream);

                        _logger.LogDebug("{NameOfResourceSurrogateId}: {ResourceSurrogateId}; {NameOfResourceTypeId}: {ResourceTypeId}; Decompressed length: {RawResourceLength}", nameof(resourceSurrogateId), resourceSurrogateId, nameof(resourceTypeId), resourceTypeId, decompressedResource.Length);

                        if (string.IsNullOrEmpty(decompressedResource))
                        {
                            decompressedResource = MissingResourceFactory.CreateJson(resourceId, _model.GetResourceTypeName(resourceTypeId), "warning", "incomplete");
                            _requestContextAccessor.SetMissingResourceCode(System.Net.HttpStatusCode.PartialContent);
                        }

                        return decompressedResource;
                    });
                }

                if (isMatch)
                {
                    newContinuationType = resourceTypeId;
                    newContinuationId = resourceSurrogateId;
                    if (!matchedResourceSurrogateIdStart.HasValue)
                    {
                        matchedResourceSurrogateIdStart = resourceSurrogateId;
                    }

                    if (matchCount == searchOptions.MaxItemCount - 1 && IsScoreSort(searchOptions) && semanticDistance.HasValue)
                    {
                        sortValue = semanticDistance.Value.ToString("R", CultureInfo.InvariantCulture);
                    }
                    else if (matchCount == searchOptions.MaxItemCount - 1 && isSortValueNeeded)
                    {
                        var tempSortValue = reader.GetValue(SortValueColumnName);
                        sortValue = (tempSortValue as DateTime?) != null ? (tempSortValue as DateTime?).Value.ToString("o") : tempSortValue.ToString();
                    }

                    matchCount++;
                    var resourceWrapper = new ResourceWrapper(
                        resourceId,
                        version.ToString(CultureInfo.InvariantCulture),
                        _model.GetResourceTypeName(resourceTypeId),
                        searchOptions.OnlyIds ? null : new RawResource(rawResource, FhirResourceFormat.Json, isMetaSet: isRawResourceMetaSet),
                        new ResourceRequest(requestMethod),
                        resourceSurrogateId.ToLastUpdated(),
                        isDeleted,
                        null,
                        null,
                        null,
                        searchParameterHash,
                        resourceSurrogateId)
                    {
                        IsHistory = isHistory,
                    };

                    decimal? semanticScore = null;
                    if (semanticDistance.HasValue)
                    {
                        semanticScore = NormalizeCosineDistance(semanticDistance.Value);
                    }

                    matchedResources.Add(new SearchResultEntry(resourceWrapper, SearchEntryMode.Match, semanticScore));
                }
                else
                {
                    includedResources.Add(new SearchResultEntry(
                        new ResourceWrapper(
                            resourceId,
                            version.ToString(CultureInfo.InvariantCulture),
                            _model.GetResourceTypeName(resourceTypeId),
                            searchOptions.OnlyIds ? null : new RawResource(rawResource, FhirResourceFormat.Json, isMetaSet: isRawResourceMetaSet),
                            new ResourceRequest(requestMethod),
                            resourceSurrogateId.ToLastUpdated(),
                            isDeleted,
                            null,
                            null,
                            null,
                            searchParameterHash,
                            resourceSurrogateId),
                        SearchEntryMode.Include));
                }

                isResultPartial = isResultPartial || isPartialEntry;
            }

            if (!searchOptions.IncludesOperationSupported && includedResources.Count > searchOptions.IncludeCount)
            {
                includedResources.RemoveRange(searchOptions.IncludeCount, includedResources.Count - searchOptions.IncludeCount);
                isResultPartial = true;
            }

            // Advance to receive SQL info messages before disposing the reader.
            await reader.NextResultAsync(cancellationToken);

            return new SqlSearchQueryResult
            {
                MatchedResources = matchedResources,
                IncludedResources = includedResources,
                ContinuationResourceTypeId = newContinuationType,
                ContinuationResourceSurrogateId = newContinuationId,
                MatchedResourceSurrogateIdStart = matchedResourceSurrogateIdStart,
                MoreResults = moreResults,
                SortValue = sortValue,
                IsPartial = isResultPartial,
            };
        }

        private static bool ContainsStartSurrogateId(SqlSearchOptions options)
        {
            IReadOnlyList<(string Param, string Value)> hints = options.QueryHints;
            return hints.Any(x => string.Equals(KnownQueryParameterNames.StartSurrogateId, x.Param, StringComparison.OrdinalIgnoreCase));
        }

        private void PopulateSqlCommandFromQueryHints(SqlSearchOptions options, SqlCommand command)
        {
            IReadOnlyList<(string Param, string Value)> hints = options.QueryHints;

            var resourceTypeId = _model.GetResourceTypeId(hints.First(x => x.Param == KnownQueryParameterNames.Type).Value);
            var startId = long.Parse(hints.First(x => x.Param == KnownQueryParameterNames.StartSurrogateId).Value);
            var endId = long.Parse(hints.First(x => x.Param == KnownQueryParameterNames.EndSurrogateId).Value);
            var globalStr = hints.FirstOrDefault(x => x.Param == KnownQueryParameterNames.GlobalEndSurrogateId).Value;
            var globalEndId = string.IsNullOrEmpty(globalStr) ? null : (long?)long.Parse(globalStr);

            PopulateSqlCommandFromQueryHints(command, resourceTypeId, startId, endId, globalEndId, options.ResourceVersionTypes.HasFlag(ResourceVersionType.History), options.ResourceVersionTypes.HasFlag(ResourceVersionType.SoftDeleted));
        }

        private static void PopulateSqlCommandFromQueryHints(SqlCommand command, short resourceTypeId, long startId, long endId, long? globalEndId, bool? includeHistory, bool? includeDeleted)
        {
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = "dbo.GetResourcesByTypeAndSurrogateIdRange";
            command.Parameters.AddWithValue("@ResourceTypeId", resourceTypeId);
            command.Parameters.AddWithValue("@StartId", startId);
            command.Parameters.AddWithValue("@EndId", endId);
            if (globalEndId.HasValue)
            {
                command.Parameters.AddWithValue("@GlobalEndId", globalEndId.Value);
            }

            command.Parameters.AddWithValue("@IncludeHistory", includeHistory);
            command.Parameters.AddWithValue("@IncludeDeleted", includeDeleted);
        }

        public override Task<SearchResult> SearchBySurrogateIdRange(string resourceType, long startId, long endId, CancellationToken cancellationToken)
        {
            return SearchBySurrogateIdRange(resourceType, startId, endId, null, null, cancellationToken, false, false);
        }

        /// <summary>
        /// Searches for resources by their type and surrogate id and optionally a searchParamHash and will return resources
        /// </summary>
        /// <param name="resourceType">The resource type to search</param>
        /// <param name="startId">The lower bound for surrogate ids to find</param>
        /// <param name="endId">The upper bound for surrogate ids to find</param>
        /// <param name="windowStartId">The lower bound for the window of time to consider for historical records</param>
        /// <param name="windowEndId">The upper bound for the window of time to consider for historical records</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="includeHistory">Return historical records that match the other parameters.</param>
        /// <param name="includeDeleted">Return deleted records that match the other parameters.</param>
        /// <returns>All resources with surrogate ids greater than or equal to startId and less than or equal to endId. If windowEndId is set it will return the most recent version of a resource that was created before windowEndId that is within the range of startId to endId.</returns>
        public async Task<SearchResult> SearchBySurrogateIdRange(string resourceType, long startId, long endId, long? windowStartId, long? windowEndId, CancellationToken cancellationToken, bool includeHistory = false, bool includeDeleted = false)
        {
            var resourceTypeId = _model.GetResourceTypeId(resourceType);
            using var sqlCommand = new SqlCommand();
            sqlCommand.CommandTimeout = GetSurrogateIdRangeCommandTimeout();
            PopulateSqlCommandFromQueryHints(sqlCommand, resourceTypeId, startId, endId, windowEndId, includeHistory, includeDeleted);
            LogSqlCommand(sqlCommand);
            List<SearchResultEntry> resources = null;
            await _sqlRetryService.ExecuteSql(
                sqlCommand,
                async (cmd, cancel) =>
                {
                    using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancel);
                    resources = new List<SearchResultEntry>();
                    while (await reader.ReadAsync(cancel))
                    {
                        ReadWrapper(
                            reader,
                            true,
                            false,
                            out short _,
                            out string resourceId,
                            out int version,
                            out bool isDeleted,
                            out long resourceSurrogateId,
                            out string requestMethod,
                            out bool isMatch,
                            out bool isPartialEntry,
                            out bool isRawResourceMetaSet,
                            out string searchParameterHash,
                            out byte[] rawResourceBytes,
                            out bool isInvisible,
                            out bool isHistory,
                            out double? _);

                        if (isInvisible)
                        {
                            continue;
                        }

                        using var rawResourceStream = new MemoryStream(rawResourceBytes);
                        var rawResource = _compressedRawResourceConverter.ReadCompressedRawResource(rawResourceStream);

                        if (string.IsNullOrEmpty(rawResource))
                        {
                            rawResource = MissingResourceFactory.CreateJson(resourceId, _model.GetResourceTypeName(resourceTypeId), "warning", "incomplete");
                            _requestContextAccessor.SetMissingResourceCode(System.Net.HttpStatusCode.PartialContent);
                        }

                        resources.Add(new SearchResultEntry(
                            new ResourceWrapper(
                                resourceId,
                                version.ToString(CultureInfo.InvariantCulture),
                                resourceType,
                                new RawResource(rawResource, FhirResourceFormat.Json, isMetaSet: isRawResourceMetaSet),
                                new ResourceRequest(requestMethod),
                                resourceSurrogateId.ToLastUpdated(),
                                isDeleted,
                                null,
                                null,
                                null,
                                searchParameterHash,
                                resourceSurrogateId)
                            {
                                IsHistory = isHistory,
                            },
                            isMatch ? SearchEntryMode.Match : SearchEntryMode.Include));
                    }

                    return;
                },
                _logger,
                null,
                cancellationToken);
            return new SearchResult(resources, null, null, new List<Tuple<string, string>>()) { TotalCount = resources.Count };
        }

        /// <summary>
        /// Strips diagnostic preamble lines (SET STATISTICS, DECLARE, OPTION (RECOMPILE), timeout comments)
        /// and normalizes leading ;WITH to WITH, producing a query body suitable for Query Store text matching.
        /// </summary>
        private static string StripQueryPreambleLines(string queryText)
        {
            if (string.IsNullOrWhiteSpace(queryText))
            {
                return string.Empty;
            }

            var lines = queryText.Split(NewLineSeparators, StringSplitOptions.None);
            var sb = new StringBuilder(queryText.Length);
            bool hasContent = false;
            int pendingNewlines = 0;
            foreach (var line in lines)
            {
                ReadOnlySpan<char> trimmed = line.AsSpan().Trim();

                // Track blank lines but defer emitting them
                if (trimmed.IsEmpty)
                {
                    if (hasContent)
                    {
                        pendingNewlines++;
                    }

                    continue;
                }

                // Skip SET STATISTICS lines
                if (trimmed.StartsWith("SET STATISTICS IO", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("SET STATISTICS TIME", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Skip all DECLARE lines
                if (trimmed.StartsWith("DECLARE ", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Skip OPTION (RECOMPILE) and execution timeout comments
                if (trimmed.StartsWith("OPTION (RECOMPILE)", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("-- execution timeout", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Emit deferred newlines only when another content line follows
                if (hasContent)
                {
                    // Always emit one newline to separate from previous line,
                    // plus at most one additional blank line if there were blank lines
                    sb.Append("\r\n");
                    if (pendingNewlines > 0)
                    {
                        sb.Append("\r\n");
                    }
                }

                pendingNewlines = 0;

                // Replace ;WITH with WITH using slicing instead of string.Replace
                if (trimmed.StartsWith(";WITH", StringComparison.OrdinalIgnoreCase))
                {
                    int semiPos = line.IndexOf(';', StringComparison.Ordinal);
                    sb.Append(line.AsSpan(0, semiPos));
                    sb.Append(line.AsSpan(semiPos + 1));
                }
                else
                {
                    sb.Append(line);
                }

                hasContent = true;
            }

            return sb.ToString().Trim();
        }

        /// <summary>
        /// Splits a normalized query text into search fragments for Query Store lookup.
        /// Query Store splits multi-statement batches at INSERT INTO @FilteredData boundaries.
        /// </summary>
        internal static List<string> SplitIntoSearchFragments(string normalizedQueryText)
        {
            const string BatchSeparator = "INSERT INTO @FilteredData";
            var searchFragments = new List<string>();

            int separatorIndex = normalizedQueryText.IndexOf(BatchSeparator, StringComparison.OrdinalIgnoreCase);
            if (separatorIndex < 0)
            {
                searchFragments.Add(normalizedQueryText);
            }
            else
            {
                int insertLineEnd = normalizedQueryText.IndexOfAny(['\r', '\n'], separatorIndex);
                if (insertLineEnd < 0)
                {
                    insertLineEnd = normalizedQueryText.Length;
                }

                string firstSegment = normalizedQueryText[..insertLineEnd].Trim();
                if (firstSegment.Length > 0)
                {
                    searchFragments.Add(firstSegment);
                }

                string remainingSegment = normalizedQueryText[insertLineEnd..].Trim();
                if (remainingSegment.Length > 0)
                {
                    searchFragments.Add(remainingSegment);
                }
            }

            return searchFragments;
        }

        /// <summary>
        /// Removes all whitespace characters (tab/CHAR(9), LF/CHAR(10), VT/CHAR(11), FF/CHAR(12),
        /// CR/CHAR(13), space/CHAR(32), and any other Unicode whitespace matched by <c>\s</c>) from the text.
        /// This enables robust whitespace-insensitive comparison between the local query text and what
        /// SQL Server Query Store may store — different database engines or drivers can add or reformat
        /// whitespace in unpredictable ways, so the safest comparison strips all whitespace entirely
        /// rather than trying to collapse or normalise it.
        /// The SQL side mirrors this by stripping CHAR(9)/CHAR(10)/CHAR(11)/CHAR(12)/CHAR(13)/CHAR(32).
        /// </summary>
        internal static string StripAllWhitespace(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            return WhitespacePattern.Replace(text, string.Empty);
        }

        /// <summary>
        /// Strips the <c>dbo.</c> schema prefix from a stored procedure name so it matches
        /// what SQL Server Query Store records in <c>sys.query_store_query_text.query_sql_text</c>.
        /// Query Store stores only the bare procedure name without the schema qualifier.
        /// The comparison is case-insensitive to handle mixed-case schemas such as <c>DBO.</c>.
        /// If the name has no <c>dbo.</c> prefix (or no prefix at all) it is returned unchanged.
        /// </summary>
        internal static string StripDboSchemaPrefix(string procName) =>
            procName?.Replace("dbo.", string.Empty, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Returns the column names used for filtered statistics on the given search parameter table.
        /// Only tables that benefit from per-resource-type filtered statistics are included.
        /// </summary>
        /// <param name="table">The fully-qualified table name (e.g. <c>dbo.TokenSearchParam</c>).</param>
        /// <returns>The set of column names, or an empty set when the table does not support filtered stats.</returns>
        internal static HashSet<string> GetKeyColumns(string table)
        {
            var results = new HashSet<string>();
            if (table == VLatest.StringSearchParam.TableName)
            {
                results.Add(VLatest.StringSearchParam.Text.Metadata.Name);
            }
            else if (table == VLatest.TokenSearchParam.TableName)
            {
                results.Add(VLatest.TokenSearchParam.Code.Metadata.Name);
            }
            else if (table == VLatest.DateTimeSearchParam.TableName)
            {
                results.Add(VLatest.DateTimeSearchParam.StartDateTime.Metadata.Name);
                results.Add(VLatest.DateTimeSearchParam.EndDateTime.Metadata.Name);
            }
            else if (table == VLatest.NumberSearchParam.TableName)
            {
                results.Add(VLatest.NumberSearchParam.LowValue.Metadata.Name);
                results.Add(VLatest.NumberSearchParam.HighValue.Metadata.Name);
            }
            else if (table == VLatest.QuantitySearchParam.TableName)
            {
                results.Add(VLatest.QuantitySearchParam.LowValue.Metadata.Name);
                results.Add(VLatest.QuantitySearchParam.HighValue.Metadata.Name);
            }
            else if (table == VLatest.ReferenceSearchParam.TableName)
            {
                results.Add(VLatest.ReferenceSearchParam.ReferenceResourceId.Metadata.Name);
            }

            return results;
        }

        /// <summary>
        /// Extracts the parameter hash value from a query text that contains a
        /// <c>/* HASH {base64hash} params=... */</c> comment embedded by <see cref="Expressions.Visitors.QueryGenerators.SqlQueryGenerator"/>,
        /// optionally annotated with a <c>fhir=...</c> query shape.
        /// Returns <c>null</c> if no hash comment is found.
        /// </summary>
        internal static string ExtractParameterHash(string queryText)
        {
            if (string.IsNullOrEmpty(queryText))
            {
                return null;
            }

            // ParametersHashStart/End are always emitted in fixed uppercase by SqlQueryGenerator,
            // so use Ordinal (not OrdinalIgnoreCase) to avoid matching arbitrary user-authored
            // lowercase comments such as "/* hash ... */".
            int hashStart = queryText.IndexOf(Expressions.Visitors.QueryGenerators.SqlQueryGenerator.ParametersHashStart, StringComparison.Ordinal);
            if (hashStart < 0)
            {
                return null;
            }

            int valueStart = hashStart + Expressions.Visitors.QueryGenerators.SqlQueryGenerator.ParametersHashStart.Length;
            int hashEnd = queryText.IndexOf(Expressions.Visitors.QueryGenerators.SqlQueryGenerator.ParametersHashEnd, valueStart, StringComparison.Ordinal);
            if (hashEnd < 0)
            {
                return null;
            }

            // Extract just the base64 hash, stopping at the space before "params="
            string hashAndParams = queryText[valueStart..hashEnd];
            int spaceIndex = hashAndParams.IndexOf(' ', StringComparison.Ordinal);
            string hash = spaceIndex >= 0 ? hashAndParams[..spaceIndex] : hashAndParams;

            // Guard against an empty/whitespace-only hash, which would make the downstream
            // LIKE '%/* HASH {hash}%' filter match every hash-bearing row.
            return string.IsNullOrWhiteSpace(hash) ? null : hash;
        }

        /// <summary>
        /// Runs <see cref="LogQueryStoreByTextAsync"/> as a fire-and-forget background task so the
        /// diagnostic Query Store lookup never blocks or fails the originating search request.
        /// </summary>
        private void FireAndForgetQueryStoreLookup(string queryText, bool isStoredProcedure, long executionTime)
        {
            // Circuit breaker: if too many consecutive lookups have failed/timed out, the database is
            // likely overloaded. Suspend Query Store enrichment for a cooldown window so diagnostics
            // don't compound the problem. The slow query is still logged below — only the enrichment
            // is skipped. When the cooldown elapses, the breaker closes and lookups resume (bounded by
            // the concurrency gate below); the failure counter stays elevated, so the next failure
            // re-opens the breaker while any success fully resets it.
            if (!TryEnterQueryStoreCircuit())
            {
                _logger.LogWarning(
                    "Long-running SQL ({ElapsedMilliseconds}ms). Query={Query} QueryStoreStats={QueryStoreStats}",
                    executionTime,
                    queryText,
                    "Skipped: diagnostic circuit breaker open (database appears overloaded).");
                return;
            }

            // Try-or-skip: grab a diagnostic slot without waiting. If all slots are already taken,
            // skip the expensive Query Store enrichment (which opens a new DB connection) rather than
            // queueing it. This prevents a burst of long-running queries from each opening a diagnostic
            // connection and storming the server. We still emit the long-running warning so the slow
            // query is never lost — only the enrichment is dropped.
            if (!_queryStoreLookupGate.Wait(0))
            {
                _logger.LogWarning(
                    "Long-running SQL ({ElapsedMilliseconds}ms). Query={Query} QueryStoreStats={QueryStoreStats}",
                    executionTime,
                    queryText,
                    "Skipped: diagnostic concurrency limit reached.");
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    // CancellationToken fires at 2s; CommandTimeout at 5s is backup.
                    using var loggingCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

                    await LogQueryStoreByTextAsync(
                        queryText,
                        isStoredProcedure,
                        QueryStoreLookupTimeoutSeconds,
                        executionTime,
                        loggingCts.Token);

                    // A single success closes the breaker and clears the consecutive-failure count.
                    RecordQueryStoreSuccess();
                }
                catch (Exception ex)
                {
                    // The Query Store lookup is best-effort diagnostics. Swallow any failure so the
                    // fire-and-forget task never surfaces an unobserved exception. The exception is
                    // passed to the logger (queryable via env_ex_* columns), so it isn't repeated in the message.
                    // Count the failure toward the circuit breaker so a truly overloaded DB trips it.
                    RecordQueryStoreFailure();

                    _logger.LogWarning(
                        ex,
                        "Long-running SQL ({ElapsedMilliseconds}ms). Query={Query} QueryStoreStats={QueryStoreStats}",
                        executionTime,
                        queryText,
                        "Query Store lookup failed.");
                }
                finally
                {
                    // Always release the slot, even if the lookup threw, so the diagnostic gate
                    // can't leak slots and permanently disable long-running query logging.
                    _queryStoreLookupGate.Release();
                }
            });
        }

        /// <summary>
        /// Diagnostic circuit breaker gate. Returns <c>true</c> when a Query Store lookup is allowed
        /// to proceed. The breaker is "open" (returns <c>false</c>) once
        /// <see cref="QueryStoreCircuitBreakerFailureThreshold"/> consecutive failures have occurred,
        /// and stays open until the <see cref="QueryStoreCircuitBreakerCooldown"/> deadline. When the
        /// cooldown elapses, the first caller to observe it atomically clears the deadline and the
        /// breaker closes, so subsequent callers proceed as well (bounded by the concurrency gate).
        /// The consecutive-failure counter is not reset by this transition, so the next
        /// <see cref="RecordQueryStoreFailure"/> immediately re-opens the breaker, while any
        /// <see cref="RecordQueryStoreSuccess"/> fully resets it.
        /// </summary>
        internal static bool TryEnterQueryStoreCircuit()
        {
            long openUntil = Interlocked.Read(ref _queryStoreCircuitOpenUntilTicks);
            if (openUntil == 0)
            {
                // Breaker closed — normal operation.
                return true;
            }

            if (DateTime.UtcNow.Ticks < openUntil)
            {
                // Still within the cooldown window — stay open.
                return false;
            }

            // Cooldown elapsed. Close the breaker by atomically clearing the deadline. The caller that
            // wins the CAS performs the transition and proceeds; a concurrent caller that reads the
            // stale deadline loses the CAS and is skipped for this pass, but any later caller reads 0
            // (closed) and proceeds normally. The failure counter is left intact, so a subsequent
            // failure re-opens the breaker while a success resets it.
            return Interlocked.CompareExchange(ref _queryStoreCircuitOpenUntilTicks, 0, openUntil) == openUntil;
        }

        /// <summary>
        /// Records a successful Query Store lookup: resets the consecutive-failure counter and closes
        /// the circuit breaker. Any single success from any thread fully recovers the breaker.
        /// </summary>
        internal static void RecordQueryStoreSuccess()
        {
            Interlocked.Exchange(ref _queryStoreConsecutiveFailures, 0);
            Interlocked.Exchange(ref _queryStoreCircuitOpenUntilTicks, 0);
        }

        /// <summary>
        /// Records a failed/timed-out Query Store lookup. Once the consecutive-failure count reaches
        /// <see cref="QueryStoreCircuitBreakerFailureThreshold"/>, the breaker opens for
        /// <see cref="QueryStoreCircuitBreakerCooldown"/>. Because the count is not reset on the
        /// open-to-closed transition, the first failure after a cooldown re-opens the breaker for
        /// another window.
        /// </summary>
        internal static void RecordQueryStoreFailure()
        {
            int failures = Interlocked.Increment(ref _queryStoreConsecutiveFailures);
            if (failures >= QueryStoreCircuitBreakerFailureThreshold)
            {
                Interlocked.Exchange(
                    ref _queryStoreCircuitOpenUntilTicks,
                    DateTime.UtcNow.Add(QueryStoreCircuitBreakerCooldown).Ticks);
            }
        }

        /// <summary>
        /// Test-only seam: deterministically seeds the diagnostic circuit breaker's static state so
        /// unit tests can exercise the open/cooldown/probe transitions without waiting real time.
        /// </summary>
        internal static void SetQueryStoreCircuitStateForTests(int consecutiveFailures, long openUntilTicks)
        {
            Interlocked.Exchange(ref _queryStoreConsecutiveFailures, consecutiveFailures);
            Interlocked.Exchange(ref _queryStoreCircuitOpenUntilTicks, openUntilTicks);
        }

        /// <summary>
        /// Test-only seam: reads the diagnostic circuit breaker's open deadline (0 when closed) so
        /// unit tests can assert that a probe cleared it.
        /// </summary>
        internal static long GetQueryStoreCircuitOpenUntilTicksForTests()
        {
            return Interlocked.Read(ref _queryStoreCircuitOpenUntilTicks);
        }

        private async Task LogQueryStoreByTextAsync(
            string queryText,
            bool isStoredProcedure,
            int timeoutSeconds,
            long executionTime,
            CancellationToken ct)
        {
            // Create a NEW connection for this diagnostic query
            await _sqlRetryService.ExecuteSql(
                async (connection, cancel, sqlException) =>
                {
                    using var cmd = connection.CreateCommand();
                    cmd.CommandType = CommandType.Text;
                    cmd.CommandTimeout = timeoutSeconds;

                    var sb = new StringBuilder();

                    if (isStoredProcedure)
                    {
                        // For stored procedures, use OBJECT_ID to filter directly by the procedure's
                        // hash/identity in Query Store. This avoids the expensive LIKE scan on
                        // query_sql_text entirely, since Query Store records object_id for every
                        // statement executed inside a stored procedure.
                        string procName = StripDboSchemaPrefix(queryText);

                        cmd.CommandText = @"
                DECLARE @CutoffTime datetimeoffset = DATEADD(HOUR, -1, SYSUTCDATETIME());

                SELECT TOP (5)
                    rs.count_executions,
                    rs.avg_duration / 1000.0 AS avg_duration_ms,
                    rs.avg_cpu_time / 1000.0 AS avg_cpu_ms,
                    rs.avg_logical_io_reads,
                    rs.avg_physical_io_reads,
                    rs.avg_logical_io_writes,
                    rs.avg_rowcount,
                    rs.max_duration / 1000.0 AS max_duration_ms,
                    rs.last_execution_time,
                    p.plan_id,
                    q.query_id
                FROM sys.query_store_query q
                JOIN sys.query_store_plan p ON p.query_id = q.query_id
                JOIN sys.query_store_runtime_stats rs ON rs.plan_id = p.plan_id
                WHERE q.object_id = OBJECT_ID(@ProcName)
                    AND rs.last_execution_time >= @CutoffTime
                ORDER BY rs.last_execution_time DESC;";

                        cmd.Parameters.AddWithValue("@ProcName", procName);

                        using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                        await AppendQueryStoreResults(reader, sb, 0, 1, "StoredProc", ct);
                    }
                    else
                    {
                        // For ad-hoc queries, split into fragments (include queries have 2 statements
                        // split at INSERT INTO @FilteredData). For each fragment individually:
                        //  - If it contains a parameter hash comment: use the hash for a fast LIKE lookup
                        //  - If hash lookup returns nothing: fall back to the expensive REPLACE+LIKE
                        //  - If it has no hash: filter OUT hash-bearing rows to reduce the LIKE scan set
                        var normalizedText = StripQueryPreambleLines(queryText);
                        var searchFragments = SplitIntoSearchFragments(normalizedText);

                        // NOTE: The three lookup SQL strings below (HashLookupSql,
                        // TextLookupWithHashExclusionSql, TextLookupSql) share an identical
                        // SELECT / FROM / JOIN / ORDER BY structure and only differ in their WHERE
                        // clause. Any column, cutoff-window, or index-hint change must be applied to
                        // all three to avoid drift.
                        //
                        // SQL for the fast hash-based lookup (no REPLACE chain needed).
                        const string HashLookupSql = @"
                DECLARE @CutoffTime datetimeoffset = DATEADD(HOUR, -1, SYSUTCDATETIME());

                SELECT TOP (5)
                    rs.count_executions,
                    rs.avg_duration / 1000.0 AS avg_duration_ms,
                    rs.avg_cpu_time / 1000.0 AS avg_cpu_ms,
                    rs.avg_logical_io_reads,
                    rs.avg_physical_io_reads,
                    rs.avg_logical_io_writes,
                    rs.avg_rowcount,
                    rs.max_duration / 1000.0 AS max_duration_ms,
                    rs.last_execution_time,
                    p.plan_id,
                    q.query_id
                FROM sys.query_store_query_text qt
                JOIN sys.query_store_query q ON q.query_text_id = qt.query_text_id
                JOIN sys.query_store_plan p ON p.query_id = q.query_id
                JOIN sys.query_store_runtime_stats rs ON rs.plan_id = p.plan_id
                WHERE qt.query_sql_text LIKE '%' + @HashFilter + '%'
                    AND rs.last_execution_time >= @CutoffTime
                ORDER BY rs.last_execution_time DESC;";

                        // SQL for the expensive REPLACE+LIKE fallback.
                        // For fragments without a hash, also filter OUT hash-bearing rows to reduce scan set.
                        const string TextLookupWithHashExclusionSql = @"
                DECLARE @CutoffTime datetimeoffset = DATEADD(HOUR, -1, SYSUTCDATETIME());

                SELECT TOP (5)
                    rs.count_executions,
                    rs.avg_duration / 1000.0 AS avg_duration_ms,
                    rs.avg_cpu_time / 1000.0 AS avg_cpu_ms,
                    rs.avg_logical_io_reads,
                    rs.avg_physical_io_reads,
                    rs.avg_logical_io_writes,
                    rs.avg_rowcount,
                    rs.max_duration / 1000.0 AS max_duration_ms,
                    rs.last_execution_time,
                    p.plan_id,
                    q.query_id
                FROM sys.query_store_query_text qt
                JOIN sys.query_store_query q ON q.query_text_id = qt.query_text_id
                JOIN sys.query_store_plan p ON p.query_id = q.query_id
                JOIN sys.query_store_runtime_stats rs ON rs.plan_id = p.plan_id
                WHERE @NormalizedText <> ''
                    -- The '/* HASH ' literal below must stay in sync with
                    -- SqlQueryGenerator.ParametersHashStart (SQL const strings cannot reference the C# constant).
                    AND qt.query_sql_text NOT LIKE '%/* HASH %'
                    AND replace(replace(replace(replace(replace(replace(qt.query_sql_text, char(9), ''), char(10), ''), char(11), ''), char(12), ''), char(13), ''), char(32), '') LIKE '%' + @NormalizedText + '%'
                    AND rs.last_execution_time >= @CutoffTime
                ORDER BY rs.last_execution_time DESC;";

                        // SQL for the expensive REPLACE+LIKE fallback (no hash exclusion,
                        // used when hash lookup found nothing for a hash-bearing fragment).
                        const string TextLookupSql = @"
                DECLARE @CutoffTime datetimeoffset = DATEADD(HOUR, -1, SYSUTCDATETIME());

                SELECT TOP (5)
                    rs.count_executions,
                    rs.avg_duration / 1000.0 AS avg_duration_ms,
                    rs.avg_cpu_time / 1000.0 AS avg_cpu_ms,
                    rs.avg_logical_io_reads,
                    rs.avg_physical_io_reads,
                    rs.avg_logical_io_writes,
                    rs.avg_rowcount,
                    rs.max_duration / 1000.0 AS max_duration_ms,
                    rs.last_execution_time,
                    p.plan_id,
                    q.query_id
                FROM sys.query_store_query_text qt
                JOIN sys.query_store_query q ON q.query_text_id = qt.query_text_id
                JOIN sys.query_store_plan p ON p.query_id = q.query_id
                JOIN sys.query_store_runtime_stats rs ON rs.plan_id = p.plan_id
                WHERE @NormalizedText <> ''
                    AND replace(replace(replace(replace(replace(replace(qt.query_sql_text, char(9), ''), char(10), ''), char(11), ''), char(12), ''), char(13), ''), char(32), '') LIKE '%' + @NormalizedText + '%'
                    AND rs.last_execution_time >= @CutoffTime
                ORDER BY rs.last_execution_time DESC;";

                        for (int segmentIndex = 0; segmentIndex < searchFragments.Count; segmentIndex++)
                        {
                            string searchFragment = searchFragments[segmentIndex];

                            // Check each fragment individually for an embedded parameter hash.
                            // Include queries split into 2 fragments: fragment 1 (before INSERT INTO @FilteredData)
                            // typically has no hash, fragment 2 (after) has the hash comment.
                            string fragmentHash = ExtractParameterHash(searchFragment);
                            bool fragmentHasHash = fragmentHash != null;
                            int matchCount = 0;

                            if (fragmentHasHash)
                            {
                                // Fast path: search by the embedded parameter hash string.
                                cmd.CommandText = HashLookupSql;
                                cmd.Parameters.Clear();
                                string hashFilter = Expressions.Visitors.QueryGenerators.SqlQueryGenerator.ParametersHashStart + fragmentHash;
                                cmd.Parameters.AddWithValue("@HashFilter", hashFilter);

                                using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                                matchCount = await AppendQueryStoreResults(reader, sb, segmentIndex, searchFragments.Count, "Hash", ct);
                            }

                            // Fall back to REPLACE+LIKE if hash lookup found nothing or fragment has no hash.
                            if (matchCount == 0)
                            {
                                string strippedFragment = StripAllWhitespace(searchFragment);

                                if (strippedFragment.Length > 4000)
                                {
                                    strippedFragment = strippedFragment[..4000];
                                }

                                // Fragments without a hash: exclude hash-bearing query store rows.
                                // Fragments with a hash that had no hash match: search all rows as fallback.
                                if (fragmentHasHash)
                                {
                                    cmd.CommandText = TextLookupSql;
                                }
                                else
                                {
                                    cmd.CommandText = TextLookupWithHashExclusionSql;
                                }

                                cmd.Parameters.Clear();
                                cmd.Parameters.AddWithValue("@NormalizedText", strippedFragment);

                                using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                                await AppendQueryStoreResults(reader, sb, segmentIndex, searchFragments.Count, fragmentHasHash ? "TextFallback" : "TextNoHash", ct);
                            }
                        }
                    }

                    if (sb.Length > 0)
                    {
                        _logger.LogWarning(
                            "Long-running SQL ({ElapsedMilliseconds}ms). Query={Query} QueryStoreStats={QueryStoreStats}",
                            executionTime,
                            queryText,
                            sb.ToString());
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Long-running SQL ({ElapsedMilliseconds}ms). Query={Query} QueryStoreStats={QueryStoreStats}",
                            executionTime,
                            queryText,
                            "No Query Store matches found.");
                    }
                },
                _logger,
                ct,
                isReadOnly: true);
        }

        /// <summary>
        /// Reads Query Store results from a <see cref="SqlDataReader"/> and appends formatted
        /// stats to the <paramref name="sb"/>. Returns the number of matches read.
        /// </summary>
        private static async Task<int> AppendQueryStoreResults(
            SqlDataReader reader,
            StringBuilder sb,
            int segmentIndex,
            int totalSegments,
            string lookupMethod,
            CancellationToken ct)
        {
            int matchIndex = 0;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (await reader.IsDBNullAsync(0, ct).ConfigureAwait(false))
                {
                    continue;
                }

                matchIndex++;
                long planId = reader.GetInt64(9);
                long queryId = reader.GetInt64(10);

                string prefix = totalSegments > 1
                    ? $"  batch[{segmentIndex + 1}] match[{matchIndex}]"
                    : $"  match[{matchIndex}]";

                sb.AppendLine()
                  .Append(prefix)
                  .Append($" lookup={lookupMethod}")
                  .Append($" execs={reader.GetInt64(0)}")
                  .Append($" avgDurMs={Convert.ToDouble(reader.GetValue(1)):F1}")
                  .Append($" avgCpuMs={Convert.ToDouble(reader.GetValue(2)):F1}")
                  .Append($" avgLReads={Convert.ToDouble(reader.GetValue(3)):F0}")
                  .Append($" avgPReads={Convert.ToDouble(reader.GetValue(4)):F0}")
                  .Append($" avgLWrites={Convert.ToDouble(reader.GetValue(5)):F0}")
                  .Append($" avgRows={Convert.ToDouble(reader.GetValue(6)):F0}")
                  .Append($" maxDurMs={Convert.ToDouble(reader.GetValue(7)):F1}")
                  .Append($" lastExec={reader.GetDateTimeOffset(8):o}")
                  .Append($" queryId={queryId}")
                  .Append($" planId={planId}");
            }

            return matchIndex;
        }

        private static (long StartId, long EndId, int Count) ReaderToSurrogateIdRange(SqlDataReader sqlDataReader)
        {
            return (sqlDataReader.GetInt64(1), sqlDataReader.GetInt64(2), sqlDataReader.GetInt32(3));
        }

        public override async Task<IReadOnlyList<(long StartId, long EndId, int Count)>> GetSurrogateIdRanges(string resourceType, long startId, long endId, int rangeSize, int numberOfRanges, bool up, CancellationToken cancellationToken, bool activeOnly = false)
        {
            var resourceTypeId = _model.GetResourceTypeId(resourceType);
            using var sqlCommand = new SqlCommand();
            PopulateGetResourceSurrogateIdRangesCommand(sqlCommand, resourceTypeId, startId, endId, rangeSize, numberOfRanges, up, activeOnly);
            sqlCommand.CommandTimeout = GetSurrogateIdRangeCommandTimeout();
            LogSqlCommand(sqlCommand);
            return await sqlCommand.ExecuteReaderAsync(_sqlRetryService, ReaderToSurrogateIdRange, _logger, cancellationToken);
        }

        private static string ReaderGetUsedResourceTypes(SqlDataReader sqlDataReader)
        {
            return sqlDataReader.GetString(1);
        }

        public override async Task<IReadOnlyList<string>> GetUsedResourceTypes(CancellationToken cancellationToken)
        {
            using var sqlCommand = new SqlCommand("dbo.GetUsedResourceTypes") { CommandType = CommandType.StoredProcedure };
            LogSqlCommand(sqlCommand);
            return await sqlCommand.ExecuteReaderAsync(_sqlRetryService, ReaderGetUsedResourceTypes, _logger, cancellationToken);
        }

        /// <summary>
        /// If no sorting fields are specified, sets the sorting fields to the primary key. (This is either ResourceSurrogateId or ResourceTypeId, ResourceSurrogateId).
        /// If sorting only by ResourceTypeId, adds in ResourceSurrogateId as the second sort column.
        /// If sorting by ResourceSurrogateId and using partitioned tables and searching over a single type, sets the sort to ResourceTypeId, ResourceSurrogateId
        /// </summary>
        /// <param name="searchOptions">The input SearchOptions</param>
        /// <param name="searchExpression">The searchExpression</param>
        /// <returns>If the sort needs to be updated, a new <see cref="SearchOptions"/> instance, otherwise, the same instance as <paramref name="searchOptions"/></returns>
        internal SqlSearchOptions UpdateSort(SqlSearchOptions searchOptions, Expression searchExpression)
        {
            SqlSearchOptions newSearchOptions = searchOptions;
            if (IsRelevanceSort(searchOptions))
            {
                newSearchOptions = searchOptions.CloneSqlSearchOptions();
                newSearchOptions.Sort = new (SearchParameterInfo searchParameterInfo, SortOrder sortOrder)[]
                {
                    (SearchParameterInfo.ScoreSearchParameter, SortOrder.Ascending),
                    (SearchParameterInfo.ResourceTypeSearchParameter, SortOrder.Ascending),
                    (_fakeLastUpdate, SortOrder.Ascending),
                };

                return newSearchOptions;
            }

            if (searchOptions.ResourceVersionTypes.HasFlag(ResourceVersionType.History) && searchOptions.Sort.Any())
            {
                // history is always sorted by _lastUpdated (except for export).
                newSearchOptions = searchOptions.CloneSqlSearchOptions();

                return newSearchOptions;
            }

            if (searchOptions.Sort.Count == 0)
            {
                newSearchOptions = searchOptions.CloneSqlSearchOptions();

                if (_schemaInformation.Current < SchemaVersionConstants.PartitionedTables)
                {
                    newSearchOptions.Sort = new (SearchParameterInfo searchParameterInfo, SortOrder sortOrder)[]
                    {
                        (_fakeLastUpdate, SortOrder.Ascending),
                    };
                }
                else
                {
                    newSearchOptions.Sort = new (SearchParameterInfo searchParameterInfo, SortOrder sortOrder)[]
                    {
                        (SearchParameterInfo.ResourceTypeSearchParameter, SortOrder.Ascending),
                        (_fakeLastUpdate, SortOrder.Ascending),
                    };
                }

                return newSearchOptions;
            }

            if (searchOptions.Sort.Count == 1 && searchOptions.Sort[0].searchParameterInfo.Name == SearchParameterNames.ResourceType)
            {
                // We will not get here unless the schema version is at least SchemaVersionConstants.PartitionedTables.

                // Add _lastUpdated to the sort list so that there is a deterministic key to sort on

                newSearchOptions = searchOptions.CloneSqlSearchOptions();

                newSearchOptions.Sort = new (SearchParameterInfo searchParameterInfo, SortOrder sortOrder)[]
                {
                    (SearchParameterInfo.ResourceTypeSearchParameter, searchOptions.Sort[0].sortOrder),
                    (_fakeLastUpdate, searchOptions.Sort[0].sortOrder),
                };

                return newSearchOptions;
            }

            if (searchOptions.Sort.Count == 1 && searchOptions.Sort[0].searchParameterInfo.Name == SearchParameterNames.LastUpdated && _schemaInformation.Current >= SchemaVersionConstants.PartitionedTables)
            {
                (short? singleAllowedTypeId, BitArray allowedTypes) = TypeConstraintVisitor.Instance.Visit(searchExpression, _model);

                if (singleAllowedTypeId != null && allowedTypes != null)
                {
                    // this means that this search is over a single type.
                    newSearchOptions = searchOptions.CloneSqlSearchOptions();

                    newSearchOptions.Sort = new (SearchParameterInfo searchParameterInfo, SortOrder sortOrder)[]
                    {
                        (SearchParameterInfo.ResourceTypeSearchParameter, searchOptions.Sort[0].sortOrder),
                        (_fakeLastUpdate, searchOptions.Sort[0].sortOrder),
                    };
                }

                return newSearchOptions;
            }

            if (searchOptions.Sort[^1].searchParameterInfo.Name != SearchParameterNames.LastUpdated)
            {
                // Make sure custom sort has _lastUpdated as the last sort parameter.

                newSearchOptions = searchOptions.CloneSqlSearchOptions();

                newSearchOptions.Sort = new List<(SearchParameterInfo searchParameterInfo, SortOrder sortOrder)>(searchOptions.Sort)
                {
                    (_fakeLastUpdate, SortOrder.Ascending),
                };

                return newSearchOptions;
            }

            return newSearchOptions;
        }

        private static bool IsRelevanceSort(SqlSearchOptions searchOptions)
        {
            return searchOptions.PreparedVectorQuery != null &&
                (searchOptions.Sort.Count == 0 || IsScoreSort(searchOptions));
        }

        private static bool IsScoreSort(SearchOptions searchOptions)
        {
            return searchOptions.Sort.Count > 0 && searchOptions.Sort[0].searchParameterInfo.Name == SearchParameterNames.Score;
        }

        private void ReadWrapper(
            SqlDataReader reader,
            bool readIsHistory,
            bool readSemanticScore,
            out short resourceTypeId,
            out string resourceId,
            out int version,
            out bool isDeleted,
            out long resourceSurrogateId,
            out string requestMethod,
            out bool isMatch,
            out bool isPartialEntry,
            out bool isRawResourceMetaSet,
            out string searchParameterHash,
            out byte[] rawResourceBytes,
            out bool isInvisible,
            out bool isHistory,
            out double? semanticDistance)
        {
            resourceTypeId = reader.Read(VLatest.Resource.ResourceTypeId, 0);
            resourceId = reader.Read(VLatest.Resource.ResourceId, 1);
            version = reader.Read(VLatest.Resource.Version, 2);
            isDeleted = reader.Read(VLatest.Resource.IsDeleted, 3);
            resourceSurrogateId = reader.Read(VLatest.Resource.ResourceSurrogateId, 4);
            requestMethod = reader.Read(VLatest.Resource.RequestMethod, 5);
            isMatch = reader.Read(_isMatch, 6);
            isPartialEntry = reader.Read(_isPartial, 7);
            isRawResourceMetaSet = reader.Read(VLatest.Resource.IsRawResourceMetaSet, 8);
            searchParameterHash = reader.Read(VLatest.Resource.SearchParamHash, 9);
            rawResourceBytes = reader.GetSqlBytes(10).Value;
            isInvisible = rawResourceBytes.Length == 1 && rawResourceBytes[0] == 0xF;
            isHistory = readIsHistory && reader.FieldCount > 11 ? reader.Read(VLatest.Resource.IsHistory, 11) : false;

            // Resources returned by _include/_revinclude are not semantic matches and have no distance.
            semanticDistance = readSemanticScore && reader.GetValue(SemanticDistanceColumnName) is var distance and not DBNull
                ? Convert.ToDouble(distance, CultureInfo.InvariantCulture)
                : null;
        }

        private static decimal NormalizeCosineDistance(double distance)
        {
            return (decimal)Math.Clamp(1.0 - (distance / 2.0), 0.0, 1.0);
        }

        [Conditional("DEBUG")]
        private void EnableTimeAndIoMessageLogging(IndentedStringBuilder stringBuilder, SqlConnection sqlConnection)
        {
            stringBuilder.AppendLine("SET STATISTICS IO ON;");
            stringBuilder.AppendLine("SET STATISTICS TIME ON;");
            stringBuilder.AppendLine();
            sqlConnection.InfoMessage += (sender, args) => _logger.LogInformation("SQL message: {Message}", args.Message);
        }

        /// <summary>
        /// Logs the parameter declarations and command text of a SQL command
        /// </summary>
        [Conditional("DEBUG")]
        private void LogSqlCommand(SqlCommand sqlCommand)
        {
            // TODO: when SqlCommandWrapper is fully deprecated everywhere, modify LogSqlCommand to accept sqlCommand.
            using SqlCommandWrapper sqlCommandWrapper = new SqlCommandWrapper(sqlCommand);
            var sb = new StringBuilder();
            if (sqlCommandWrapper.CommandType == CommandType.Text)
            {
                foreach (SqlParameter p in sqlCommandWrapper.Parameters)
                {
                    sb.Append("DECLARE ")
                        .Append(p)
                        .Append(' ')
                        .Append(p.SqlDbType.ToString().ToLowerInvariant())
                        .Append(p.Value is string ? (p.Size <= 0 ? "(max)" : $"({p.Size})") : p.Value is decimal ? $"({p.Precision},{p.Scale})" : null)
                        .Append(" = ")
                        .Append(p.SqlDbType == SqlDbType.NChar || p.SqlDbType == SqlDbType.NText || p.SqlDbType == SqlDbType.NVarChar ? "N" : null)
                        .AppendLine(p.Value is string || p.Value is DateTime ? $"'{p.Value:O}'" : (p.Value == null ? "NULL" : p.Value.ToString()));
                }

                sb.AppendLine();
                sb.AppendLine(sqlCommandWrapper.CommandText);

                // this just assures that the call to this fn has occurred after the CommandText is set
                Debug.Assert(sqlCommandWrapper.CommandText.Length > 0);
            }
            else
            {
                sb.Append(sqlCommandWrapper.CommandText + string.Empty);
                foreach (SqlParameter p in sqlCommandWrapper.Parameters)
                {
                    sb.Append(p.Value is string || p.Value is DateTime ? $"'{p.Value:O}'" : (p.Value == null ? "NULL" : $"'{p.Value}'"));
                    if (!(sqlCommandWrapper.Parameters.IndexOf(p) == sqlCommandWrapper.Parameters.Count - 1))
                    {
                        sb.Append(", ");
                    }
                }

                sb.AppendLine();
            }

            sb.AppendLine("OPTION (RECOMPILE)"); // enables query compilation with provided parameter values in debugging
            sb.AppendLine($"-- execution timeout = {sqlCommandWrapper.CommandTimeout} sec.");
            _sqlRetryService.TryLogEvent("Search", "Start", sb.ToString(), null, CancellationToken.None);
            _logger.LogInformation("{SqlQuery}", sb.ToString());
        }

        private int GetSurrogateIdRangeCommandTimeout()
        {
            return Math.Max((int)_sqlServerDataStoreConfiguration.CommandTimeout.TotalSeconds, 1200);
        }

        private async Task CreateStats(SqlRootExpression expression, CancellationToken cancel)
        {
            if (_resourceSearchParamStats == null)
            {
                lock (_locker)
                {
                    _resourceSearchParamStats ??= new ResourceSearchParamStats(_sqlRetryService, _logger, _queryGeneratorFactory, cancel);
                }
            }

            await _resourceSearchParamStats.Create(expression, _sqlRetryService, _logger, (SqlServerFhirModel)_model, cancel);
        }

        internal static ICollection<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)> GetStatsFromCache()
        {
            return _resourceSearchParamStats?.GetStatsFromCache()
                ?? Array.Empty<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)>();
        }

        /// <summary>
        /// Forces the next read of the reference-resource-type filtered statistics feature flag to bypass the
        /// in-memory cache and re-query the Parameters table. Intended for integration tests that toggle the flag.
        /// </summary>
        internal static void ResetReferenceResourceTypeFilteredStatsCache()
        {
            _referenceResourceTypeFilteredStats?.Reset();
        }

        internal async Task<IReadOnlyList<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)>> GetStatsFromDatabase(CancellationToken cancel)
        {
            return await GetStatsFromDatabase(_sqlRetryService, _logger, cancel);
        }

        private static async Task<IReadOnlyList<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)>> GetStatsFromDatabase(ISqlRetryService sqlRetryService, ILogger<SqlServerSearchService> logger, CancellationToken cancel)
        {
            using var cmd = new SqlCommand() { CommandText = "dbo.GetResourceSearchParamStats", CommandType = CommandType.StoredProcedure };
            return await cmd.ExecuteReaderAsync(
                            sqlRetryService,
                            (reader) =>
                            {
                                // ST_Code_WHERE_ResourceTypeId_28_SearchParamId_202
                                // ST_ReferenceResourceId_WHERE_ResourceTypeId_40_SearchParamId_1219_ReferenceResourceTypeId_2
                                var table = reader.GetString(0);
                                var stats = reader.GetString(1);
                                var split = stats.Split("_");
                                var column = split[1];
                                var resourceTypeId = short.Parse(split[4]);
                                var searchParamId = short.Parse(split[6]);
                                short? referenceResourceTypeId = split.Length > 8 ? short.Parse(split[8]) : null;
                                return ("dbo." + table, column, resourceTypeId, searchParamId, referenceResourceTypeId);
                            },
                            logger,
                            cancel);
        }

        private Expression AddContinuationToken(SqlSearchOptions sqlSearchOptions)
        {
            Expression searchExpression = sqlSearchOptions.PreparedVectorQuery == null
                ? sqlSearchOptions.Expression
                : sqlSearchOptions.Expression?.AcceptVisitor(RemoveVectorSearchRewriter.Instance);

            if (!string.IsNullOrWhiteSpace(sqlSearchOptions.ContinuationToken) && !sqlSearchOptions.CountOnly)
            {
                var continuationToken = ContinuationToken.FromString(sqlSearchOptions.ContinuationToken);
                if (continuationToken == null)
                {
                    _logger.LogWarning("Bad Request (InvalidContinuationToken)");
                    throw new BadRequestException(Resources.InvalidContinuationToken);
                }

                if (IsRelevanceSort(sqlSearchOptions))
                {
                    if (!continuationToken.TryGetSemanticSearchContinuationToken(out SemanticSearchContinuationToken semanticContinuationToken))
                    {
                        _logger.LogWarning("Bad Request (InvalidContinuationToken)");
                        throw new BadRequestException(Resources.InvalidContinuationToken);
                    }

                    sqlSearchOptions.SemanticContinuationToken = semanticContinuationToken;
                }
                else if (string.IsNullOrEmpty(continuationToken.SortValue))
                {
                    (SearchParameterInfo searchParamInfo, SortOrder sortOrder) = sqlSearchOptions.Sort.Count == 0 ? default : sqlSearchOptions.Sort[0];
                    bool optimize = sqlSearchOptions.Sort.Count == 0
                        || searchParamInfo.Name is SearchParameterNames.LastUpdated or SearchParameterNames.ResourceType;

                    FieldName fieldName;
                    object keyValue;
                    SearchParameterInfo parameter;
                    if (continuationToken.ResourceTypeId == null || _schemaInformation.Current < SchemaVersionConstants.PartitionedTables)
                    {
                        parameter = SqlSearchParameters.ResourceSurrogateIdParameter;
                        fieldName = SqlFieldName.ResourceSurrogateId;
                        keyValue = continuationToken.ResourceSurrogateId;
                    }
                    else
                    {
                        short tokenResourceTypeId = continuationToken.ResourceTypeId.Value;

                        // The token is client supplied; the server never issues a resource type id outside the model's range.
                        if (tokenResourceTypeId < _model.ResourceTypeIdRange.lowestId || tokenResourceTypeId > _model.ResourceTypeIdRange.highestId)
                        {
                            _logger.LogWarning("Bad Request (InvalidContinuationToken): resource type id out of range");
                            throw new BadRequestException(Resources.InvalidContinuationToken);
                        }

                        parameter = SqlSearchParameters.PrimaryKeyParameter;
                        fieldName = SqlFieldName.PrimaryKey;
                        keyValue = new PrimaryKeyValue(tokenResourceTypeId, continuationToken.ResourceSurrogateId);
                    }

                    Expression lastUpdatedExpression = !optimize || sortOrder == SortOrder.Ascending
                        ? Expression.GreaterThan(fieldName, null, keyValue)
                        : Expression.LessThan(fieldName, null, keyValue);

                    var tokenExpression = Expression.SearchParameter(parameter, lastUpdatedExpression);
                    searchExpression = searchExpression == null ? tokenExpression : Expression.And(tokenExpression, searchExpression);
                }
            }

            return searchExpression;
        }

        private IncludesContinuationToken ParseIncludesContinuationToken(SqlSearchOptions sqlSearchOptions)
        {
            var includesContinuationToken = IncludesContinuationToken.FromString(sqlSearchOptions.IncludesContinuationToken);
            if (includesContinuationToken == null
                || (!sqlSearchOptions.IsAsyncOperation && includesContinuationToken.MatchPageSize > _coreFeatureConfiguration.MaxItemCountPerSearch))
            {
                _logger.LogWarning("Bad Request (InvalidIncludesContinuationToken)");
                throw new BadRequestException(Resources.InvalidIncludesContinuationToken);
            }

            return includesContinuationToken;
        }

        private async Task<SearchResult> SearchIncludeImpl(SqlSearchOptions sqlSearchOptions, CancellationToken cancellationToken)
        {
            var includesContinuationToken = ParseIncludesContinuationToken(sqlSearchOptions);
            Expression searchExpression;
            if (sqlSearchOptions.CountOnly)
            {
                // The count covers the whole original search, so the match scope is not constrained by the token's match page.
                searchExpression = sqlSearchOptions.Expression;
            }
            else if (includesContinuationToken.MatchPageSize.HasValue)
            {
                sqlSearchOptions = sqlSearchOptions.CloneSqlSearchOptions();
                sqlSearchOptions.ContinuationToken = includesContinuationToken.MatchContinuationToken;
                sqlSearchOptions.MaxItemCount = includesContinuationToken.MatchPageSize.Value;
                searchExpression = AddContinuationToken(sqlSearchOptions);
            }
            else
            {
                var gteExpression = Expression.GreaterThanOrEqual(
                    SqlFieldName.ResourceSurrogateId,
                    null,
                    includesContinuationToken.MatchResourceSurrogateIdMin);
                var lteExpression = Expression.LessThanOrEqual(
                    SqlFieldName.ResourceSurrogateId,
                    null,
                    includesContinuationToken.MatchResourceSurrogateIdMax);
                var tokenExpression = Expression.And(
                    Expression.SearchParameter(SqlSearchParameters.ResourceSurrogateIdParameter, gteExpression),
                    Expression.SearchParameter(SqlSearchParameters.ResourceSurrogateIdParameter, lteExpression));
                searchExpression = sqlSearchOptions.Expression == null ? tokenExpression : Expression.And(tokenExpression, sqlSearchOptions.Expression);
            }

            var originalSort = new List<(SearchParameterInfo, SortOrder)>(sqlSearchOptions.Sort);
            var clonedSearchOptions = UpdateSort(sqlSearchOptions, searchExpression);

            // The include expressions are what an $includes count counts, so RemoveIncludesRewriter is intentionally not applied here.

            // ! - Trace
            SqlRootExpression expression = (SqlRootExpression)CreateDefaultSearchExpression(searchExpression, clonedSearchOptions)
                ?.AcceptVisitor(IncludesOperationRewriter.Instance)
                ?? SqlRootExpression.WithResourceTableExpressions();
            expression = AttachSmartCompartmentMembership(expression, searchExpression, clonedSearchOptions);

            if (clonedSearchOptions.CountOnly && expression.SearchParamTableExpressions.All(e => e.Kind != SearchParamTableExpressionKind.Include))
            {
                // Nothing to include, so nothing to count. Primary matches are never counted by $includes.
                return new SearchResult(0, clonedSearchOptions.UnsupportedSearchParams);
            }

            await CreateStats(expression, cancellationToken);

            SearchResult searchResult = null;

            await _sqlRetryService.ExecuteSql(
                async (connection, cancellationToken, sqlException) =>
                {
                    using (SqlCommand sqlCommand = connection.CreateCommand()) // WARNING, this code will not set sqlCommand.Transaction. Sql transactions via C#/.NET are not supported in this method.
                    {
                        sqlCommand.CommandTimeout = (int)_sqlServerDataStoreConfiguration.CommandTimeout.TotalSeconds;

                        var exportTimeTravel = clonedSearchOptions.QueryHints != null && ContainsStartSurrogateId(clonedSearchOptions);
                        if (exportTimeTravel)
                        {
                            PopulateSqlCommandFromQueryHints(clonedSearchOptions, sqlCommand);
                            sqlCommand.CommandTimeout = 1200; // set to 20 minutes, as dataset is usually large
                        }
                        else
                        {
                            var stringBuilder = new IndentedStringBuilder(new StringBuilder());

                            EnableTimeAndIoMessageLogging(stringBuilder, connection);

                            var queryGenerator = new SqlQueryGenerator(
                                stringBuilder,
                                new HashingSqlQueryParameterManager(new SqlQueryParameterManager(sqlCommand.Parameters)),
                                _model,
                                _schemaInformation,
                                _queryGeneratorFactory,
                                _fhirSqlServerConfiguration.ReuseQueryPlans && _queryPlanReuseChecker.CanReuseQueryPlan(clonedSearchOptions),
                                sqlSearchOptions.IsAsyncOperation,
                                sqlException,
                                enableChainSourceDeduplication: _fhirSqlServerConfiguration.EnableChainSourceDeduplication,
                                logger: _logger);

                            expression.AcceptVisitor(queryGenerator, clonedSearchOptions);

                            SqlCommandSimplifier.RemoveRedundantParameters(stringBuilder, sqlCommand.Parameters, _logger);

                            var queryText = stringBuilder.ToString();
                            queryText = queryGenerator.CalculateHashThenAddNormalizedQueryShape(queryText, clonedSearchOptions.NormalizedQueryShape, _queryHashCalculator, out var queryHash);
                            _logger.LogInformation("SQL Search Service query hash: {QueryHash}", queryHash);
                            var customQuery = CustomQueries.CheckQueryHash(connection, queryHash, _logger);

                            if (!string.IsNullOrEmpty(customQuery))
                            {
                                _logger.LogInformation("SQl Search Service, custom Query identified by hash {QueryHash}, {CustomQuery}", queryHash, customQuery);
                                queryText = customQuery;
                                sqlCommand.CommandType = CommandType.StoredProcedure;
                            }

                            // Command text contains no direct user input.
#pragma warning disable CA2100 // Review SQL queries for security vulnerabilities
                            sqlCommand.CommandText = queryText;
#pragma warning restore CA2100 // Review SQL queries for security vulnerabilities
                        }

                        LogSqlCommand(sqlCommand);

                        var executionStopwatch = Stopwatch.StartNew();

                        try
                        {
                            using (var reader = await sqlCommand.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken))
                            {
                                if (clonedSearchOptions.CountOnly)
                                {
                                    await reader.ReadAsync(cancellationToken);
                                    long count = reader.GetInt64(0);
                                    if (count > int.MaxValue)
                                    {
                                        _requestContextAccessor.RequestContext.BundleIssues.Add(
                                            new OperationOutcomeIssue(
                                                OperationOutcomeConstants.IssueSeverity.Error,
                                                OperationOutcomeConstants.IssueType.NotSupported,
                                                string.Format(Core.Resources.SearchCountResultsExceedLimit, count, int.MaxValue)));

                                        _logger.LogWarning("Invalid Search Operation (SearchCountResultsExceedLimit)");
                                        throw new InvalidSearchOperationException(string.Format(Core.Resources.SearchCountResultsExceedLimit, count, int.MaxValue));
                                    }

                                    searchResult = new SearchResult((int)count, clonedSearchOptions.UnsupportedSearchParams);

                                    // call NextResultAsync to get the info messages
                                    await reader.NextResultAsync(cancellationToken);

                                    return;
                                }

                                var moreResults = false;
                                var moreResultsSurrogateIdCutOff = 0L;
                                short moreResultsResourceTypeId = 0;
                                var resources = new List<SearchResultEntry>(sqlSearchOptions.IncludeCount);

                                while (await reader.ReadAsync(cancellationToken))
                                {
                                    ReadWrapper(
                                        reader,
                                        exportTimeTravel,
                                        false,
                                        out short resourceTypeId,
                                        out string resourceId,
                                        out int version,
                                        out bool isDeleted,
                                        out long resourceSurrogateId,
                                        out string requestMethod,
                                        out bool isMatch,
                                        out bool isPartialEntry,
                                        out bool isRawResourceMetaSet,
                                        out string searchParameterHash,
                                        out byte[] rawResourceBytes,
                                        out bool isInvisible,
                                        out bool isHistory,
                                        out double? _);

                                    if (isInvisible)
                                    {
                                        continue;
                                    }

                                    if (resources.Count < clonedSearchOptions.IncludeCount)
                                    {
                                        var rawResource = new Lazy<string>(() =>
                                        {
                                            using var rawResourceStream = new MemoryStream(rawResourceBytes);
                                            var decompressedResource = _compressedRawResourceConverter.ReadCompressedRawResource(rawResourceStream);

                                            _logger.LogDebug("{NameOfResourceSurrogateId}: {ResourceSurrogateId}; {NameOfResourceTypeId}: {ResourceTypeId}; Decompressed length: {RawResourceLength}", nameof(resourceSurrogateId), resourceSurrogateId, nameof(resourceTypeId), resourceTypeId, decompressedResource.Length);

                                            if (string.IsNullOrEmpty(decompressedResource))
                                            {
                                                decompressedResource = MissingResourceFactory.CreateJson(resourceId, _model.GetResourceTypeName(resourceTypeId), "warning", "incomplete");
                                                _requestContextAccessor.SetMissingResourceCode(System.Net.HttpStatusCode.PartialContent);
                                            }

                                            return decompressedResource;
                                        });

                                        resources.Add(new SearchResultEntry(
                                            new ResourceWrapper(
                                                resourceId,
                                                version.ToString(CultureInfo.InvariantCulture),
                                                _model.GetResourceTypeName(resourceTypeId),
                                                clonedSearchOptions.OnlyIds ? null : new RawResource(rawResource, FhirResourceFormat.Json, isMetaSet: isRawResourceMetaSet),
                                                new ResourceRequest(requestMethod),
                                                resourceSurrogateId.ToLastUpdated(),
                                                isDeleted,
                                                null,
                                                null,
                                                null,
                                                searchParameterHash,
                                                resourceSurrogateId)
                                            {
                                                IsHistory = isHistory,
                                            },
                                            SearchEntryMode.Include));
                                    }
                                    else
                                    {
                                        moreResultsResourceTypeId = resourceTypeId;
                                        moreResultsSurrogateIdCutOff = resourceSurrogateId - 1;
                                        moreResults = true;
                                    }
                                }

                                // call NextResultAsync to get the info messages
                                await reader.NextResultAsync(cancellationToken);

                                IncludesContinuationToken nextIncludesContinuationToken = null;
                                if (moreResults)
                                {
                                    _logger.LogWarning("Bundle Partial Result (TruncatedIncludeMessage)");
                                    nextIncludesContinuationToken = includesContinuationToken.WithIncludeCursor(
                                        moreResultsResourceTypeId,
                                        moreResultsSurrogateIdCutOff);
                                }

                                searchResult = new SearchResult(
                                    resources,
                                    null,
                                    originalSort,
                                    clonedSearchOptions.UnsupportedSearchParams,
                                    null,
                                    nextIncludesContinuationToken?.ToJson());
                            }
                        }
                        finally
                        {
                            executionStopwatch.Stop();

                            if (executionStopwatch.ElapsedMilliseconds > _longRunningThreshold.GetValue(_sqlRetryService) && _longRunningQueryDetails.IsEnabled(_sqlRetryService))
                            {
                                // Capture query text and command type BEFORE the connection closes
                                string queryTextSnapshot = sqlCommand.CommandText;
                                bool isStoredProcSnapshot = sqlCommand.CommandType == CommandType.StoredProcedure;
                                long executionTimeSnapshot = executionStopwatch.ElapsedMilliseconds;

                                // Always records the long-running warning. Query Store enrichment is
                                // best-effort and appended asynchronously only when a diagnostic slot is free.
                                FireAndForgetQueryStoreLookup(queryTextSnapshot, isStoredProcSnapshot, executionTimeSnapshot);
                            }
                        }
                    }
                },
                _logger,
                cancellationToken,
                true, // this enables reads from replicas
                shouldNotRetry: ex => IsIncludesCountCapacityFailure(clonedSearchOptions, ex));

            return searchResult;
        }

        private static bool IsIncludesCountCapacityFailure(SearchOptions searchOptions, SqlException exception)
        {
            // Known capacity failures only: 701 (insufficient memory), 1105 (filegroup allocation),
            // 1204 (lock resources), 8645 (memory-grant wait), 8651 (memory grant unavailable),
            // 10928/10929 (Azure SQL resource limits), 40501 (service busy), 49918 (insufficient resources).
            // Other SQL failures, including query-plan errors, retain their existing handling.
            return searchOptions.IsIncludesOperation &&
                searchOptions.CountOnly &&
                (exception.Number is 701 or 1105 or 1204 or 8645 or 8651 or 10928 or 10929 or 40501 or 49918);
        }

        private SqlRootExpression CreateDefaultSearchExpression(Expression rootExpression, SqlSearchOptions searchOptions)
        {
            Expression afterSmartCompartment = rootExpression
                ?.AcceptVisitor(LastUpdatedToResourceSurrogateIdRewriter.Instance)
                .AcceptVisitor(_compartmentSearchRewriter)
                .AcceptVisitor(_smartCompartmentSearchRewriter);

            Expression afterDateEquality = ApplyDateEqualitySemantics(
                afterSmartCompartment,
                _fhirSqlServerConfiguration.EnableFhirDateContainment,
                _fhirSqlServerConfiguration.EnableScalarTemporalEqualityRewriter);

            Expression afterDateCombiner = afterDateEquality
                ?.AcceptVisitor(FlatteningRewriter.Instance)
                .AcceptVisitor(UntypedReferenceRewriter.Instance)
                .AcceptVisitor(_sqlRootExpressionRewriter)
                .AcceptVisitor(DateTimeTableExpressionCombiner.Instance);

            if (_fhirSqlServerConfiguration.EnableInstantDateTimeRewriter)
            {
                afterDateCombiner = afterDateCombiner?.AcceptVisitor(_instantDateTimeRewriter);
            }

            return (SqlRootExpression)afterDateCombiner
                ?.AcceptVisitor(_partitionEliminationRewriter)
                .AcceptVisitor(_sortRewriter, searchOptions)
                .AcceptVisitor(SearchParamTableExpressionReorderer.Instance)
                .AcceptVisitor(MissingSearchParamVisitor.Instance)
                .AcceptVisitor(NotExpressionRewriter.Instance)
                .AcceptVisitor(_chainFlatteningRewriter)
                .AcceptVisitor(ResourceColumnPredicatePushdownRewriter.Instance)
                .AcceptVisitor(DateTimeBoundedRangeRewriter.Instance)
                .AcceptVisitor(
                    (SqlExpressionRewriterWithInitialContext<object>)(_schemaInformation.Current >= SchemaVersionConstants.PartitionedTables
                        ? StringOverflowRewriter.Instance
                        : LegacyStringOverflowRewriter.Instance))
                .AcceptVisitor(NumericRangeRewriter.Instance)
                .AcceptVisitor(IncludeMatchSeedRewriter.Instance)
                .AcceptVisitor(TopRewriter.Instance, searchOptions);
        }

        private SqlRootExpression AttachSmartCompartmentMembership(SqlRootExpression sqlExpression, Expression coreExpression, SqlSearchOptions searchOptions)
        {
            var sqlCompartmentSearchRewriter = (SqlCompartmentSearchRewriter)_compartmentSearchRewriter;
            SmartCompartmentMembershipContext membership =
                SmartCompartmentMembershipContextFactory.Create(coreExpression, sqlCompartmentSearchRewriter, _smartCompartmentSearchRewriter);

            if (membership == null)
            {
                // Fail-closed guard. AccessControlContext.CompartmentResourceType is populated only from a
                // parsed fhirUser claim (system scopes never set it, so system-scope searches never enter this
                // branch), and SearchOptionsFactory adds a SmartCompartmentSearchExpression whenever it is set —
                // so a compartment-bound request whose expression yields no membership context means the include
                // or chain CTEs are about to be generated WITHOUT compartment authorization (the pre-fix
                // _include/_revinclude and chained/_has leaks). This should be unreachable; if it ever fires, a
                // rewrite step is hiding or dropping the compartment expression, and we refuse to serve the request.
                if (!string.IsNullOrWhiteSpace(_requestContextAccessor.RequestContext?.AccessControlContext?.CompartmentResourceType)
                    && sqlExpression.RequiresSmartCompartmentMembership)
                {
                    _logger.LogCritical(
                        "SMART {CompartmentResourceType} compartment restriction is active but no compartment authorization context was constructed; refusing to generate _include/_revinclude or chained/_has SQL without compartment authorization.",
                        _requestContextAccessor.RequestContext.AccessControlContext.CompartmentResourceType);

                    throw new InvalidOperationException(
                        "SMART compartment restriction is active but no compartment authorization context was constructed for this request.");
                }

                return sqlExpression;
            }

            // Record on the options that this SQL generation MUST carry the membership context; the query
            // generator re-checks this so that any future rewrite step that reconstructs SqlRootExpression
            // after this point (dropping the attached context) fails loudly instead of silently generating
            // unauthorized include or chain CTEs.
            searchOptions.IsSmartCompartmentSearch = true;
            return sqlExpression.WithSmartCompartmentMembership(membership);
        }

        /// <summary>
        /// Applies the optional calendar-date optimization without changing the selected date equality semantics.
        /// No path introduces a temporal <see cref="UnionExpression"/>.
        /// </summary>
        /// <param name="expression">The expression tree to transform. May be null.</param>
        /// <param name="enableFhirDateContainment">Whether spec-compliant date containment is enabled.</param>
        /// <param name="enableScalarTemporalRewriter">Whether the scalar-temporal rewriter is enabled.</param>
        /// <returns>The expression with the selected date-equality semantics applied.</returns>
        internal static Expression ApplyDateEqualitySemantics(Expression expression, bool enableFhirDateContainment, bool enableScalarTemporalRewriter)
        {
            if (expression == null)
            {
                return null;
            }

            if (enableScalarTemporalRewriter)
            {
                expression = expression.AcceptVisitor(ScalarTemporalEqualityRewriter.Instance, !enableFhirDateContainment);
            }

            return enableFhirDateContainment
                ? expression
                : expression.AcceptVisitor(DateTimeEqualityRewriter.Instance);
        }

        private static void PopulateGetResourcesByTokensCommand(SqlCommand cmd, short resourceTypeId, short searchParamId, IList<Token> tokens, int top)
        {
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.CommandText = "dbo.GetResourcesByTokens";
            cmd.Parameters.AddWithValue("@ResourceTypeId", resourceTypeId);
            cmd.Parameters.AddWithValue("@SearchParamId", searchParamId);
            new TokenListTableValuedParameterDefinition("@Tokens").AddParameter(cmd.Parameters, new TokenListRowGenerator().GenerateRows(tokens));
            cmd.Parameters.AddWithValue("@Top", top);
        }

        private bool TryExtractGetResourcesByTokensParams(SqlRootExpression expression, SqlSearchOptions searchOptions, SqlServerFhirModel model, out short resourceTypeId, out short searchParamId, out IList<Token> tokens, out int top)
        {
            resourceTypeId = 0;
            searchParamId = 0;
            tokens = new List<Token>();
            top = searchOptions.MaxItemCount + 1;

            if (!StoredProcedureLayerIsEnabled)
            {
                return false;
            }

            var sortOrder = searchOptions.Sort.FirstOrDefault(_ => _.searchParameterInfo.Code == KnownQueryParameterNames.LastUpdated).sortOrder;
            var se = expression.SearchParamTableExpressions.FirstOrDefault(_ => _.Kind == SearchParamTableExpressionKind.Normal);
            if (searchOptions.CountOnly
                || searchOptions.IncludesContinuationToken != null
                || sortOrder != SortOrder.Ascending
                || expression.SearchParamTableExpressions.Count != 2 // ignore complex filters
                || se == null
                || se.QueryGenerator.Table.TableName != VLatest.TokenSearchParam.TableName
                || se.Predicate is not MultiaryExpression me)
            {
                return false;
            }

            foreach (var spe in me.Expressions.OfType<SearchParameterExpression>()) // there shoukd be 2, one for resource type, the other for code/system and search param
            {
                if (spe.Parameter.Code == KnownQueryParameterNames.Type) // resource type
                {
                    if (spe.Expression is StringExpression seInt)
                    {
                        model.TryGetResourceTypeId(seInt.Value, out resourceTypeId);
                    }
                }
                else
                {
                    model.TryGetSearchParamId(spe.Parameter.Url, out searchParamId); // search param
                    if (spe.Expression is StringExpression strExp && strExp.FieldName == FieldName.TokenCode) // single token without system
                    {
                        tokens.Add(new Token(strExp.Value, null, null));
                    }
                    else if (spe.Expression is MultiaryExpression multOr && multOr.MultiaryOperation == MultiaryOperator.Or) // multiple tokens
                    {
                        foreach (var exp in multOr.Expressions) // multiple tokens
                        {
                            if (exp is StringExpression tokenCodeExp && tokenCodeExp.FieldName == FieldName.TokenCode) // token without system
                            {
                                tokens.Add(new Token(tokenCodeExp.Value, null, null));
                            }
                            else if (exp is MultiaryExpression mexp && mexp.MultiaryOperation == MultiaryOperator.And) // token with system
                            {
                                if (!TryExtractTokenWithSystem(model, mexp, out var token))
                                {
                                    return false;
                                }

                                tokens.Add(token);
                            }
                        }
                    }
                    else if (spe.Expression is MultiaryExpression multAnd && multAnd.MultiaryOperation == MultiaryOperator.And) // single token with system
                    {
                        if (!TryExtractTokenWithSystem(model, multAnd, out var token))
                        {
                            return false;
                        }

                        tokens.Add(token);
                    }
                }
            }

            if (resourceTypeId == 0 || searchParamId == 0 || tokens.Count == 0)
            {
                return false;
            }

            return true;
        }

        private static bool TryExtractTokenWithSystem(SqlServerFhirModel model, MultiaryExpression exp, out Token token)
        {
            string tokenSystem = null;
            string tokenCode = null;
            token = null;
            foreach (var str in exp.Expressions.OfType<StringExpression>())
            {
                if (str.FieldName == FieldName.TokenSystem)
                {
                    tokenSystem = str.Value;
                }
                else if (str.FieldName == FieldName.TokenCode)
                {
                    tokenCode = str.Value;
                }
            }

            if (tokenCode == null || tokenSystem == null)
            {
                return false;
            }

            int? systemId = null;
            if (model.TryGetSystemId(tokenSystem, out var systemIdInt))
            {
                systemId = systemIdInt;
            }

            token = new Token(tokenCode, systemId, tokenSystem);

            return true;
        }

        private async Task<SearchResult> GetResourcesByIdsAsync(SqlRootExpression expression, SqlSearchOptions searchOptions, IFhirDataStore fhirDataStore, CancellationToken cancellationToken)
        {
            if (!StoredProcedureLayerIsEnabled)
            {
                return null;
            }

            if (//// Only optimize for non-count queries without sorting or includes operations
                searchOptions.CountOnly
                || searchOptions.IncludeTotal != TotalType.None
                || searchOptions.IsIncludesOperation
                //// Only optimize for Latest. Full history of specific history is handled in GetResourceHandler
                || searchOptions.ResourceVersionTypes != ResourceVersionType.Latest
                //// Ensure we have exactly two resource table expressions(one for resource type, one for resource ID)
                || expression.ResourceTableExpressions.Count != 2
                || expression.SearchParamTableExpressions.Count > 0)
            {
                return null;
            }

            // Extract resource type and IDs from the expressions
            if (!TryExtractResourceKeys(expression, searchOptions, out IReadOnlyList<ResourceKey> resourceKeys))
            {
                return null;
            }

            var resourceWrappers = await fhirDataStore.GetAsync(resourceKeys, cancellationToken);
            var results = new List<SearchResultEntry>();
            foreach (var resourceWrapper in resourceWrappers)
            {
                results.Add(new SearchResultEntry(resourceWrapper, SearchEntryMode.Match));
            }

            return results.Count == 0 ? new SearchResult(0, searchOptions.UnsupportedSearchParams) : new SearchResult(results, null, null, searchOptions.UnsupportedSearchParams);
        }

        private static bool TryExtractResourceKeys(SqlRootExpression expression, SearchOptions searchOptions, out IReadOnlyList<ResourceKey> resourceKeys)
        {
            // Calls like Patient/123/_history/456 (for a specific id and version) are handled from GetResourceHandler directly.
            // They do not reach SqlServerSearchService class, hence there is no need to handle versions here, only current.
            string resourceType = null;
            var resourceKeysList = new List<ResourceKey>();
            resourceKeys = resourceKeysList;

            var e1 = expression.ResourceTableExpressions.OfType<SearchParameterExpression>().FirstOrDefault(_ => _.Parameter.Name == SearchParameterNames.ResourceType)?.Expression;
            if (e1 is StringExpression str1)
            {
                resourceType = str1.Value;
            }

            if (resourceType == null)
            {
                return false;
            }

            var e2 = expression.ResourceTableExpressions.OfType<SearchParameterExpression>().FirstOrDefault(_ => _.Parameter.Name == SearchParameterNames.Id)?.Expression;
            if (e2 is StringExpression str)
            {
                resourceKeysList.Add(new ResourceKey(resourceType, str.Value, null));
            }
            else if (e2 is MultiaryExpression mult)
            {
                foreach (var exp in mult.Expressions.OfType<StringExpression>())
                {
                    var key = new ResourceKey(resourceType, exp.Value, null);
                    if (!resourceKeysList.Contains(key))
                    {
                        resourceKeysList.Add(key);
                    }
                }
            }

            return resourceKeys.Count > 0 && resourceKeys.Count <= searchOptions.MaxItemCount; // second condition guarantees absence of continuation token
        }

        private static void PopulateGetResourceSurrogateIdRangesCommand(SqlCommand cmd, short resourceTypeId, long startId, long endId, int rangeSize, int? numberOfRanges, bool up, bool activeOnly)
        {
            cmd.CommandText = "dbo.GetResourceSurrogateIdRanges";
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.Parameters.AddWithValue("@ResourceTypeId", resourceTypeId);
            cmd.Parameters.AddWithValue("@StartId", startId);
            cmd.Parameters.AddWithValue("@EndId", endId);
            cmd.Parameters.AddWithValue("@RangeSize", rangeSize);
            cmd.Parameters.AddWithValue("@NumberOfRanges", numberOfRanges);
            cmd.Parameters.AddWithValue("@Up", up);
            cmd.Parameters.AddWithValue("@ActiveOnly", activeOnly);
        }

        internal class ResourceSearchParamStats
        {
            private readonly ConcurrentDictionary<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId), bool> _stats;
            private readonly SearchParamTableExpressionQueryGeneratorFactory _queryGeneratorFactory;

            public ResourceSearchParamStats(
                ISqlRetryService sqlRetryService,
                ILogger<SqlServerSearchService> logger,
                SearchParamTableExpressionQueryGeneratorFactory queryGeneratorFactory,
                CancellationToken cancel)
            {
                _stats = new ConcurrentDictionary<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId), bool>();
                _queryGeneratorFactory = queryGeneratorFactory;
                Init(sqlRetryService, logger, cancel).Wait(cancel);
            }

            public ICollection<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)> GetStatsFromCache()
            {
                return _stats.Keys;
            }

            public async Task Create(
                SqlRootExpression expression,
                ISqlRetryService sqlRetryService,
                ILogger<SqlServerSearchService> logger,
                SqlServerFhirModel model,
                CancellationToken cancel)
            {
                // Iterate over top-level table expressions
                for (int tableIndex = 0; tableIndex < expression.SearchParamTableExpressions.Count; tableIndex++)
                {
                    var tableExpression = expression.SearchParamTableExpressions[tableIndex];

                    // We support Normal, Union, and NotExists. Skip include/sort/etc.
                    if (tableExpression.Kind != SearchParamTableExpressionKind.Normal &&
                        tableExpression.Kind != SearchParamTableExpressionKind.Union &&
                        tableExpression.Kind != SearchParamTableExpressionKind.NotExists)
                    {
                        continue;
                    }

                    // Collected raw tuples (table, resourceTypeId, searchParamId, referenceResourceTypeId)
                    var collected = new List<(string Table, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)>();

                    // Track whether we also need a ResourceSurrogateId filtered stat
                    bool hasResourceSurrogateId = false;

                    if (tableExpression.Kind == SearchParamTableExpressionKind.Normal)
                    {
                        ProcessPredicateForStats(tableExpression.Predicate, tableExpression.QueryGenerator, model, tableExpression.ChainLevel, expression, tableIndex, collected, logger, parentMultiaryContext: null, isUnionBranch: false);
                    }
                    else if (tableExpression.Kind == SearchParamTableExpressionKind.Union &&
                             tableExpression.Predicate is UnionExpression unionPredicate)
                    {
                        // Each union branch is its own logical context; do not cross-associate resource type constraints
                        foreach (var branch in unionPredicate.Expressions)
                        {
                            ProcessUnionBranch(branch, tableExpression.QueryGenerator, model, tableExpression.ChainLevel, expression, tableIndex, collected, logger);
                        }
                    }
                    else if (tableExpression.Kind == SearchParamTableExpressionKind.NotExists)
                    {
                        ProcessNotExistsForStats(tableExpression.Predicate, tableExpression.QueryGenerator, model, collected, out hasResourceSurrogateId);
                    }

                    // Emit stats rows
                    foreach (var (table, resourceTypeId, searchParamId, referenceResourceTypeId) in collected)
                    {
                        // For a NotExists (:missing=true) predicate that carries a ResourceSurrogateId range
                        // constraint, create an additional ResourceSurrogateId filtered stat. This is emitted
                        // independently of the value-key columns so it is still created for tables that have no
                        // value columns (e.g. ReferenceSearchParam, UriSearchParam), which is exactly where the
                        // anti-join on ResourceSurrogateId benefits most. hasResourceSurrogateId is only ever set
                        // in the NotExists branch, so this never adds stats for Normal/Union searches.
                        if (hasResourceSurrogateId)
                        {
                            await Create(table, "ResourceSurrogateId", resourceTypeId, searchParamId, null, sqlRetryService, logger, cancel);
                        }

                        var columns = GetKeyColumns(table);
                        if (columns.Count == 0)
                        {
                            continue;
                        }

                        foreach (var column in columns)
                        {
                            await Create(table, column, resourceTypeId, searchParamId, referenceResourceTypeId, sqlRetryService, logger, cancel);
                        }
                    }
                }
            }

            private void ProcessUnionBranch(
                Expression unionInner,
                SearchParamTableExpressionQueryGenerator defaultGenerator,
                SqlServerFhirModel model,
                int chainLevel,
                SqlRootExpression root,
                int tableIndex,
                List<(string Table, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)> collected,
                ILogger logger)
            {
                // A union branch may itself be a MultiaryExpression (AND group) or a single expression
                if (unionInner is MultiaryExpression multi)
                {
                    // Treat this AND group as a distinct resource-type/search-param context
                    foreach (var child in multi.Expressions)
                    {
                        ProcessPredicateForStats(child, defaultGenerator, model, chainLevel, root, tableIndex, collected, logger, parentMultiaryContext: multi, isUnionBranch: true);
                    }
                }
                else
                {
                    ProcessPredicateForStats(unionInner, defaultGenerator, model, chainLevel, root, tableIndex, collected, logger, parentMultiaryContext: null, isUnionBranch: true);
                }
            }

            /// <summary>
            /// Processes a NotExists predicate (produced by MissingSearchParamVisitor for :missing=true queries)
            /// to extract the owning search parameter and optionally detect ResourceSurrogateId range constraints.
            /// </summary>
            private void ProcessNotExistsForStats(
                Expression predicate,
                SearchParamTableExpressionQueryGenerator defaultGenerator,
                SqlServerFhirModel model,
                List<(string Table, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)> collected,
                out bool hasResourceSurrogateId)
            {
                hasResourceSurrogateId = false;

                var missingParams = new List<MissingSearchParameterExpression>();
                var resourceTypeIds = new HashSet<short>();
                bool foundSurrogateId = false;

                CollectNotExistsLeaves(predicate, missingParams, resourceTypeIds, model, ref foundSurrogateId);

                // Conservative: skip if predicate resolves to anything other than exactly one owning search parameter
                if (missingParams.Count != 1)
                {
                    return;
                }

                var missingParam = missingParams[0];

                // Skip synthetic parameters
                if (missingParam.Parameter.Name == SqlSearchParameters.PrimaryKeyParameterName ||
                    missingParam.Parameter.Name == SqlSearchParameters.ResourceSurrogateIdParameterName)
                {
                    return;
                }

                // Resolve the table for this parameter
                var specificGenerator = missingParam.AcceptVisitor(_queryGeneratorFactory, _queryGeneratorFactory.InitialContext) ?? defaultGenerator;
                var tableName = specificGenerator.Table.TableName;

                // Resolve search param ID
                if (!model.TryGetSearchParamId(missingParam.Parameter.Url, out var searchParamId) || searchParamId == 0)
                {
                    return;
                }

                // Require a concrete resource-type constraint that came from the predicate itself. We
                // intentionally do NOT fall back to the search parameter's BaseResourceTypes here: for a typed
                // :missing search (e.g. Observation?_tag:missing=true) the resource type is present in the
                // NotExists predicate as a sibling, so it is already captured above. An untyped cross-type
                // :missing search (e.g. ?_tag:missing=true) has no concrete type and a BaseResourceTypes
                // fallback would fan out a stat for every base resource type, so we skip it instead.
                if (resourceTypeIds.Count == 0)
                {
                    return;
                }

                hasResourceSurrogateId = foundSurrogateId;

                foreach (var rtId in resourceTypeIds)
                {
                    collected.Add((tableName, rtId, searchParamId, null));
                }
            }

            /// <summary>
            /// Recursively collects MissingSearchParameterExpression leaves, resource type constraints,
            /// and detects ResourceSurrogateId range constraints from a NotExists predicate.
            /// </summary>
            internal static void CollectNotExistsLeaves(
                Expression expression,
                List<MissingSearchParameterExpression> missingParams,
                HashSet<short> resourceTypeIds,
                SqlServerFhirModel model,
                ref bool foundSurrogateId)
            {
                switch (expression)
                {
                    case MissingSearchParameterExpression msp:
                        missingParams.Add(msp);
                        break;

                    case SearchParameterExpression spe:
                        if (spe.Parameter.Name == SearchParameterNames.ResourceType)
                        {
                            CollectResourceTypesFromExpression(spe.Expression, model, resourceTypeIds);
                        }
                        else if (spe.Parameter.Name == SqlSearchParameters.ResourceSurrogateIdParameterName)
                        {
                            foundSurrogateId = true;
                        }

                        break;

                    case MultiaryExpression multi:
                        foreach (var inner in multi.Expressions)
                        {
                            CollectNotExistsLeaves(inner, missingParams, resourceTypeIds, model, ref foundSurrogateId);
                        }

                        break;
                }
            }

            private void ProcessPredicateForStats(
                Expression predicate,
                SearchParamTableExpressionQueryGenerator defaultGenerator,
                SqlServerFhirModel model,
                int chainLevel,
                SqlRootExpression root,
                int tableIndex,
                List<(string Table, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)> collected,
                ILogger logger,
                MultiaryExpression parentMultiaryContext,
                bool isUnionBranch)
            {
                switch (predicate)
                {
                    case SearchParameterExpression spe:
                        HandleSearchParameterExpression(spe, defaultGenerator, model, chainLevel, root, tableIndex, collected, parentMultiaryContext, isUnionBranch);
                        break;

                    case MultiaryExpression multi:
                        foreach (var inner in multi.Expressions)
                        {
                            ProcessPredicateForStats(inner, defaultGenerator, model, chainLevel, root, tableIndex, collected, logger, parentMultiaryContext: multi, isUnionBranch: isUnionBranch);
                        }

                        break;

                    case UnionExpression union:
                        foreach (var branch in union.Expressions)
                        {
                            ProcessUnionBranch(branch, defaultGenerator, model, chainLevel, root, tableIndex, collected, logger);
                        }

                        break;

                    default:
                        // Non-search-parameter leaf (e.g. compartment) � ignore for stats
                        break;
                }
            }

            private void HandleSearchParameterExpression(
                SearchParameterExpression spe,
                SearchParamTableExpressionQueryGenerator defaultGenerator,
                SqlServerFhirModel model,
                int chainLevel,
                SqlRootExpression root,
                int tableIndex,
                List<(string Table, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)> collected,
                MultiaryExpression parentMultiaryContext,
                bool isUnionBranch)
            {
                // Ignore synthetic parameters
                if (spe.Parameter.Name == SqlSearchParameters.PrimaryKeyParameterName ||
                    spe.Parameter.Name == SqlSearchParameters.ResourceSurrogateIdParameterName)
                {
                    return;
                }

                // Determine query generator for this specific expression
                var specificGenerator = spe.AcceptVisitor(_queryGeneratorFactory, _queryGeneratorFactory.InitialContext) ?? defaultGenerator;
                var tableName = specificGenerator.Table.TableName;

                // Extract searchParamId (skip if not resolvable)
                if (!model.TryGetSearchParamId(spe.Parameter.Url, out var searchParamId) || searchParamId == 0)
                {
                    // If this is the _type search parameter, we don't create stats entries directly for it
                    return;
                }

                // Collect applicable resource types
                var resourceTypeIds = new HashSet<short>();

                // 1. If inside an AND group (Multiary) gather resource type constraints from siblings
                if (parentMultiaryContext != null)
                {
                    foreach (var siblingSpe in parentMultiaryContext.Expressions
                        .OfType<SearchParameterExpression>()
                        .Where(spe => spe.Parameter.Name == SearchParameterNames.ResourceType))
                    {
                        CollectResourceTypesFromExpression(siblingSpe.Expression, model, resourceTypeIds);
                    }
                }

                // 2. For chain level 1, derive types from predecessor chain expression
                if (resourceTypeIds.Count == 0 &&
                    chainLevel == 1 &&
                    tableIndex > 0)
                {
                    var prev = root.SearchParamTableExpressions[tableIndex - 1];
                    if (prev.Kind == SearchParamTableExpressionKind.Chain &&
                        prev.Predicate is SqlChainLinkExpression chainLink)
                    {
                        foreach (var rt in chainLink.ResourceTypes)
                        {
                            if (model.TryGetResourceTypeId(rt, out var rtId))
                            {
                                resourceTypeIds.Add(rtId);
                            }
                        }
                    }
                }

                // 3. Fall back to base resource types from SearchParameter definition
                if (resourceTypeIds.Count == 0 && spe.Parameter.BaseResourceTypes?.Count > 0)
                {
                    foreach (var baseType in spe.Parameter.BaseResourceTypes)
                    {
                        if (model.TryGetResourceTypeId(baseType, out var rtId))
                        {
                            resourceTypeIds.Add(rtId);
                        }
                    }
                }

                // Skip if still none (cannot reliably pair)
                if (resourceTypeIds.Count == 0)
                {
                    return;
                }

                // For ReferenceSearchParam, extract target reference resource types from the expression
                // to create per-target-type filtered statistics (Approach B).
                var referenceResourceTypeIds = new HashSet<short>();
                if (tableName == VLatest.ReferenceSearchParam.TableName)
                {
                    CollectReferenceResourceTypes(spe.Expression, model, referenceResourceTypeIds);
                }

                foreach (var rtId in resourceTypeIds)
                {
                    if (referenceResourceTypeIds.Count > 0)
                    {
                        // Create one entry per target type for Approach B stats
                        foreach (var refRtId in referenceResourceTypeIds)
                        {
                            collected.Add((tableName, rtId, searchParamId, refRtId));
                        }
                    }
                    else
                    {
                        collected.Add((tableName, rtId, searchParamId, null));
                    }
                }
            }

            /// <summary>
            /// Walks the inner expression tree of a reference search parameter to extract
            /// target resource type IDs from <see cref="StringExpression"/> nodes with
            /// <see cref="FieldName.ReferenceResourceType"/>.
            /// </summary>
            private static void CollectReferenceResourceTypes(Expression expression, SqlServerFhirModel model, HashSet<short> referenceResourceTypeIds)
            {
                switch (expression)
                {
                    case StringExpression se when se.FieldName == FieldName.ReferenceResourceType:
                        if (model.TryGetResourceTypeId(se.Value, out var rtId))
                        {
                            referenceResourceTypeIds.Add(rtId);
                        }

                        break;
                    case MultiaryExpression me:
                        foreach (var inner in me.Expressions)
                        {
                            CollectReferenceResourceTypes(inner, model, referenceResourceTypeIds);
                        }

                        break;
                    case SearchParameterExpression innerSpe:
                        CollectReferenceResourceTypes(innerSpe.Expression, model, referenceResourceTypeIds);
                        break;
                }
            }

            private static void CollectResourceTypesFromExpression(Expression expression, SqlServerFhirModel model, HashSet<short> resourceTypeIds)
            {
                switch (expression)
                {
                    case StringExpression se:
                        if (model.TryGetResourceTypeId(se.Value, out var rtId))
                        {
                            resourceTypeIds.Add(rtId);
                        }

                        break;
                    case MultiaryExpression me:
                        foreach (var inner in me.Expressions)
                        {
                            CollectResourceTypesFromExpression(inner, model, resourceTypeIds);
                        }

                        break;
                    case SearchParameterExpression innerSpe:
                        CollectResourceTypesFromExpression(innerSpe.Expression, model, resourceTypeIds);
                        break;
                }
            }

            private static HashSet<string> GetKeyColumns(string table) => SqlServerSearchService.GetKeyColumns(table);

            private async Task Create(string tableName, string columnName, short resourceTypeId, short searchParamId, short? referenceResourceTypeId, ISqlRetryService sqlRetryService, ILogger<SqlServerSearchService> logger, CancellationToken cancel)
            {
                // The 3-column reference-type filtered stat (which additionally filters on ReferenceResourceTypeId)
                // is gated behind a feature flag that is OFF by default. When disabled, fall back to the broader
                // 2-column filtered stat (ResourceTypeId + SearchParamId) so reference searches still get a stat.
                if (referenceResourceTypeId.HasValue && !_referenceResourceTypeFilteredStats.IsEnabled(sqlRetryService))
                {
                    referenceResourceTypeId = null;
                }

                if (_stats.ContainsKey((tableName, columnName, resourceTypeId, searchParamId, referenceResourceTypeId)))
                {
                    logger.LogInformation("ResourceSearchParamStats.FoundInCache Table={Table} Column={Column} Type={ResourceType} Param={SearchParam} RefType={ReferenceResourceType}", tableName, columnName, resourceTypeId, searchParamId, referenceResourceTypeId);
                    return;
                }

                try
                {
                    using var cmd = new SqlCommand() { CommandText = "dbo.CreateResourceSearchParamStats", CommandType = CommandType.StoredProcedure };
                    cmd.Parameters.AddWithValue("@Table", tableName[4..]); // remove dbo.
                    cmd.Parameters.AddWithValue("@Column", columnName);
                    cmd.Parameters.AddWithValue("@ResourceTypeId", resourceTypeId);
                    cmd.Parameters.AddWithValue("@SearchParamId", searchParamId);
                    cmd.Parameters.AddWithValue("@ReferenceResourceTypeId", (object)referenceResourceTypeId ?? DBNull.Value);
                    await cmd.ExecuteNonQueryAsync(sqlRetryService, logger, cancel);

                    _stats.TryAdd((tableName, columnName, resourceTypeId, searchParamId, referenceResourceTypeId), true);

                    logger.LogInformation("ResourceSearchParamStats.CreateStats.Completed Table={Table} Column={Column} Type={ResourceType} Param={SearchParam} RefType={ReferenceResourceType}", tableName, columnName, resourceTypeId, searchParamId, referenceResourceTypeId);
                }
                catch (SqlException ex)
                {
                    logger.LogWarning(ex, "ResourceSearchParamStats.CreateStats: Exception={Exception}", ex.Message);
                }
            }

            private async Task Init(ISqlRetryService sqlRetryService, ILogger<SqlServerSearchService> logger, CancellationToken cancel)
            {
                try
                {
                    var stats = await GetStatsFromDatabase(sqlRetryService, logger, cancel);

                    foreach (var stat in stats)
                    {
                        _stats.TryAdd(stat, true);
                    }

                    logger.LogInformation("ResourceSearchParamStats.Init: Stats={Stats}", stats.Count);
                }
                catch (SqlException ex)
                {
                    logger.LogWarning(ex, "ResourceSearchParamStats.Init: Exception={Exception}", ex.Message);
                }
            }
        }

        internal sealed class SqlSearchQueryResult
        {
            public int? TotalCount { get; init; }

            public List<SearchResultEntry> MatchedResources { get; init; }

            public List<SearchResultEntry> IncludedResources { get; init; }

            public short? ContinuationResourceTypeId { get; init; }

            public long? ContinuationResourceSurrogateId { get; init; }

            public long? MatchedResourceSurrogateIdStart { get; init; }

            public bool MoreResults { get; init; }

            public string SortValue { get; init; }

            public bool IsPartial { get; init; }
        }

        private sealed record PatientCityConditionQuery(SearchParameterInfo CityParameter, string City, SearchParameterInfo ReferenceParameter, SearchParameterInfo CodeParameter, string Code, bool ConditionFirst);

        private sealed class UnsupportedShardedSearchVisitor : DefaultExpressionVisitor<object, bool>
        {
            public static readonly UnsupportedShardedSearchVisitor Instance = new UnsupportedShardedSearchVisitor();

            private UnsupportedShardedSearchVisitor()
                : base((left, right) => left || right)
            {
            }

            public override bool VisitChained(ChainedExpression expression, object context) => true;

            public override bool VisitInclude(IncludeExpression expression, object context) => true;

            public override bool VisitSmartCompartment(SmartCompartmentSearchExpression expression, object context) => true;

            public override bool VisitVectorSearch(VectorSearchExpression expression, object context) => true;

            public override bool VisitNotReferenced(NotReferencedExpression expression, object context) => true;

            public override bool VisitNotReferencing(NotReferencingExpression expression, object context) => true;
        }

        private sealed class VectorSearchPresenceVisitor : DefaultExpressionVisitor<object, bool>
        {
            public static readonly VectorSearchPresenceVisitor Instance = new VectorSearchPresenceVisitor();

            private VectorSearchPresenceVisitor()
                : base((left, right) => left || right)
            {
            }

            public override bool VisitVectorSearch(VectorSearchExpression expression, object context) => true;
        }

        private class Token
        {
            internal Token(string code, int? systemId, string systemValue)
            {
                Code = code;
                SystemId = systemId;
                SystemValue = systemId.HasValue ? null : systemValue;
            }

            internal string Code { get; set; }

            internal int? SystemId { get; set; }

            internal string SystemValue { get; set; }
        }

        private class TokenListRowGenerator : ITableValuedParameterRowGenerator<IList<Token>, TokenListRow>
        {
            private readonly int _codeMaxLength = (int)VLatest.TokenSearchParam.Code.Metadata.MaxLength;

            public IEnumerable<TokenListRow> GenerateRows(IList<Token> tokens)
            {
                foreach (var token in tokens)
                {
                    string code;
                    string codeOverflow;
                    if (token.Code.Length > _codeMaxLength)
                    {
                        code = token.Code[.._codeMaxLength];
                        codeOverflow = token.Code[_codeMaxLength..];
                    }
                    else
                    {
                        code = token.Code;
                        codeOverflow = null;
                    }

                    yield return new TokenListRow(code, codeOverflow, token.SystemId, token.SystemValue);
                }
            }
        }
    }
}
