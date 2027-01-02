// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Lowering;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Storage;
using SortOrder = Microsoft.Health.Fhir.Core.Features.Search.SortOrder;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    internal class SqlServerSearchService : SearchService
    {
        internal const string ReuseQueryPlansParameterId = "Search.ReuseQueryPlans.IsEnabled";

        /// <summary>
        /// Feature flag that gates creation of the 3-column reference-type filtered statistic on the
        /// ReferenceSearchParam table (the stat that additionally filters on ReferenceResourceTypeId,
        /// i.e. <c>WHERE ResourceTypeId = .. AND SearchParamId = .. AND ReferenceResourceTypeId = ..</c>).
        /// Off by default: unless a row exists in the Parameters table with this Id set to an enabled
        /// value, these stats are not created and reference searches fall back to the broader 2-column
        /// filtered statistic (ResourceTypeId + SearchParamId).
        /// </summary>
        internal const string ReferenceResourceTypeFilteredStatsParameterId = "Search.ReferenceResourceTypeFilteredStats.IsEnabled";

        // A count ignores order and paging, so every count shares one page and one statement shape.
        private static readonly OrderAndPage CountPage = new(new OrderSpec.TypeThenSurrogate(SortOrder.Ascending), SortPhase.None, null, 0, false);
        private static readonly TimeSpan SurrogateIdRangeTimeout = TimeSpan.FromSeconds(1200);
        private static readonly object _locker = new object();
        private static ResourceSearchParamStats _resourceSearchParamStats;

        private readonly ISqlServerFhirModel _model;
        private readonly SearchPlanner _planner;
        private readonly SearchSqlEmitter _emitter;
        private readonly ISearchStatementExecutor _executor;
        private readonly ResourceIdLookup _idLookup;
        private readonly SearchStatisticsCollector _statistics;
        private readonly ISqlRetryService _sqlRetryService;
        private readonly SqlServerDataStoreConfiguration _sqlServerDataStoreConfiguration;
        private readonly FhirSqlServerConfiguration _fhirSqlServerConfiguration;
        private readonly CoreFeatureConfiguration _coreFeatureConfiguration;
        private readonly ICompressedRawResourceConverter _compressedRawResourceConverter;
        private readonly RequestContextAccessor<IFhirRequestContext> _requestContextAccessor;
        private readonly IQueryPlanReuseChecker _queryPlanReuseChecker;
        private readonly ILogger<SqlServerSearchService> _logger;

        public SqlServerSearchService(
            ISearchOptionsFactory searchOptionsFactory,
            IFhirDataStore fhirDataStore,
            ISqlServerFhirModel model,
            SearchPlanner planner,
            SearchSqlEmitter emitter,
            ISearchStatementExecutor executor,
            ResourceIdLookup idLookup,
            SearchStatisticsCollector statistics,
            ISqlRetryService sqlRetryService,
            IOptions<SqlServerDataStoreConfiguration> sqlServerDataStoreConfiguration,
            FhirSqlServerConfiguration fhirSqlServerConfiguration,
            RequestContextAccessor<IFhirRequestContext> requestContextAccessor,
            ICompressedRawResourceConverter compressedRawResourceConverter,
            IQueryPlanReuseChecker queryPlanReuseChecker,
            IOptions<CoreFeatureConfiguration> coreFeatureConfiguration,
            ILogger<SqlServerSearchService> logger)
            : base(searchOptionsFactory, fhirDataStore, logger)
        {
            _model = model;
            _planner = EnsureArg.IsNotNull(planner, nameof(planner));
            _emitter = EnsureArg.IsNotNull(emitter, nameof(emitter));
            _executor = EnsureArg.IsNotNull(executor, nameof(executor));
            _idLookup = EnsureArg.IsNotNull(idLookup, nameof(idLookup));
            _statistics = EnsureArg.IsNotNull(statistics, nameof(statistics));
            _sqlRetryService = EnsureArg.IsNotNull(sqlRetryService, nameof(sqlRetryService));
            _sqlServerDataStoreConfiguration = EnsureArg.IsNotNull(sqlServerDataStoreConfiguration?.Value, nameof(sqlServerDataStoreConfiguration));
            _fhirSqlServerConfiguration = EnsureArg.IsNotNull(fhirSqlServerConfiguration, nameof(fhirSqlServerConfiguration));
            _coreFeatureConfiguration = EnsureArg.IsNotNull(coreFeatureConfiguration?.Value, nameof(coreFeatureConfiguration));
            _requestContextAccessor = EnsureArg.IsNotNull(requestContextAccessor, nameof(requestContextAccessor));
            _compressedRawResourceConverter = compressedRawResourceConverter;
            _queryPlanReuseChecker = EnsureArg.IsNotNull(queryPlanReuseChecker, nameof(queryPlanReuseChecker));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        internal bool StoredProcedureLayerIsEnabled { get; set; } = true;

        internal ISqlServerFhirModel Model => _model;

        public override async Task<SearchResult> SearchAsync(SearchOptions searchOptions, CancellationToken cancellationToken)
        {
            AddLongUriSearchValueWarning(searchOptions.Expression, _requestContextAccessor.RequestContext, _logger);
            AddTruncatedSearchValueWarning(searchOptions.Expression, _requestContextAccessor.RequestContext, _logger);

            bool reusePlans = ReusePlans();
            if (searchOptions.IsIncludesOperation)
            {
                return searchOptions.CountOnly
                    ? await CountIncludesAsync(searchOptions, reusePlans, cancellationToken)
                    : await SearchIncludesAsync(searchOptions, reusePlans, cancellationToken);
            }

            if (searchOptions.CountOnly)
            {
                return new SearchResult(await CountMatchesAsync(searchOptions, reusePlans, cancellationToken), searchOptions.UnsupportedSearchParams);
            }

            SearchResult result = await SearchMatchesAsync(searchOptions, reusePlans, cancellationToken);
            if (searchOptions.IncludeTotal == TotalType.Accurate)
            {
                // A single page holds every match, so it needs no second read.
                result.TotalCount = searchOptions.ContinuationToken == null && result.ContinuationToken == null
                    ? result.Results.Count(r => r.SearchEntryMode == SearchEntryMode.Match)
                    : await CountMatchesAsync(searchOptions, reusePlans, cancellationToken);
            }

            return result;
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
            var statement = SurrogateIdRangeLookup.Create(_model.GetResourceTypeId(resourceType), startId, endId, windowEndId, includeHistory, includeDeleted);
#pragma warning disable CA2100 // The text is a constant procedure name.
            using var sqlCommand = new SqlCommand(statement.Text) { CommandType = statement.CommandType, CommandTimeout = GetSurrogateIdRangeCommandTimeout() };
#pragma warning restore CA2100
            sqlCommand.Parameters.AddRange([.. statement.Parameters]);
            SearchCommandLog.Write(sqlCommand, _sqlRetryService, _logger);
            List<SearchResultEntry> resources = null;
            await _sqlRetryService.ExecuteSql(
                sqlCommand,
                async (cmd, cancel) =>
                {
                    using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancel);
                    resources = new List<SearchResultEntry>();
                    while (await reader.ReadAsync(cancel))
                    {
                        var row = SearchRowReader.Read(reader, statement.Result);
                        if (row.IsInvisible)
                        {
                            continue;
                        }

                        var rawResource = new RawResource(Decompress(row, resourceType), FhirResourceFormat.Json, isMetaSet: row.IsRawResourceMetaSet);
                        resources.Add(ToEntry(row, row.IsMatch ? SearchEntryMode.Match : SearchEntryMode.Include, resourceType, rawResource));
                    }
                },
                _logger,
                null,
                cancellationToken);
            return new SearchResult(resources, null, null, new List<Tuple<string, string>>()) { TotalCount = resources.Count };
        }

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
            SearchCommandLog.Write(sqlCommand, _sqlRetryService, _logger);
            return await sqlCommand.ExecuteReaderAsync(_sqlRetryService, ReaderToSurrogateIdRange, _logger, cancellationToken);
        }

        private static string ReaderGetUsedResourceTypes(SqlDataReader sqlDataReader)
        {
            return sqlDataReader.GetString(1);
        }

        public override async Task<IReadOnlyList<string>> GetUsedResourceTypes(CancellationToken cancellationToken)
        {
            using var sqlCommand = new SqlCommand("dbo.GetUsedResourceTypes") { CommandType = CommandType.StoredProcedure };
            SearchCommandLog.Write(sqlCommand, _sqlRetryService, _logger);
            return await sqlCommand.ExecuteReaderAsync(_sqlRetryService, ReaderGetUsedResourceTypes, _logger, cancellationToken);
        }

        private int GetSurrogateIdRangeCommandTimeout()
        {
            return Math.Max((int)_sqlServerDataStoreConfiguration.CommandTimeout.TotalSeconds, 1200);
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
            ResourceSearchParamStats.ResetReferenceResourceTypeFilter();
        }

        internal async Task<IReadOnlyList<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)>> GetStatsFromDatabase(CancellationToken cancel)
        {
            return await ResourceSearchParamStats.GetStatsFromDatabase(_sqlRetryService, _logger, cancel);
        }

        private bool ReusePlans()
        {
            var context = _requestContextAccessor.RequestContext;
            if (context != null && context.Properties.TryGetValue(KnownQueryParameterNames.QueryCaching, out object value) && value != null)
            {
                var setting = Convert.ToString(value, CultureInfo.InvariantCulture);
                if (string.Equals(setting, QueryCacheSetting.Enabled, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (string.Equals(setting, QueryCacheSetting.Disabled, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (string.Equals(setting, QueryCacheSetting.Both, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("The {Header} value '{QueryCacheSetting}' is deprecated. The search runs once with the configured ReuseQueryPlans setting.", KnownHeaders.QueryCacheSetting, QueryCacheSetting.Both);
                }
            }

            return _fhirSqlServerConfiguration.ReuseQueryPlans;
        }

        private async Task<SearchResult> SearchMatchesAsync(SearchOptions options, bool reusePlans, CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();
            var order = ResolveOrder(options);
            var token = ParseContinuationToken(options.ContinuationToken);
            var phases = SortPhasePlanner.Remaining(order, token);

            var entries = new List<SearchResultEntry>();
            string continuation = null;
            string includesContinuation = null;
            int pageSize = options.MaxItemCount;
            int includeLimit = options.IncludeCount;
            for (int i = 0; i < phases.Count; i++)
            {
                // The request's token belongs to its first phase. A later phase starts from its first row.
                var phase = await SearchPhaseAsync(options, order, phases[i], i == 0 ? token : null, i > 0, pageSize, includeLimit, reusePlans, cancellationToken);
                if (phase == null)
                {
                    continue;
                }

                entries.AddRange(phase.Matches);
                entries.AddRange(phase.Includes);
                includesContinuation = CombinePhases(includesContinuation, phase.IncludesContinuation);
                if (phase.Continuation != null)
                {
                    continuation = phase.Continuation;
                    break;
                }

                pageSize -= phase.Matches.Count;
                includeLimit = Math.Max(includeLimit - phase.Includes.Count, 0);
                if (pageSize == 0)
                {
                    // The page is full. The sentinel makes the next request start the following phase, so nothing is read and dropped here.
                    if (i + 1 < phases.Count && await AnyMatchAsync(options, order, phases[i + 1], reusePlans, cancellationToken))
                    {
                        continuation = new ContinuationToken([SqlSearchConstants.SortSentinelValueForCt, 0L]).ToJson();
                    }

                    break;
                }
            }

            _logger.LogInformation("Continuation token is {ContinuationTokenPresent}returned.", continuation != null ? string.Empty : "not ");
            _logger.LogInformation("Includes continuation token is {ContinuationTokenPresent}returned", includesContinuation != null ? string.Empty : "not ");
            _logger.LogInformation("Search completed in {ElapsedMilliseconds}ms, query cache enabled: {QueryCacheEnabled}.", stopwatch.ElapsedMilliseconds, reusePlans);
            return new SearchResult(entries, continuation, options.Sort.ToList(), options.UnsupportedSearchParams, null, includesContinuation);
        }

        private static string CombinePhases(string first, string second)
        {
            if (first == null || second == null)
            {
                return first ?? second;
            }

            return ParseIssuedIncludesContinuationToken(first).WithSecondPhase(ParseIssuedIncludesContinuationToken(second)).ToJson();
        }

        /// <summary>
        /// Reads one page of one sort phase. Returns null when the plan proves that nothing can match, without touching the database.
        /// </summary>
        private async Task<PhaseResult> SearchPhaseAsync(
            SearchOptions options,
            OrderSpec order,
            SortPhase phase,
            ContinuationToken token,
            bool startedByThisRequest,
            int pageSize,
            int includeLimit,
            bool reusePlans,
            CancellationToken cancellationToken)
        {
            var page = SearchCompilationInput.CreatePage(order, token, phase, pageSize, lookahead: true);
            var plan = Plan(Input(options, page, RowProjection(options), IncludeMode.Inline, includeLimit), options.Expression);

            // A background job that passes a surrogate id range reads that range as stored, whatever the expression says.
            var range = SurrogateIdRangeLookup.TryCreate(options, _model);
            if (range == null)
            {
                if (plan.Filter is MatchFilter.Empty)
                {
                    return null;
                }

                await CreateStatsAsync(plan, cancellationToken);

                // SqlServerFhirDataStore retries on its own, so the lookup runs outside the statement executor.
                if (StoredProcedureLayerIsEnabled && await _idLookup.TryExecuteAsync(plan, options, cancellationToken) is { } found)
                {
                    _logger.LogInformation("Get resources by ids was handled via GetAsync()");
                    return new PhaseResult([.. found.Results], [], null, null);
                }
            }

            var rows = await _executor.ExecuteAsync(
                shape => range ?? (StoredProcedureLayerIsEnabled ? TokenLookup.TryCreate(plan, _model) : null) ?? Emit(plan, shape, options, reusePlans),
                (reader, result, cancel) => ReadPageAsync(reader, result, pageSize, cancel),
                range == null ? _sqlServerDataStoreConfiguration.CommandTimeout : SurrogateIdRangeTimeout,
                cancellationToken);

            var matches = rows.Matches.ConvertAll(row => ToEntry(row, SearchEntryMode.Match, options.OnlyIds));
            var includes = rows.Includes.ConvertAll(row => ToEntry(row, SearchEntryMode.Include, options.OnlyIds));
            bool partial = rows.IsPartial;
            bool canReplayIncludes = options.IncludesOperationSupported && !options.ContainsIterativeInclude;
            if (!options.IncludesOperationSupported && includes.Count > includeLimit)
            {
                includes.RemoveRange(includeLimit, includes.Count - includeLimit);
                partial = true;
            }

            string includesContinuation = null;
            if (canReplayIncludes &&
                plan.Includes.Mode == IncludeMode.Inline &&
                rows.Matches.Count > 0 &&
                (partial || includes.Count > includeLimit))
            {
                // The page holds more included resources than it may return. Read the first page of them the way $includes will read the rest.
                var first = await SearchIncludesPageAsync(
                    options,
                    MatchPageToken(order, rows.Matches, startedByThisRequest, options.ContinuationToken),
                    includeLimit,
                    startedByThisRequest,
                    pageSize + 1,
                    reusePlans,
                    cancellationToken);
                includes = [.. first.Results];
                includesContinuation = first.IncludesContinuationToken;
                partial = !string.IsNullOrEmpty(includesContinuation);
            }

            if (partial)
            {
                _logger.LogWarning("Bundle Partial Result (TruncatedIncludeMessage)");
                _requestContextAccessor.RequestContext?.BundleIssues?.Add(
                    new OperationOutcomeIssue(
                        OperationOutcomeConstants.IssueSeverity.Warning,
                        OperationOutcomeConstants.IssueType.Incomplete,
                        options.IncludesOperationSupported ? (options.ContainsIterativeInclude ? Core.Resources.TruncatedIncludeMessageForIterativeInclude : Core.Resources.TruncatedIncludeMessageForIncludes) : Core.Resources.TruncatedIncludeMessage));
            }

            return new PhaseResult(matches, includes, rows.HasMore ? NextPageToken(order, rows.Matches[^1]).ToJson() : null, includesContinuation);
        }

        private static ContinuationToken NextPageToken(OrderSpec order, SearchRow last) => order switch
        {
            OrderSpec.TypeThenSurrogate => new([last.ResourceTypeId, last.ResourceSurrogateId]),
            OrderSpec.Surrogate => new([last.ResourceSurrogateId]),
            OrderSpec.SearchValue => new([last.SortValue, last.ResourceSurrogateId]),
            _ => throw new ArgumentOutOfRangeException(nameof(order)),
        };

        private static IncludesContinuationToken MatchPageToken(OrderSpec order, List<SearchRow> matches, bool startedByThisRequest, string continuationToken)
        {
            SearchRow first = matches[0];
            SearchRow last = matches[^1];
            if (order is not OrderSpec.SearchValue)
            {
                return new([last.ResourceTypeId, first.ResourceSurrogateId, last.ResourceSurrogateId, null, null, startedByThisRequest]);
            }

            // A custom sort order is unrelated to surrogate ids, so the token replays the exact page and phase instead of an interval.
            return new([last.ResourceTypeId, first.ResourceSurrogateId, last.ResourceSurrogateId, null, null, startedByThisRequest, null, startedByThisRequest ? null : continuationToken, matches.Count]);
        }

        private async Task<bool> AnyMatchAsync(SearchOptions options, OrderSpec order, SortPhase phase, bool reusePlans, CancellationToken cancellationToken)
        {
            var page = SearchCompilationInput.CreatePage(order, null, phase, 1, lookahead: false);
            var plan = Plan(Input(options, page, Projection.KeysOnly, IncludeMode.None, 0), options.Expression);
            if (plan.Filter is MatchFilter.Empty)
            {
                return false;
            }

            await CreateStatsAsync(plan, cancellationToken);
            return await _executor.ExecuteAsync(
                shape => Emit(plan, shape, options, reusePlans),
                static (reader, _, cancel) => reader.ReadAsync(cancel),
                _sqlServerDataStoreConfiguration.CommandTimeout,
                cancellationToken);
        }

        private async Task<int> CountMatchesAsync(SearchOptions options, bool reusePlans, CancellationToken cancellationToken)
        {
            var plan = Plan(Input(options, CountPage, Projection.Count, IncludeMode.None, 0), options.Expression);
            return plan.Filter is MatchFilter.Empty ? 0 : await CountAsync(plan, options, reusePlans, null, cancellationToken);
        }

        private async Task<int> CountAsync(SqlSearchPlan plan, SearchOptions options, bool reusePlans, Func<SqlException, bool> shouldNotRetry, CancellationToken cancellationToken)
        {
            await CreateStatsAsync(plan, cancellationToken);
            long count = await _executor.ExecuteAsync(
                shape => Emit(plan, shape, options, reusePlans),
                static async (reader, _, cancel) =>
                {
                    await reader.ReadAsync(cancel);
                    return reader.GetInt64(0);
                },
                _sqlServerDataStoreConfiguration.CommandTimeout,
                cancellationToken,
                shouldNotRetry);
            if (count > int.MaxValue)
            {
                string message = string.Format(CultureInfo.InvariantCulture, Core.Resources.SearchCountResultsExceedLimit, count, int.MaxValue);
                _requestContextAccessor.RequestContext?.BundleIssues?.Add(
                    new OperationOutcomeIssue(OperationOutcomeConstants.IssueSeverity.Error, OperationOutcomeConstants.IssueType.NotSupported, message));
                _logger.LogWarning("Invalid Search Operation (SearchCountResultsExceedLimit)");
                throw new InvalidSearchOperationException(message);
            }

            return (int)count;
        }

        private async Task<SearchResult> CountIncludesAsync(SearchOptions options, bool reusePlans, CancellationToken cancellationToken)
        {
            // The count covers the whole original search, so the token only has to be one this server could have issued.
            ParseIncludesContinuationToken(options);
            var plan = Plan(Input(options, CountPage, Projection.Count, IncludeMode.OperationCount, 0), options.Expression);
            if (plan.Includes.Mode == IncludeMode.None || plan.Filter is MatchFilter.Empty)
            {
                // Nothing to include, so nothing to count. Primary matches are never counted by $includes.
                return new SearchResult(0, options.UnsupportedSearchParams);
            }

            try
            {
                return new SearchResult(await CountAsync(plan, options, reusePlans, IsCapacityFailure, cancellationToken), options.UnsupportedSearchParams);
            }
            catch (SqlException ex) when (ex.Number is SqlErrorCodes.TimeoutExpired or 1222)
            {
                // Translate only after the SQL retries have finished: -2 is the client command timeout and
                // 1222 is the server lock-request timeout. Do not match exception messages.
                _logger.LogWarning(ex, "$includes _summary=count failed with SQL timeout error {SqlErrorNumber}.", ex.Number);
                throw new RequestTimeoutException(Resources.ExecutionTimeoutExpired, ex);
            }
            catch (SqlException ex) when (IsCapacityFailure(ex))
            {
                _logger.LogWarning(ex, "$includes _summary=count failed with SQL capacity error {SqlErrorNumber}.", ex.Number);
                throw new ServiceUnavailableException(Resources.IncludesCountResourceExhausted, ex);
            }
        }

        // Known capacity failures only: 701 (insufficient memory), 1105 (filegroup allocation),
        // 1204 (lock resources), 8645 (memory-grant wait), 8651 (memory grant unavailable),
        // 10928/10929 (Azure SQL resource limits), 40501 (service busy), 49918 (insufficient resources).
        // Other SQL failures, including query-plan errors, keep their usual handling.
        private static bool IsCapacityFailure(SqlException exception) =>
            exception.Number is 701 or 1105 or 1204 or 8645 or 8651 or 10928 or 10929 or 40501 or 49918;

        private async Task<SearchResult> SearchIncludesAsync(SearchOptions options, bool reusePlans, CancellationToken cancellationToken)
        {
            var token = ParseIncludesContinuationToken(options);
            var result = await SearchIncludesPageAsync(options, token, options.IncludeCount, token.SortQuerySecondPhase ?? false, options.MaxItemCount + 1, reusePlans, cancellationToken);
            var secondPhase = token.SecondPhaseContinuationToken;
            if (secondPhase == null)
            {
                return result;
            }

            int count = result.Results.Count();
            if (count < options.IncludeCount)
            {
                if (result.IncludesContinuationToken != null)
                {
                    return result;
                }

                // The first phase of the match page has no more included resources. Fill the page from the second phase.
                var rest = await SearchIncludesPageAsync(options, secondPhase, options.IncludeCount - count, true, options.MaxItemCount + 1, reusePlans, cancellationToken);
                return new SearchResult([.. result.Results, .. rest.Results], null, rest.SortOrder, rest.UnsupportedSearchParameters, null, rest.IncludesContinuationToken);
            }

            // The page is full. The next page continues this phase if it has more, and starts the second phase otherwise.
            string next = result.IncludesContinuationToken == null
                ? secondPhase.ToJson()
                : ParseIssuedIncludesContinuationToken(result.IncludesContinuationToken).WithSecondPhase(secondPhase).ToJson();
            return new SearchResult(result.Results, null, result.SortOrder, result.UnsupportedSearchParameters, null, next);
        }

        /// <summary>
        /// Reads one page of the resources included by the match page that the token identifies.
        /// </summary>
        private async Task<SearchResult> SearchIncludesPageAsync(
            SearchOptions options,
            IncludesContinuationToken token,
            int includeLimit,
            bool secondPhase,
            int rangePageSize,
            bool reusePlans,
            CancellationToken cancellationToken)
        {
            var order = ResolveOrder(options);
            OrderAndPage page;
            SurrogateIdRange replay = default;
            if (token.MatchPageSize is int matchPageSize)
            {
                var matchToken = ParseContinuationToken(token.MatchContinuationToken);
                page = SearchCompilationInput.CreatePage(order, matchToken, ReplayPhase(order, matchToken, secondPhase), matchPageSize, lookahead: false);
            }
            else
            {
                replay = new(token.MatchResourceSurrogateIdMin, token.MatchResourceSurrogateIdMax);
                page = SearchCompilationInput.CreatePage(order, null, ReplayPhase(order, null, secondPhase), rangePageSize, lookahead: false);
            }

            var cursor = token.IncludeResourceTypeId is short typeId && token.IncludeResourceSurrogateId is long surrogateId ? new IncludeCursor(typeId, surrogateId) : null;
            var plan = Plan(Input(options, page, RowProjection(options), IncludeMode.Operation, includeLimit, cursor, replay), options.Expression);
            var entries = new List<SearchResultEntry>();
            IncludesContinuationToken next = null;
            if (plan.Includes.Mode != IncludeMode.None && plan.Filter is not MatchFilter.Empty)
            {
                await CreateStatsAsync(plan, cancellationToken);
                var (rows, overflow) = await _executor.ExecuteAsync(
                    shape => Emit(plan, shape, options, reusePlans),
                    (reader, result, cancel) => ReadIncludesAsync(reader, result, includeLimit, cancel),
                    _sqlServerDataStoreConfiguration.CommandTimeout,
                    cancellationToken);
                entries = rows.ConvertAll(row => ToEntry(row, SearchEntryMode.Include, options.OnlyIds));
                if (overflow != null)
                {
                    // The cursor is exclusive, so it stops just before the first resource that did not fit.
                    _logger.LogWarning("Bundle Partial Result (TruncatedIncludeMessage)");
                    next = token.WithIncludeCursor(overflow.ResourceTypeId, overflow.ResourceSurrogateId - 1);
                }
            }

            return new SearchResult(entries, null, options.Sort.ToList(), options.UnsupportedSearchParams, null, next?.ToJson());
        }

        // A phase the search started itself has no token of its own. Otherwise the match token names the phase it was issued in.
        private static SortPhase ReplayPhase(OrderSpec order, ContinuationToken matchToken, bool secondPhase) =>
            secondPhase ? SortPhasePlanner.Remaining(order, null)[^1] : SortPhasePlanner.Remaining(order, matchToken)[0];

        private static async Task<PageRows> ReadPageAsync(DbDataReader reader, ResultShape shape, int pageSize, CancellationToken cancellationToken)
        {
            var matches = new List<SearchRow>();
            var includes = new List<SearchRow>();
            bool hasMore = false;
            bool partial = false;
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = SearchRowReader.Read(reader, shape);
                if (row.IsInvisible)
                {
                    continue;
                }

                if (row.IsMatch && matches.Count >= pageSize)
                {
                    // The lookahead row proves there is a next page. It belongs to that page.
                    hasMore = true;
                    continue;
                }

                (row.IsMatch ? matches : includes).Add(row);
                partial |= row.IsPartial;
            }

            return new(matches, includes, hasMore, partial);
        }

        private static async Task<(List<SearchRow> Rows, SearchRow Overflow)> ReadIncludesAsync(DbDataReader reader, ResultShape shape, int limit, CancellationToken cancellationToken)
        {
            var rows = new List<SearchRow>();
            SearchRow overflow = null;
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = SearchRowReader.Read(reader, shape);
                if (row.IsInvisible)
                {
                    continue;
                }

                if (rows.Count < limit)
                {
                    rows.Add(row);
                }
                else
                {
                    overflow ??= row;
                }
            }

            return (rows, overflow);
        }

        private SearchResultEntry ToEntry(SearchRow row, SearchEntryMode mode, bool onlyIds)
        {
            string resourceType = _model.GetResourceTypeName(row.ResourceTypeId);
            RawResource rawResource = onlyIds ? null : new RawResource(new Lazy<string>(() => Decompress(row, resourceType)), FhirResourceFormat.Json, isMetaSet: row.IsRawResourceMetaSet);
            return ToEntry(row, mode, resourceType, rawResource);
        }

        private static SearchResultEntry ToEntry(SearchRow row, SearchEntryMode mode, string resourceType, RawResource rawResource) =>
            new(
                new ResourceWrapper(
                    row.ResourceId,
                    row.Version.ToString(CultureInfo.InvariantCulture),
                    resourceType,
                    rawResource,
                    new ResourceRequest(row.RequestMethod),
                    row.ResourceSurrogateId.ToLastUpdated(),
                    row.IsDeleted,
                    null,
                    null,
                    null,
                    row.SearchParamHash,
                    row.ResourceSurrogateId)
                {
                    IsHistory = row.IsHistory,
                },
                mode);

        private string Decompress(SearchRow row, string resourceType)
        {
            using var stream = new MemoryStream(row.RawResource ?? []);
            string resource = _compressedRawResourceConverter.ReadCompressedRawResource(stream);
            _logger.LogDebug("ResourceSurrogateId: {ResourceSurrogateId}; ResourceTypeId: {ResourceTypeId}; Decompressed length: {RawResourceLength}", row.ResourceSurrogateId, row.ResourceTypeId, resource.Length);
            if (string.IsNullOrEmpty(resource))
            {
                resource = MissingResourceFactory.CreateJson(row.ResourceId, resourceType, "warning", "incomplete");
                _requestContextAccessor.SetMissingResourceCode(HttpStatusCode.PartialContent);
            }

            return resource;
        }

        private static Projection RowProjection(SearchOptions options) => options.OnlyIds ? Projection.KeysOnly : Projection.KeysAndResource;

        /// <summary>
        /// Picks the order of the page. Without a sort, and for a search over one resource type, the page follows the primary key.
        /// History keeps the requested order.
        /// </summary>
        private OrderSpec ResolveOrder(SearchOptions options)
        {
            if (options.Sort.Count == 0)
            {
                return new OrderSpec.TypeThenSurrogate(SortOrder.Ascending);
            }

            var (parameter, direction) = options.Sort[0];
            switch (parameter.Name)
            {
                case SearchParameterNames.ResourceType:
                    return new OrderSpec.TypeThenSurrogate(direction);
                case SearchParameterNames.LastUpdated:
                    bool singleType = !options.ResourceVersionTypes.HasFlag(ResourceVersionType.History) &&
                        TypeConstraintVisitor.Instance.Visit(options.Expression, _model) is (not null, not null);
                    return singleType ? new OrderSpec.TypeThenSurrogate(direction) : new OrderSpec.Surrogate(direction);
                default:
                    return new OrderSpec.SearchValue(parameter, direction);
            }
        }

        private ContinuationToken ParseContinuationToken(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var token = ContinuationToken.FromString(value);
            if (token == null)
            {
                _logger.LogWarning("Bad Request (InvalidContinuationToken)");
                throw new BadRequestException(Resources.InvalidContinuationToken);
            }

            // The token is client supplied. The server never issues a resource type id outside the model's range.
            if (token.ResourceTypeId is short typeId && (typeId < _model.ResourceTypeIdRange.lowestId || typeId > _model.ResourceTypeIdRange.highestId))
            {
                _logger.LogWarning("Bad Request (InvalidContinuationToken): resource type id out of range");
                throw new BadRequestException(Resources.InvalidContinuationToken);
            }

            return token;
        }

        private IncludesContinuationToken ParseIncludesContinuationToken(SearchOptions options)
        {
            var token = IncludesContinuationToken.FromString(options.IncludesContinuationToken);
            var second = token?.SecondPhaseContinuationToken;
            int limit = _coreFeatureConfiguration.MaxItemCountPerSearch;
            if (token == null || second?.SecondPhaseContinuationToken != null || token.MatchPageSize > limit || second?.MatchPageSize > limit)
            {
                _logger.LogWarning("Bad Request (InvalidIncludesContinuationToken)");
                throw new BadRequestException(Resources.InvalidIncludesContinuationToken);
            }

            return token;
        }

        /// <summary>
        /// Reads an includes continuation token this server just produced.
        /// A failure is an internal error, not a client error.
        /// </summary>
        /// <param name="json">The token string returned by the search.</param>
        /// <returns>The parsed token.</returns>
        private static IncludesContinuationToken ParseIssuedIncludesContinuationToken(string json)
        {
            return IncludesContinuationToken.FromString(json)
                ?? throw new InvalidOperationException("An includes continuation token produced by the search could not be read.");
        }

        private SearchCompilationInput Input(
            SearchOptions options,
            OrderAndPage page,
            Projection projection,
            IncludeMode includeMode,
            int includeLimit,
            IncludeCursor includeCursor = null,
            SurrogateIdRange replayRange = default) =>
            new(
                options.ResourceVersionTypes,
                page,
                projection,
                includeMode,
                includeLimit,
                _requestContextAccessor.RequestContext?.AccessControlContext?.CompartmentResourceType,
                includeCursor,
                replayRange,
                _fhirSqlServerConfiguration.EnableFhirDateContainment,
                _fhirSqlServerConfiguration.EnableScalarTemporalEqualityRewriter,
                _fhirSqlServerConfiguration.EnableInstantDateTimeRewriter);

        private SqlSearchPlan Plan(SearchCompilationInput input, Expression expression)
        {
            try
            {
                return _planner.Plan(input, expression);
            }
            catch (UnauthorizedFhirActionException)
            {
                // A compartment-bound caller always carries a compartment expression, so this means a rewrite dropped it.
                _logger.LogCritical(
                    "SMART {CompartmentResourceType} compartment restriction is active but no compartment authorization context was constructed; refusing to generate _include/_revinclude or chained/_has SQL without compartment authorization.",
                    input.CompartmentResourceType);
                throw;
            }
        }

        private SearchStatement Emit(SqlSearchPlan plan, PhysicalShape shape, SearchOptions options, bool reusePlans) =>
            _emitter.Emit(
                plan,
                shape,
                reusePlans && _queryPlanReuseChecker.CanReuseQueryPlan(options),
                isAsyncOperation: options.IsAsyncOperation,
                queryShape: options.NormalizedQueryShape);

        private async Task CreateStatsAsync(SqlSearchPlan plan, CancellationToken cancellationToken)
        {
            var keys = _statistics.Collect(plan);
            if (keys.Count == 0)
            {
                return;
            }

            if (_resourceSearchParamStats == null)
            {
                lock (_locker)
                {
                    _resourceSearchParamStats ??= new ResourceSearchParamStats(_sqlRetryService, _logger, cancellationToken);
                }
            }

            foreach (var key in keys)
            {
                await _resourceSearchParamStats.Create(key, _sqlRetryService, _logger, cancellationToken);
            }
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

        private sealed record PageRows(List<SearchRow> Matches, List<SearchRow> Includes, bool HasMore, bool IsPartial);

        private sealed record PhaseResult(List<SearchResultEntry> Matches, List<SearchResultEntry> Includes, string Continuation, string IncludesContinuation);
    }
}
