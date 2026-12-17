// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using SqlContinuationToken = Microsoft.Health.Fhir.SqlServer.Features.Search.ContinuationToken;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Searches the shards of a patient-centric sharded store (ADR 2611 section 3).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A search is routed to the shards that can hold its results (see <see cref="ShardSearchRouting"/>), or to every shard.
    /// Each shard runs the single-database search, and the coordinator merges the pages in the database sort order
    /// (resource type id, then surrogate id), breaking ties by shard id. A sort by a date or string search parameter is merged
    /// by the sort value each shard reports, with the resources missing the value first (ascending) or last (descending).
    /// The continuation token carries the shard map version and the token of each shard that has more results.
    /// </para>
    /// <para>
    /// Replicated resources and SearchParameter resources have a copy on every shard. They are read from one shard of the route
    /// (the first), and the other shards exclude their types, so each resource is returned once.
    /// </para>
    /// <para>
    /// Chained searches and <c>_has</c> whose far side can be on another shard are resolved inner-first by
    /// <see cref="ShardChainResolver"/>, and the outer search is routed by the resulting reference or <c>_id</c> condition.
    /// <c>_include</c> and <c>_revinclude</c> run on each shard against its own resources, and the coordinator then adds the
    /// included resources that are on other shards (see <see cref="CompleteIncludesAsync"/>).
    /// Under fine-grained access control (a SMART compartment or granular scopes), which each shard's SQL enforces, both steps
    /// fail closed: chains are evaluated within each shard, and cross-shard includes are withheld. The bundle gets a warning.
    /// </para>
    /// </remarks>
    internal sealed class ShardedSearchService : SearchService
    {
        private const int MaxParallelPointerReads = 8;

        /// <summary>
        /// The most resource ids a patient search restricts a shard to that holds only the patient's pointed resources.
        /// </summary>
        internal const int MaxPointerIdRestriction = 100;

        private const int IncludesCountBatchSize = 1000;
        private const int MaxIncludesCountMatches = 100_000;
        private const int MaxWildcardRevIncludeKeys = 100_000;

        private readonly ShardedFhirDataStore _dataStore;
        private readonly IShardStoreProvider _stores;
        private readonly IShardMap _shardMap;
        private readonly ShardReadiness _readiness;
        private readonly ResourcePlacementPolicy _placement;
        private readonly ShardSearchRouting _routing;
        private readonly ISqlServerFhirModel _model;
        private readonly ISearchParameterDefinitionManager.SearchableSearchParameterDefinitionManagerResolver _searchParameterDefinitionManagerResolver;
        private readonly RequestContextAccessor<IFhirRequestContext> _requestContextAccessor;
        private readonly ShardingMetrics _metrics;
        private readonly ShardChainResolver _chains;
        private readonly ILogger<ShardedSearchService> _logger;
        private IReadOnlyList<string> _allResourceTypes;

        public ShardedSearchService(
            ISearchOptionsFactory searchOptionsFactory,
            ShardedFhirDataStore dataStore,
            IShardStoreProvider stores,
            IShardMap shardMap,
            ShardReadiness readiness,
            ResourcePlacementPolicy placement,
            PrimaryPatientResolver primaryPatientResolver,
            ISqlServerFhirModel model,
            ISearchParameterDefinitionManager.SearchableSearchParameterDefinitionManagerResolver searchParameterDefinitionManagerResolver,
            RequestContextAccessor<IFhirRequestContext> requestContextAccessor,
            ShardingMetrics metrics,
            ILogger<ShardedSearchService> logger)
            : base(searchOptionsFactory, dataStore, logger)
        {
            _metrics = EnsureArg.IsNotNull(metrics, nameof(metrics));
            _chains = new ShardChainResolver(stores, dataStore, metrics, searchParameterDefinitionManagerResolver);
            _dataStore = EnsureArg.IsNotNull(dataStore, nameof(dataStore));
            _stores = EnsureArg.IsNotNull(stores, nameof(stores));
            _shardMap = EnsureArg.IsNotNull(shardMap, nameof(shardMap));
            _readiness = EnsureArg.IsNotNull(readiness, nameof(readiness));
            _placement = EnsureArg.IsNotNull(placement, nameof(placement));
            _routing = new ShardSearchRouting(placement, EnsureArg.IsNotNull(primaryPatientResolver, nameof(primaryPatientResolver)));
            _model = EnsureArg.IsNotNull(model, nameof(model));
            _searchParameterDefinitionManagerResolver = EnsureArg.IsNotNull(searchParameterDefinitionManagerResolver, nameof(searchParameterDefinitionManagerResolver));
            _requestContextAccessor = EnsureArg.IsNotNull(requestContextAccessor, nameof(requestContextAccessor));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        private enum MergeOrder
        {
            TypeThenSurrogateId,
            SurrogateId,
            CustomSort,
        }

        private IReadOnlyList<string> AllResourceTypes
        {
            get
            {
                if (_allResourceTypes == null)
                {
                    (short lowestId, short highestId) = _model.ResourceTypeIdRange;
                    var types = new List<string>(highestId - lowestId + 1);
                    for (short id = lowestId; id <= highestId; id++)
                    {
                        types.Add(_model.GetResourceTypeName(id));
                    }

                    _allResourceTypes = types;
                }

                return _allResourceTypes;
            }
        }

        /// <inheritdoc />
        public override async Task<SearchResult> SearchAsync(SearchOptions searchOptions, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(searchOptions, nameof(searchOptions));

            if (IsCatalogSearch(searchOptions.Expression))
            {
                return await _stores.Catalog.SearchAsync(searchOptions, cancellationToken);
            }

            await _readiness.EnsureReadyAsync(cancellationToken);
            ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);

            if (map.ShardIds.Count > 1 && _chains.HasCrossShardChain(searchOptions.Expression))
            {
                if (HasFineGrainedAccessControl())
                {
                    // The far side of a chain is authorized per shard by its SQL, which the inner-first rewrite would bypass, so
                    // each shard evaluates the chain over its own resources. Matches through other shards may be missing.
                    _metrics.ChainEvaluatedPerShard();
                    AddWarning(Resources.ShardingChainEvaluatedPerShard);
                }
                else
                {
                    // Chains are resolved again on each page, so a page reflects the far-side resources that exist when it's read.
                    HashSet<string> searchTypes = GetTypes(searchOptions.Expression);
                    Expression expression = await RestrictChainsToOuterAsync(searchOptions, searchTypes, searchOptions.Expression, map, cancellationToken);
                    if (expression != null)
                    {
                        expression = await _chains.RewriteAsync(
                            expression,
                            searchTypes,
                            (types, condition, ct) => FindChainMatchesAsync(searchOptions, types, condition, map, ct),
                            cancellationToken);
                    }

                    if (expression == null)
                    {
                        return NoMatches(searchOptions);
                    }

                    searchOptions = searchOptions.Clone();
                    searchOptions.Expression = expression;
                }
            }

            ShardSearchPlan plan = await PlanAsync(searchOptions.Expression, map, cancellationToken);

            if (searchOptions.IsIncludesOperation)
            {
                return await SearchIncludesAsync(searchOptions, plan, map, cancellationToken);
            }

            if (searchOptions.CountOnly)
            {
                int count = await CountAsync(searchOptions, plan, plan.Shards, cancellationToken);
                return new SearchResult(count, searchOptions.UnsupportedSearchParams);
            }

            List<ShardedContinuationToken.ShardToken> cursor = GetCursor(searchOptions.ContinuationToken, plan, map);
            if (cursor.Count == 0)
            {
                return await EmptyAsync(searchOptions, plan, cancellationToken);
            }

            if (plan.Shards.Count == 1)
            {
                // One shard holds every result, so its search (sort, total and includes) is the answer.
                return await SearchSingleShardAsync(searchOptions, plan, map, cursor[0], cancellationToken);
            }

            return await SearchShardsAsync(searchOptions, plan, map, cursor, cancellationToken);
        }

        /// <inheritdoc />
        public override async Task<IReadOnlyList<string>> GetUsedResourceTypes(CancellationToken cancellationToken)
        {
            await _readiness.EnsureReadyAsync(cancellationToken);
            ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);
            IReadOnlyList<string>[] types = await Task.WhenAll(map.ShardIds.Select(s => _stores.GetShard(s).GetUsedResourceTypesAsync(cancellationToken)));
            return types.SelectMany(t => t).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();
        }

        /// <inheritdoc />
        public override bool IsValidResourceType(string resourceType) => _model.TryGetResourceTypeId(resourceType, out _);

        /// <inheritdoc />
        public override async Task<SearchResult> SearchBySurrogateIdRange(string resourceType, long startId, long endId, CancellationToken cancellationToken)
        {
            await _readiness.EnsureReadyAsync(cancellationToken);
            ShardMapSnapshot map = await _shardMap.GetAsync(cancellationToken);
            SearchResult[] results = await Task.WhenAll(map.ShardIds.Select(s => _stores.GetShard(s).SearchBySurrogateIdRangeAsync(resourceType, startId, endId, cancellationToken)));
            return new SearchResult(results.SelectMany(r => r.Results).ToList(), null, null, Array.Empty<Tuple<string, string>>());
        }

        /// <inheritdoc />
        public override Task<IReadOnlyList<(long StartId, long EndId, int Count)>> GetSurrogateIdRanges(string resourceType, long startId, long endId, int rangeSize, int numberOfRanges, bool up, CancellationToken cancellationToken, bool activeOnly = false)
            => throw new SearchOperationNotSupportedException(Resources.ShardingOperationNotSupported);

        /// <inheritdoc />
        public override Task<SearchResult> SearchForReindexInternalAsync(SearchOptions searchOptions, string searchParameterHash, CancellationToken cancellationToken)
            => throw new SearchOperationNotSupportedException(Resources.ShardingOperationNotSupported);

        private static bool IsCatalogSearch(Expression expression)
        {
            HashSet<string> types = GetTypes(expression);
            return types?.Count == 1 && ShardedFhirDataStore.IsCatalogHomed(types.First());
        }

        /// <summary>
        /// Gets the resource types the <c>_type</c> conditions of a search allow, or <c>null</c> when it has none.
        /// </summary>
        private static HashSet<string> GetTypes(Expression expression)
        {
            var conjuncts = new List<Expression>();
            if (expression is MultiaryExpression { MultiaryOperation: MultiaryOperator.And } and)
            {
                conjuncts.AddRange(and.Expressions);
            }
            else if (expression != null)
            {
                conjuncts.Add(expression);
            }

            HashSet<string> types = null;
            foreach (Expression conjunct in conjuncts)
            {
                if (ShardSearchRouting.TryGetTypes(conjunct, out HashSet<string> conjunctTypes))
                {
                    types ??= conjunctTypes;
                    types.IntersectWith(conjunctTypes);
                }
            }

            return types;
        }

        private static SearchResult NoMatches(SearchOptions searchOptions)
        {
            if (searchOptions.CountOnly)
            {
                return new SearchResult(0, searchOptions.UnsupportedSearchParams);
            }

            var result = SearchResult.Empty(searchOptions.UnsupportedSearchParams);
            if (searchOptions.IncludeTotal == TotalType.Accurate && !searchOptions.IsIncludesOperation)
            {
                result.TotalCount = 0;
            }

            return result;
        }

        /// <summary>
        /// Finds the far-side resources of a chain on every shard that can hold them, for <see cref="ShardChainResolver"/>.
        /// </summary>
        private async Task<IReadOnlyList<ShardChainResolver.Match>> FindChainMatchesAsync(
            SearchOptions searchOptions,
            IReadOnlyList<string> resourceTypes,
            Expression condition,
            ShardMapSnapshot map,
            CancellationToken cancellationToken)
        {
            Expression inner = await RestrictChainsToOuterAsync(searchOptions, resourceTypes, condition, map, cancellationToken);
            if (inner != null)
            {
                inner = await _chains.RewriteAsync(
                    inner,
                    resourceTypes.ToArray(),
                    (types, nested, ct) => FindChainMatchesAsync(searchOptions, types, nested, map, ct),
                    cancellationToken);
            }

            if (inner == null)
            {
                return Array.Empty<ShardChainResolver.Match>();
            }

            IReadOnlyList<ShardChainResolver.Match> matches = await FindMatchesAsync(searchOptions, resourceTypes, inner, map, cancellationToken);
            if (matches == null)
            {
                _metrics.ChainLimitExceeded();
                _logger.LogInformation("A chained search matched more than {Limit} intermediate resources of types {ResourceTypes}.", ShardChainResolver.MaxIntermediateResults, string.Join(",", resourceTypes));
                throw new BadRequestException(string.Format(CultureInfo.InvariantCulture, Resources.ShardingChainLimitExceeded, ShardChainResolver.MaxIntermediateResults));
            }

            return matches;
        }

        /// <summary>
        /// Restricts the cross-shard chains of a conjunction to the resources its other conditions match, when those conditions
        /// route the search to few resources (outer-first evaluation). Otherwise the chains are left to be evaluated inner-first.
        /// </summary>
        /// <returns>The restricted expression, the original expression when nothing changed, or <c>null</c> when it matches nothing.</returns>
        private async Task<Expression> RestrictChainsToOuterAsync(
            SearchOptions searchOptions,
            IReadOnlyCollection<string> resourceTypes,
            Expression expression,
            ShardMapSnapshot map,
            CancellationToken cancellationToken)
        {
            if (resourceTypes == null || resourceTypes.Count == 0 || expression is not MultiaryExpression { MultiaryOperation: MultiaryOperator.And })
            {
                return expression;
            }

            var conjuncts = new List<Expression>();
            Flatten(expression, conjuncts);

            var chains = new List<ChainedExpression>();
            var outer = new List<Expression>();
            var others = new List<Expression>();
            foreach (Expression conjunct in conjuncts)
            {
                if (conjunct is ChainedExpression chain && _chains.HasCrossShardChain(chain))
                {
                    chains.Add(chain);
                }
                else if (conjunct is IncludeExpression || _chains.HasCrossShardChain(conjunct))
                {
                    others.Add(conjunct);
                }
                else
                {
                    outer.Add(conjunct);
                }
            }

            if (chains.Count == 0 || outer.Count == 0)
            {
                return expression;
            }

            // Only a routable condition with few atoms (an _id list or a few patients) keeps the outer search small.
            Expression outerExpression = outer.Count == 1 ? outer[0] : Expression.And(outer);
            ShardSearchAnalysis analysis = _routing.Analyze(Expression.And(CreateTypeCondition(resourceTypes.ToArray()), outerExpression), AllResourceTypes);
            if (!analysis.RoutableConjuncts.Any(atoms => atoms.Count <= ShardSearchRouting.MaxRoutedPatients))
            {
                return expression;
            }

            IReadOnlyList<ShardChainResolver.Match> candidates = await FindMatchesAsync(searchOptions, resourceTypes.ToArray(), outerExpression, map, cancellationToken);
            if (candidates == null)
            {
                return expression;
            }

            _metrics.ChainRestrictedToOuter();
            var restricted = new List<Expression>(outer);
            restricted.AddRange(others);
            foreach (ChainedExpression chain in chains)
            {
                ChainedExpression restrictedChain = await _chains.RestrictToOuterAsync(chain, candidates, cancellationToken);
                if (restrictedChain == null)
                {
                    return null;
                }

                restricted.Add(restrictedChain);
            }

            return Expression.And(restricted);
        }

        private static void Flatten(Expression expression, List<Expression> conjuncts)
        {
            if (expression is MultiaryExpression { MultiaryOperation: MultiaryOperator.And } and)
            {
                foreach (Expression child in and.Expressions)
                {
                    Flatten(child, conjuncts);
                }
            }
            else if (expression != null)
            {
                conjuncts.Add(expression);
            }
        }

        private SearchParameterExpression CreateTypeCondition(IReadOnlyList<string> resourceTypes)
        {
            SearchParameterInfo typeParameter = _searchParameterDefinitionManagerResolver.Invoke().GetSearchParameter(KnownResourceTypes.Resource, SearchParameterNames.ResourceType);
            return Expression.SearchParameter(
                typeParameter,
                resourceTypes.Count == 1 ? Expression.StringEquals(FieldName.TokenCode, null, resourceTypes[0], false) : Expression.In(FieldName.TokenCode, null, resourceTypes));
        }

        /// <summary>
        /// Finds the latest resources of the given types that match a condition without cross-shard chains, on every shard that
        /// can hold them.
        /// </summary>
        /// <returns>The matches, or <c>null</c> when there are more than <see cref="ShardChainResolver.MaxIntermediateResults"/>.</returns>
        private async Task<IReadOnlyList<ShardChainResolver.Match>> FindMatchesAsync(
            SearchOptions searchOptions,
            IReadOnlyList<string> resourceTypes,
            Expression condition,
            ShardMapSnapshot map,
            CancellationToken cancellationToken)
        {
            var conjuncts = new List<Expression> { CreateTypeCondition(resourceTypes) };
            Flatten(condition, conjuncts);

            SearchOptions options = searchOptions.Clone();
            options.Expression = Expression.And(conjuncts);
            options.OnlyIds = true;
            options.MaxItemCount = ShardChainResolver.MaxIntermediateResults + 1;
            options.Sort = Array.Empty<(SearchParameterInfo, SortOrder)>();
            options.ContinuationToken = null;
            options.IncludesContinuationToken = null;
            options.IncludeContinuationTokenSearch = false;
            options.CountOnly = false;
            options.IncludeTotal = TotalType.None;
            options.ResourceVersionTypes = ResourceVersionType.Latest;

            IReadOnlyList<(short ShardId, SearchResult Result)> results = await SearchRoutedShardsAsync(options, map, cancellationToken);

            var matches = new List<ShardChainResolver.Match>();
            foreach ((short shardId, SearchResult result) in results)
            {
                matches.AddRange(result.Results
                    .Where(e => e.SearchEntryMode == ValueSets.SearchEntryMode.Match)
                    .Select(e => new ShardChainResolver.Match(shardId, e.Resource.ResourceTypeName, e.Resource.ResourceId, e.Resource.ResourceSurrogateId)));
            }

            if (matches.Count > ShardChainResolver.MaxIntermediateResults || results.Any(r => r.Result.ContinuationToken != null))
            {
                return null;
            }

            return matches;
        }

        /// <summary>
        /// Runs the first page of a search on each shard its route names, without merging the pages.
        /// </summary>
        private async Task<IReadOnlyList<(short ShardId, SearchResult Result)>> SearchRoutedShardsAsync(SearchOptions options, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            ShardSearchPlan plan = await PlanAsync(options.Expression, map, cancellationToken);
            var queries = new List<ShardQuery>(plan.Shards.Count);
            foreach (short shardId in plan.Shards)
            {
                SearchOptions shardOptions = ForShard(options, plan, shardId, out bool skip);
                if (!skip)
                {
                    queries.Add(new ShardQuery(new ShardedContinuationToken.ShardToken(shardId, null), shardOptions));
                }
            }

            SearchResult[] results = await FanOutAsync(queries, (store, query, ct) => store.SearchAsync(query.Options, ct), cancellationToken);
            return queries.Select((q, i) => (q.Shard.ShardId, results[i])).ToList();
        }

        /// <summary>
        /// Gets a value indicating whether a search over several shards reads every included resource in the coordinator, with
        /// the shards searched without their own includes. The coordinator then enumerates the page's included resources once,
        /// in a fixed order, so a page holds at most <c>_includesCount</c> of them, a resource of a type copied to every shard is
        /// returned once, and <c>$includes</c> pages split them without duplicates. Under fine-grained access control the shards'
        /// own includes are kept, because their SQL authorizes them, and iterative includes need the shards' own evaluation.
        /// </summary>
        private bool IsFullIncludeMode(SearchOptions searchOptions, ShardMapSnapshot map)
            => map.ShardIds.Count >= 2
                && !searchOptions.ContainsIterativeInclude
                && GetIncludes(searchOptions.Expression).Count > 0
                && !HasFineGrainedAccessControl();

        /// <summary>
        /// Adds the included resources of the page's matches, read by the coordinator from every shard, up to <c>_includesCount</c>.
        /// </summary>
        /// <returns>The <c>$includes</c> continuation token of the page, or <c>null</c> when the page has every included resource.</returns>
        private async Task<string> ReadAllIncludesAsync(
            SearchOptions searchOptions,
            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches,
            List<SearchResultEntry> entries,
            ShardMapSnapshot map,
            IReadOnlyList<ShardedIncludesContinuationToken.MatchPage> matchPages,
            CancellationToken cancellationToken)
        {
            if (matches.Count == 0)
            {
                return null;
            }

            var seen = new HashSet<ShardResourceKey>(entries.Select(e => new ShardResourceKey(e.Resource.ResourceTypeName, e.Resource.ResourceId)));
            (List<SearchResultEntry> added, ShardedIncludesContinuationToken.CompletionCursor next) = await EnumerateCrossShardIncludesAsync(
                searchOptions, GetIncludes(searchOptions.Expression), matches, ShardedIncludesContinuationToken.CompletionCursor.Start, searchOptions.IncludeCount, map, seen, true, cancellationToken);

            entries.AddRange(added);
            _metrics.IncludesCompleted(added.Count);
            if (next == null)
            {
                return null;
            }

            _logger.LogWarning("Bundle Partial Result (TruncatedIncludeMessage) for included resources across shards.");
            if (searchOptions.IncludesOperationSupported)
            {
                AddWarning(Core.Resources.TruncatedIncludeMessageForIncludes);
                return new ShardedIncludesContinuationToken(map.MapVersion, null, matchPages, next, full: true).ToJson();
            }

            AddWarning(Core.Resources.TruncatedIncludeMessage);
            return null;
        }

        /// <summary>
        /// Adds the resources that the page's <c>_include</c> and <c>_revinclude</c> parameters name on other shards than their
        /// matches. Each shard includes only its own resources, so a reference to a resource placed elsewhere (a resource hashed
        /// by type and id, or a secondary patient's resource) is completed here.
        /// </summary>
        /// <remarks>
        /// Forward includes read the references of the page's matches on their shards and read the missing targets from their home
        /// shards. Reverse includes search the referencing type for references to the page's matches, routed like any search.
        /// Resources of types copied to every shard were already included by each shard. Iterative includes are not completed.
        /// The added resources count towards the include limit. Past it, or when a shard's own includes are continued, the page
        /// gets an <c>$includes</c> token (see <see cref="ShardedIncludesContinuationToken"/>): <c>$includes</c> reads the rest
        /// of each shard's own includes, then enumerates the included resources on other shards in a fixed order, so no included
        /// resource is lost. Under fine-grained access control nothing is added, and the bundle gets the truncated-include
        /// warning when other shards hold included resources.
        /// </remarks>
        /// <returns>The <c>$includes</c> continuation token of the page, or <c>null</c> when the page has every included resource.</returns>
        private async Task<string> CompleteIncludesAsync(
            SearchOptions searchOptions,
            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches,
            List<SearchResultEntry> entries,
            ShardMapSnapshot map,
            IReadOnlyList<ShardedContinuationToken.ShardToken> ownTokens,
            IReadOnlyList<ShardedIncludesContinuationToken.MatchPage> matchPages,
            CancellationToken cancellationToken)
        {
            string ownOnly = ownTokens.Count == 0 ? null : new ShardedContinuationToken(map.MapVersion, ownTokens).ToJson();
            List<IncludeExpression> includes = GetIncludes(searchOptions.Expression);
            if (includes.Count == 0 || matches.Count == 0 || map.ShardIds.Count < 2)
            {
                return ownOnly;
            }

            var seen = new HashSet<ShardResourceKey>(entries.Select(e => new ShardResourceKey(e.Resource.ResourceTypeName, e.Resource.ResourceId)));

            // Each shard's SQL authorizes the resources it includes against SMART compartment and granular scopes. Completed
            // resources would bypass that, so under fine-grained access control they are withheld and the bundle is marked partial.
            if (HasFineGrainedAccessControl())
            {
                bool withheld = false;
                foreach (IncludeExpression include in includes)
                {
                    withheld |= include.Reversed
                        ? (await FindRevIncludedAsync(searchOptions, include, matches, 1, map, cancellationToken)).Resources
                            .Any(r => !seen.Contains(new ShardResourceKey(r.ResourceTypeName, r.ResourceId)))
                        : (await FindIncludedKeysAsync(include, matches, seen, cancellationToken)).Length > 0;
                }

                if (withheld)
                {
                    _metrics.IncludesWithheld();
                    _logger.LogWarning("Bundle Partial Result (TruncatedIncludeMessage) for included resources on other shards.");
                    AddWarning(Core.Resources.TruncatedIncludeMessage);
                }

                return ownOnly;
            }

            if (ownTokens.Count > 0)
            {
                // The shards' own includes already filled the page; $includes reads their rest and then the other shards'.
                return new ShardedIncludesContinuationToken(map.MapVersion, ownTokens, matchPages, ShardedIncludesContinuationToken.CompletionCursor.Start).ToJson();
            }

            int capacity = searchOptions.IncludeCount - (entries.Count - matches.Count);
            (List<SearchResultEntry> added, ShardedIncludesContinuationToken.CompletionCursor next) = await EnumerateCrossShardIncludesAsync(
                searchOptions, includes, matches, ShardedIncludesContinuationToken.CompletionCursor.Start, capacity, map, seen, false, cancellationToken);

            entries.AddRange(added);
            _metrics.IncludesCompleted(added.Count);
            if (next == null)
            {
                return null;
            }

            _logger.LogWarning("Bundle Partial Result (TruncatedIncludeMessage) for included resources on other shards.");
            if (searchOptions.IncludesOperationSupported && !searchOptions.ContainsIterativeInclude)
            {
                AddWarning(Core.Resources.TruncatedIncludeMessageForIncludes);
                return new ShardedIncludesContinuationToken(map.MapVersion, null, matchPages, next).ToJson();
            }

            AddWarning(searchOptions.IncludesOperationSupported ? Core.Resources.TruncatedIncludeMessageForIterativeInclude : Core.Resources.TruncatedIncludeMessage);
            return null;
        }

        /// <summary>
        /// Enumerates the included resources of the page's matches that are on other shards than the matches that include them,
        /// from <paramref name="cursor"/>, up to <paramref name="capacity"/> resources.
        /// </summary>
        /// <remarks>
        /// The enumeration has a fixed order, so <c>$includes</c> pages can resume it: first the targets of every forward include,
        /// ordered by type and id, then each reverse include in turn. A reverse include reads its routed shards in parallel, each
        /// for the remaining capacity and one more, and takes their resources in ascending shard id, each shard in its own order;
        /// the cursor keeps each shard's position, so every referencing resource is read once. A resource a shard's own include
        /// returns (a forward target on a shard holding a match that references it, or a referencing resource on the shard of a
        /// match it references) is left out, because the shards' own includes, and their <c>$includes</c> pages, return it. In
        /// <paramref name="full"/> mode the shards searched without their own includes, so every included resource is enumerated.
        /// Wildcard reverse includes are read in one step. When the capacity is reached without the extra resources read showing
        /// that one is left, the rest is probed for one more resource, so a cursor is returned only when a resource is left.
        /// </remarks>
        /// <returns>The included resources, and the cursor to resume from, or <c>null</c> when none are left.</returns>
        private async Task<(List<SearchResultEntry> Entries, ShardedIncludesContinuationToken.CompletionCursor Next)> EnumerateCrossShardIncludesAsync(
            SearchOptions searchOptions,
            IReadOnlyList<IncludeExpression> includes,
            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches,
            ShardedIncludesContinuationToken.CompletionCursor cursor,
            int capacity,
            ShardMapSnapshot map,
            HashSet<ShardResourceKey> seen,
            bool full,
            CancellationToken cancellationToken)
        {
            (List<SearchResultEntry> entries, ShardedIncludesContinuationToken.CompletionCursor next, bool knownMore) = await EnumerateIncludesFromAsync(
                searchOptions, includes, matches, cursor, Math.Max(capacity, 0), map, seen, full, false, cancellationToken);

            if (next != null && !knownMore)
            {
                // A cursor that leads only to resources already returned would give an empty $includes page.
                (List<SearchResultEntry> probe, _, _) = await EnumerateIncludesFromAsync(
                    searchOptions, includes, matches, next, 1, map, new HashSet<ShardResourceKey>(seen), full, true, cancellationToken);
                if (probe.Count == 0)
                {
                    next = null;
                }
            }

            return (entries, next);
        }

        /// <returns>
        /// The included resources, the cursor to resume from (or <c>null</c> when none are left), and whether an included resource
        /// is known to be left past the cursor, so it needn't be probed.
        /// </returns>
        private async Task<(List<SearchResultEntry> Entries, ShardedIncludesContinuationToken.CompletionCursor Next, bool KnownMore)> EnumerateIncludesFromAsync(
            SearchOptions searchOptions,
            IReadOnlyList<IncludeExpression> includes,
            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches,
            ShardedIncludesContinuationToken.CompletionCursor cursor,
            int capacity,
            ShardMapSnapshot map,
            HashSet<ShardResourceKey> seen,
            bool full,
            bool probing,
            CancellationToken cancellationToken)
        {
            List<IncludeExpression> forward = includes.Where(i => !i.Reversed).ToList();
            List<IncludeExpression> reverse = includes.Where(i => i.Reversed).ToList();
            int offset = forward.Count > 0 ? 1 : 0;
            int parts = offset + reverse.Count;

            var entries = new List<SearchResultEntry>();
            for (int part = cursor.Include; part < parts; part++)
            {
                ShardedIncludesContinuationToken.CompletionCursor start = part == cursor.Include ? cursor : new ShardedIncludesContinuationToken.CompletionCursor(part, 0, null);
                if (capacity - entries.Count <= 0)
                {
                    return (entries, start, false);
                }

                IncludePosition? next = part < offset
                    ? await EnumerateForwardIncludesAsync(forward, matches, start.Token, capacity, map, seen, entries, full, cancellationToken)
                    : await EnumerateReverseIncludeAsync(searchOptions, reverse[part - offset], matches, start, capacity, map, seen, entries, full, probing, cancellationToken);

                if (next != null)
                {
                    return (entries, new ShardedIncludesContinuationToken.CompletionCursor(part, next.Value.Step, next.Value.Token, next.Value.Shards), next.Value.KnownMore);
                }
            }

            return (entries, null, false);
        }

        /// <summary>
        /// Adds the targets of the forward includes that are on other shards than the matches referencing them (every target in
        /// <paramref name="full"/> mode), ordered by type and id, after the key <paramref name="after"/>.
        /// </summary>
        /// <returns>The position to resume from, or <c>null</c> when every target was read.</returns>
        private async Task<IncludePosition?> EnumerateForwardIncludesAsync(
            IReadOnlyList<IncludeExpression> includes,
            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches,
            string after,
            int capacity,
            ShardMapSnapshot map,
            HashSet<ShardResourceKey> seen,
            List<SearchResultEntry> entries,
            bool full,
            CancellationToken cancellationToken)
        {
            // Every include's references are read from every source shard in one parallel round.
            List<(IncludeExpression Include, (short ShardId, string ResourceType, Uri[] ParameterUrls, long[] SurrogateIds) Source)> sources = includes
                .SelectMany(include => GetIncludeSources(include, matches).Select(source => (include, source)))
                .ToList();
            IReadOnlyList<ShardResourceKey>[] targets = await Task.WhenAll(sources.Select(s =>
                _stores.GetShard(s.Source.ShardId).GetReferenceTargetsAsync(s.Source.ResourceType, s.Source.SurrogateIds, s.Source.ParameterUrls, cancellationToken)));

            ShardResourceKey? start = ParseKey(after);
            var sourceShards = new Dictionary<ShardResourceKey, HashSet<short>>();
            for (int i = 0; i < sources.Count; i++)
            {
                IncludeExpression include = sources[i].Include;
                foreach (ShardResourceKey target in targets[i].Where(t => (include.WildCard || IsTargetType(include, t.ResourceType))
                    && IsAllowedByScope(include, t.ResourceType)
                    && (full || !_dataStore.IsCopiedToShards(t.ResourceType))
                    && (start == null || CompareKeys(t, start.Value) > 0)
                    && !seen.Contains(t)))
                {
                    if (!sourceShards.TryGetValue(target, out HashSet<short> shards))
                    {
                        sourceShards[target] = shards = new HashSet<short>();
                    }

                    shards.Add(sources[i].Source.ShardId);
                }
            }

            if (sourceShards.Count == 0)
            {
                return null;
            }

            // A target without a locator doesn't exist. A target on the shard of a match that references it is that shard's own
            // include, unless the shards searched without their own includes.
            IReadOnlyDictionary<ShardResourceKey, short> homes = await _dataStore.ResolveHomeShardsAsync(sourceShards.Keys, map, cancellationToken);
            return await ReadKeysInOrderAsync(
                homes.Where(h => full || !sourceShards[h.Key].Contains(h.Value)).Select(h => h.Key),
                after,
                capacity,
                seen,
                entries,
                cancellationToken);
        }

        /// <summary>
        /// Adds the resources of <paramref name="keys"/> after the key <paramref name="after"/>, ordered by type and id, until
        /// <paramref name="capacity"/> entries are reached. Resources can be missing or deleted, so they are skipped. Each read
        /// asks for one key more than fits, so a resource left past the capacity is usually known without another read.
        /// </summary>
        /// <returns>The position to resume from, or <c>null</c> when every key was read.</returns>
        private async Task<IncludePosition?> ReadKeysInOrderAsync(
            IEnumerable<ShardResourceKey> keys,
            string after,
            int capacity,
            HashSet<ShardResourceKey> seen,
            List<SearchResultEntry> entries,
            CancellationToken cancellationToken)
        {
            ShardResourceKey? start = ParseKey(after);
            List<ShardResourceKey> ordered = keys
                .Where(k => (start == null || CompareKeys(k, start.Value) > 0) && !seen.Contains(k))
                .Distinct()
                .OrderBy(k => k, Comparer<ShardResourceKey>.Create(CompareKeys))
                .ToList();

            int position = 0;
            bool knownMore = false;
            while (position < ordered.Count && !knownMore && entries.Count < capacity)
            {
                int count = Math.Min(capacity - entries.Count + 1, ordered.Count - position);
                List<ShardResourceKey> chunk = ordered.GetRange(position, count);
                var found = new Dictionary<ShardResourceKey, ResourceWrapper>();
                foreach (ResourceWrapper resource in await _dataStore.GetAsync(chunk.Select(k => new ResourceKey(k.ResourceType, k.ResourceId)).ToList(), cancellationToken))
                {
                    if (!resource.IsDeleted)
                    {
                        found.TryAdd(new ShardResourceKey(resource.ResourceTypeName, resource.ResourceId), resource);
                    }
                }

                foreach (ShardResourceKey key in chunk)
                {
                    if (found.TryGetValue(key, out ResourceWrapper resource) && !seen.Contains(key))
                    {
                        if (entries.Count >= capacity)
                        {
                            knownMore = true;
                            break;
                        }

                        seen.Add(key);
                        entries.Add(new SearchResultEntry(resource, ValueSets.SearchEntryMode.Include));
                    }

                    position++;
                }
            }

            if (position >= ordered.Count)
            {
                return null;
            }

            return new IncludePosition(0, position == 0 ? after : FormatKey(ordered[position - 1]), null, knownMore);
        }

        /// <summary>
        /// Adds the resources that reference the page's matches through a reverse include on other shards than those matches (every
        /// one in <paramref name="full"/> mode), reading every routed shard left in <paramref name="cursor"/> in parallel.
        /// </summary>
        /// <remarks>
        /// Each round asks every shard left for the remaining capacity and one more, filters out on each shard in the same task the
        /// resources its own include returned, then takes the resources in ascending shard id, each shard in its own order, up to
        /// the capacity. A shard whose resources were all filtered out or already returned can leave the capacity unfilled, so a
        /// round runs again only then. The cursor keeps each shard's position: the shard's continuation token once its page is
        /// taken, or the position of the last resource taken from it.
        /// </remarks>
        /// <returns>The position to resume from, or <c>null</c> when every referencing resource was read.</returns>
        private async Task<IncludePosition?> EnumerateReverseIncludeAsync(
            SearchOptions searchOptions,
            IncludeExpression include,
            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches,
            ShardedIncludesContinuationToken.CompletionCursor cursor,
            int capacity,
            ShardMapSnapshot map,
            HashSet<ShardResourceKey> seen,
            List<SearchResultEntry> entries,
            bool full,
            bool probing,
            CancellationToken cancellationToken)
        {
            if (include.WildCard)
            {
                if (full)
                {
                    return await EnumerateWildcardRevIncludeAsync(include, matches, cursor.Token, capacity, map, seen, entries, probing, cancellationToken);
                }

                if (cursor.Step == 0 && cursor.Token == null)
                {
                    // A wildcard reverse include has no stable order to resume, so it is read in one step and marked partial past the limit.
                    (IReadOnlyList<ResourceWrapper> resources, bool more) = await FindWildcardRevIncludedAsync(include, matches, capacity - entries.Count, map, full, cancellationToken);
                    foreach (ResourceWrapper resource in resources)
                    {
                        if (seen.Add(new ShardResourceKey(resource.ResourceTypeName, resource.ResourceId)))
                        {
                            entries.Add(new SearchResultEntry(resource, ValueSets.SearchEntryMode.Include));
                        }
                    }

                    if (more && !probing)
                    {
                        AddWarning(Core.Resources.TruncatedIncludeMessage);
                    }
                }

                return null;
            }

            if (include.ReferenceSearchParameter == null
                || (!full && _dataStore.IsCopiedToShards(include.SourceResourceType))
                || !IsAllowedByScope(include, include.SourceResourceType))
            {
                return null;
            }

            List<(short ShardId, ResourceWrapper Resource)> targets = matches.Where(m => IsTargetType(include, m.Resource.ResourceTypeName)).ToList();
            SearchOptions options = CreateRevIncludeOptions(searchOptions, include, targets.Select(t => t.Resource));
            if (options == null)
            {
                return null;
            }

            ShardSearchPlan plan = await PlanAsync(options.Expression, map, cancellationToken);
            IReadOnlyList<ShardedContinuationToken.ShardToken> positions = cursor.Shards != null
                ? cursor.Shards.Where(s => plan.Shards.Contains(s.ShardId)).ToList()
                : plan.Shards.Where(s => s >= cursor.Step).Select(s => new ShardedContinuationToken.ShardToken(s, s == cursor.Step ? cursor.Token : null)).ToList();

            // The shard's own include returned the resources that reference its own matches, unless the shards searched without them.
            var pending = new List<(ShardedContinuationToken.ShardToken Position, SearchOptions Options, HashSet<ShardResourceKey> LocalKeys)>();
            foreach (ShardedContinuationToken.ShardToken position in positions.OrderBy(p => p.ShardId))
            {
                SearchOptions shardOptions = full
                    ? options.Clone()
                    : CreateRevIncludeOptions(searchOptions, include, targets.Where(t => t.ShardId != position.ShardId).Select(t => t.Resource));
                if (shardOptions != null)
                {
                    HashSet<ShardResourceKey> localKeys = full
                        ? new HashSet<ShardResourceKey>()
                        : targets.Where(t => t.ShardId == position.ShardId).Select(t => new ShardResourceKey(t.Resource.ResourceTypeName, t.Resource.ResourceId)).ToHashSet();
                    pending.Add((position, shardOptions, localKeys));
                }
            }

            short typeId = _model.GetResourceTypeId(include.SourceResourceType);
            Uri[] parameterUrls = { include.ReferenceSearchParameter.Url };
            bool knownMore = false;
            while (pending.Count > 0 && !knownMore)
            {
                int remaining = capacity - entries.Count;
                if (remaining <= 0)
                {
                    break;
                }

                var queries = pending.Select(p => new ShardQuery(p.Position, p.Options)).ToList();
                (List<ResourceWrapper> Rows, HashSet<long> Own, string Next)[] pages = await FanOutAsync(
                    queries,
                    async (store, query, ct) =>
                    {
                        (_, SearchOptions shardOptions, HashSet<ShardResourceKey> localKeys) = pending.First(p => p.Position.ShardId == query.Shard.ShardId);
                        SearchOptions pageOptions = shardOptions.Clone();
                        pageOptions.MaxItemCount = remaining + 1;
                        pageOptions.ContinuationToken = query.Shard.Token;
                        SearchResult result = await store.SearchAsync(pageOptions, ct);
                        List<ResourceWrapper> rows = result.Results.Where(e => e.SearchEntryMode == ValueSets.SearchEntryMode.Match).Select(e => e.Resource).ToList();

                        var own = new HashSet<long>();
                        if (localKeys.Count > 0 && rows.Count > 0)
                        {
                            own = (await store.GetReferencesAsync(include.SourceResourceType, rows.Select(r => r.ResourceSurrogateId).ToList(), parameterUrls, ct))
                                .Where(r => localKeys.Contains(r.Target))
                                .Select(r => r.SurrogateId)
                                .ToHashSet();
                        }

                        return (rows, own, result.ContinuationToken);
                    },
                    cancellationToken);

                var next = new List<(ShardedContinuationToken.ShardToken Position, SearchOptions Options, HashSet<ShardResourceKey> LocalKeys)>();
                for (int i = 0; i < pending.Count; i++)
                {
                    (List<ResourceWrapper> rows, HashSet<long> own, string shardNext) = pages[i];
                    int examined = 0;
                    foreach (ResourceWrapper resource in rows)
                    {
                        var key = new ShardResourceKey(resource.ResourceTypeName, resource.ResourceId);
                        if (!own.Contains(resource.ResourceSurrogateId) && !seen.Contains(key))
                        {
                            if (entries.Count >= capacity)
                            {
                                knownMore = true;
                                break;
                            }

                            seen.Add(key);
                            entries.Add(new SearchResultEntry(resource, ValueSets.SearchEntryMode.Include));
                        }

                        examined++;
                    }

                    string token = examined == rows.Count
                        ? shardNext
                        : examined > 0
                            ? new SqlContinuationToken(new object[] { typeId, rows[examined - 1].ResourceSurrogateId }).ToJson()
                            : pending[i].Position.Token;
                    if (examined < rows.Count || token != null)
                    {
                        next.Add((new ShardedContinuationToken.ShardToken(pending[i].Position.ShardId, token), pending[i].Options, pending[i].LocalKeys));
                    }
                }

                pending = next;
            }

            if (pending.Count == 0)
            {
                return null;
            }

            return new IncludePosition(pending[0].Position.ShardId, pending[0].Position.Token, pending.Select(p => p.Position).ToList(), knownMore);
        }

        /// <summary>
        /// Creates the search for the resources that reference <paramref name="targets"/> through a reverse include, or <c>null</c>
        /// when there are no targets.
        /// </summary>
        private SearchOptions CreateRevIncludeOptions(SearchOptions searchOptions, IncludeExpression include, IEnumerable<ResourceWrapper> targets)
        {
            var conditions = new List<Expression>();
            foreach (IGrouping<string, ResourceWrapper> type in targets
                .GroupBy(r => r.ResourceTypeName, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                string[] ids = type.Select(r => r.ResourceId).Distinct(StringComparer.Ordinal).OrderBy(i => i, StringComparer.Ordinal).ToArray();
                conditions.Add(Expression.And(
                    Expression.StringEquals(FieldName.ReferenceResourceType, null, type.Key, false),
                    Expression.In(FieldName.ReferenceResourceId, null, ids)));
            }

            if (conditions.Count == 0)
            {
                return null;
            }

            SearchParameterInfo typeParameter = _searchParameterDefinitionManagerResolver.Invoke().GetSearchParameter(KnownResourceTypes.Resource, SearchParameterNames.ResourceType);
            SearchOptions options = searchOptions.Clone();
            options.Expression = Expression.And(
                Expression.SearchParameter(typeParameter, Expression.StringEquals(FieldName.TokenCode, null, include.SourceResourceType, false)),
                Expression.SearchParameter(include.ReferenceSearchParameter, conditions.Count == 1 ? conditions[0] : Expression.Or(conditions)));
            options.Sort = Array.Empty<(SearchParameterInfo, SortOrder)>();
            options.ContinuationToken = null;
            options.IncludesContinuationToken = null;
            options.IncludeContinuationTokenSearch = false;
            options.CountOnly = false;
            options.OnlyIds = false;
            options.IncludeTotal = TotalType.None;
            options.ResourceVersionTypes = ResourceVersionType.Latest;
            return options;
        }

        private static int CompareKeys(ShardResourceKey x, ShardResourceKey y)
        {
            int result = string.CompareOrdinal(x.ResourceType, y.ResourceType);
            return result != 0 ? result : string.CompareOrdinal(x.ResourceId, y.ResourceId);
        }

        private static string FormatKey(ShardResourceKey key) => $"{key.ResourceType}/{key.ResourceId}";

        private static ShardResourceKey? ParseKey(string token)
        {
            int slash = token?.IndexOf('/', StringComparison.Ordinal) ?? -1;
            return slash <= 0 ? null : new ShardResourceKey(token.Substring(0, slash), token.Substring(slash + 1));
        }

        /// <summary>
        /// Determines whether the request is restricted beyond resource types: by a SMART compartment, or by granular scopes.
        /// </summary>
        private bool HasFineGrainedAccessControl()
        {
            AccessControlContext context = _requestContextAccessor.RequestContext?.AccessControlContext;
            return context != null
                && (context.ApplyFineGrainedAccessControl
                    || context.ApplyFineGrainedAccessControlWithSearchParameters
                    || context.CompartmentResourceType != null);
        }

        private void AddWarning(string message)
        {
            IFhirRequestContext context = _requestContextAccessor.RequestContext;
            if (context == null || context.BundleIssues.Any(i => i.Code == OperationOutcomeConstants.IssueType.Incomplete && i.Diagnostics == message))
            {
                return;
            }

            context.BundleIssues.Add(new OperationOutcomeIssue(
                OperationOutcomeConstants.IssueSeverity.Warning,
                OperationOutcomeConstants.IssueType.Incomplete,
                message));
        }

        private static List<IncludeExpression> GetIncludes(Expression expression)
        {
            IEnumerable<Expression> conjuncts = expression is MultiaryExpression { MultiaryOperation: MultiaryOperator.And } and
                ? and.Expressions
                : new[] { expression };

            return conjuncts.OfType<IncludeExpression>().Where(i => !i.Iterate).ToList();
        }

        private static bool IsAllowedByScope(IncludeExpression include, string resourceType)
            => include.AllowedResourceTypesByScope == null
                || include.AllowedResourceTypesByScope.Contains(KnownResourceTypes.All)
                || include.AllowedResourceTypesByScope.Contains(resourceType);

        /// <summary>
        /// Gets the types an include's reference can name: its target type, or the reference parameter's target types.
        /// </summary>
        private static bool IsTargetType(IncludeExpression include, string resourceType)
        {
            if (include.TargetResourceType != null)
            {
                return string.Equals(include.TargetResourceType, resourceType, StringComparison.Ordinal);
            }

            IReadOnlyCollection<string> targets = include.ReferenceSearchParameter?.TargetResourceTypes;
            return targets == null || targets.Count == 0 || targets.Contains(resourceType);
        }

        /// <summary>
        /// Gets the targets of a forward include that the page doesn't hold yet.
        /// </summary>
        private async Task<ResourceKey[]> FindIncludedKeysAsync(
            IncludeExpression include,
            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches,
            HashSet<ShardResourceKey> seen,
            CancellationToken cancellationToken)
        {
            List<(short ShardId, string ResourceType, Uri[] ParameterUrls, long[] SurrogateIds)> sources = GetIncludeSources(include, matches);
            if (sources.Count == 0)
            {
                return Array.Empty<ResourceKey>();
            }

            IReadOnlyList<ShardResourceKey>[] targets = await Task.WhenAll(sources.Select(s =>
                _stores.GetShard(s.ShardId).GetReferenceTargetsAsync(s.ResourceType, s.SurrogateIds, s.ParameterUrls, cancellationToken)));

            return targets
                .SelectMany(t => t)
                .Distinct()
                .Where(t => !seen.Contains(t)
                    && (include.WildCard || IsTargetType(include, t.ResourceType))
                    && IsAllowedByScope(include, t.ResourceType)
                    && !_dataStore.IsCopiedToShards(t.ResourceType))
                .Select(t => new ResourceKey(t.ResourceType, t.ResourceId))
                .ToArray();
        }

        /// <summary>
        /// Gets the matches a forward include reads references from, by shard and type, with the include's reference parameters.
        /// </summary>
        private List<(short ShardId, string ResourceType, Uri[] ParameterUrls, long[] SurrogateIds)> GetIncludeSources(
            IncludeExpression include,
            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches)
        {
            // A wildcard include reads every reference parameter of each match's type; a system search's include has no source type.
            return matches
                .Where(m => include.SourceResourceType == null || include.SourceResourceType == "*" || string.Equals(m.Resource.ResourceTypeName, include.SourceResourceType, StringComparison.Ordinal))
                .GroupBy(m => (m.ShardId, m.Resource.ResourceTypeName))
                .Select(g => (g.Key.ShardId, g.Key.ResourceTypeName, GetIncludeParameterUrls(include, g.Key.ResourceTypeName), g.Select(m => m.Resource.ResourceSurrogateId).ToArray()))
                .Where(s => s.Item3.Length > 0)
                .ToList();
        }

        private Uri[] GetIncludeParameterUrls(IncludeExpression include, string resourceType)
        {
            if (!include.WildCard)
            {
                return include.ReferenceSearchParameter?.Url == null ? Array.Empty<Uri>() : new[] { include.ReferenceSearchParameter.Url };
            }

            return _searchParameterDefinitionManagerResolver.Invoke()
                .GetSearchParameters(resourceType)
                .Where(p => p.Type == ValueSets.SearchParamType.Reference && p.Url != null)
                .Select(p => p.Url)
                .ToArray();
        }

        private async Task<(IReadOnlyList<ResourceWrapper> Resources, bool More)> FindRevIncludedAsync(
            SearchOptions searchOptions,
            IncludeExpression include,
            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches,
            int limit,
            ShardMapSnapshot map,
            CancellationToken cancellationToken)
        {
            if (include.WildCard)
            {
                return await FindWildcardRevIncludedAsync(include, matches, limit, map, false, cancellationToken);
            }

            if (include.ReferenceSearchParameter == null
                || _dataStore.IsCopiedToShards(include.SourceResourceType)
                || !IsAllowedByScope(include, include.SourceResourceType))
            {
                return (Array.Empty<ResourceWrapper>(), false);
            }

            SearchOptions options = CreateRevIncludeOptions(searchOptions, include, matches.Select(m => m.Resource).Where(r => IsTargetType(include, r.ResourceTypeName)));
            if (options == null)
            {
                return (Array.Empty<ResourceWrapper>(), false);
            }

            options.MaxItemCount = limit;

            IReadOnlyList<(short ShardId, SearchResult Result)> results = await SearchRoutedShardsAsync(options, map, cancellationToken);
            List<ResourceWrapper> resources = results
                .SelectMany(r => r.Result.Results)
                .Where(e => e.SearchEntryMode == ValueSets.SearchEntryMode.Match)
                .Select(e => e.Resource)
                .ToList();

            return (resources, results.Any(r => r.Result.ContinuationToken != null));
        }

        /// <summary>
        /// Finds the resources that reference the page's matches through any reference parameter, for <c>_revinclude=*:*</c> or <c>_revinclude=Type:*</c>.
        /// </summary>
        private async Task<(IReadOnlyList<ResourceWrapper> Resources, bool More)> FindWildcardRevIncludedAsync(
            IncludeExpression include,
            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches,
            int limit,
            ShardMapSnapshot map,
            bool full,
            CancellationToken cancellationToken)
        {
            string sourceType = include.SourceResourceType == "*" ? null : include.SourceResourceType;
            if (sourceType != null && ((!full && _dataStore.IsCopiedToShards(sourceType)) || !IsAllowedByScope(include, sourceType)))
            {
                return (Array.Empty<ResourceWrapper>(), false);
            }

            if (matches.Count == 0 || limit <= 0)
            {
                return (Array.Empty<ResourceWrapper>(), false);
            }

            (IReadOnlyList<ShardResourceKey> found, bool shardLimited) = await FindWildcardRevIncludedKeysAsync(include, matches, limit, map, full, cancellationToken);
            ResourceKey[] keys = found.Select(k => new ResourceKey(k.ResourceType, k.ResourceId)).ToArray();
            if (keys.Length == 0)
            {
                return (Array.Empty<ResourceWrapper>(), false);
            }

            bool more = keys.Length > limit;
            IReadOnlyList<ResourceWrapper> resources = await _dataStore.GetAsync(keys.Take(limit).ToArray(), cancellationToken);
            return (resources.Where(r => !r.IsDeleted).ToList(), more || shardLimited);
        }

        /// <summary>
        /// Adds the resources that reference the page's matches through any reference parameter, for a wildcard reverse include
        /// whose shards searched without their own includes, ordered by type and id after the key <paramref name="after"/>.
        /// </summary>
        /// <remarks>
        /// The referencing keys are read from every shard on each call, up to <see cref="MaxWildcardRevIncludeKeys"/>, so the
        /// order is stable across <c>$includes</c> pages. Past that limit the rest is not returned and the bundle is marked partial.
        /// </remarks>
        /// <returns>The position to resume from, or <c>null</c> when every referencing resource was read.</returns>
        private async Task<IncludePosition?> EnumerateWildcardRevIncludeAsync(
            IncludeExpression include,
            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches,
            string after,
            int capacity,
            ShardMapSnapshot map,
            HashSet<ShardResourceKey> seen,
            List<SearchResultEntry> entries,
            bool probing,
            CancellationToken cancellationToken)
        {
            string sourceType = include.SourceResourceType == "*" ? null : include.SourceResourceType;
            if (matches.Count == 0 || (sourceType != null && !IsAllowedByScope(include, sourceType)))
            {
                return null;
            }

            (IReadOnlyList<ShardResourceKey> keys, bool shardLimited) = await FindWildcardRevIncludedKeysAsync(include, matches, MaxWildcardRevIncludeKeys, map, true, cancellationToken);
            bool capped = shardLimited || keys.Count > MaxWildcardRevIncludeKeys;
            IncludePosition? next = await ReadKeysInOrderAsync(
                capped ? keys.OrderBy(k => k, Comparer<ShardResourceKey>.Create(CompareKeys)).Take(MaxWildcardRevIncludeKeys) : keys,
                after,
                capacity,
                seen,
                entries,
                cancellationToken);

            if (next == null && capped && !probing)
            {
                _logger.LogWarning("Bundle Partial Result (TruncatedIncludeMessage): a wildcard reverse include across shards matched more than {Limit} resources.", MaxWildcardRevIncludeKeys);
                AddWarning(Core.Resources.TruncatedIncludeMessage);
            }

            return next;
        }

        /// <summary>
        /// Reads the keys of the resources that reference the page's matches through any reference parameter, from every shard.
        /// </summary>
        /// <returns>The distinct keys, and whether a shard returned <paramref name="limit"/> keys, so more can exist.</returns>
        private async Task<(IReadOnlyList<ShardResourceKey> Keys, bool ShardLimited)> FindWildcardRevIncludedKeysAsync(
            IncludeExpression include,
            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches,
            int limit,
            ShardMapSnapshot map,
            bool full,
            CancellationToken cancellationToken)
        {
            string sourceType = include.SourceResourceType == "*" ? null : include.SourceResourceType;

            // Each shard's own include returned the resources that reference its own matches, so each shard is only asked for
            // references to the matches on other shards. Copied types are on every shard, so they were all returned already.
            // In full mode the shards searched without their own includes, so every shard is asked for every match.
            var queries = new List<(short ShardId, string ResourceType, string[] Ids)>();
            foreach (short shardId in map.ShardIds)
            {
                queries.AddRange(matches
                    .Where(m => full || m.ShardId != shardId)
                    .Select(m => m.Resource)
                    .GroupBy(r => r.ResourceTypeName, StringComparer.Ordinal)
                    .Select(g => (shardId, g.Key, g.Select(r => r.ResourceId).Distinct(StringComparer.Ordinal).ToArray())));
            }

            IReadOnlyList<ShardResourceKey>[] found = await Task.WhenAll(queries.Select(q =>
                _stores.GetShard(q.ShardId).GetReferencingResourcesAsync(q.ResourceType, q.Ids, sourceType, limit, cancellationToken)));

            List<ShardResourceKey> keys = found
                .SelectMany(f => f)
                .Distinct()
                .Where(k => (full || !_dataStore.IsCopiedToShards(k.ResourceType)) && IsAllowedByScope(include, k.ResourceType))
                .ToList();

            return (keys, found.Any(f => f.Count >= limit));
        }

        private async Task<ShardSearchPlan> PlanAsync(Expression expression, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            ShardSearchAnalysis analysis = _routing.Analyze(expression, AllResourceTypes);

            IReadOnlyList<short> shards;
            Dictionary<short, HashSet<ShardResourceKey>> restrictions = null;
            if (analysis.Types?.Count == 0)
            {
                shards = Array.Empty<short>();
            }
            else if (analysis.Types != null && analysis.Types.All(_dataStore.IsCopiedToShards))
            {
                shards = new[] { map.ShardIds[0] };
            }
            else
            {
                HashSet<short> route = null;
                foreach (IReadOnlyList<ShardRouteAtom> atoms in analysis.RoutableConjuncts)
                {
                    (HashSet<short> conjunctShards, Dictionary<short, HashSet<ShardResourceKey>> conjunctIds) = await ResolveAtomsAsync(atoms, analysis.Types, map, cancellationToken);
                    if (route == null)
                    {
                        route = conjunctShards;
                    }
                    else
                    {
                        route.IntersectWith(conjunctShards);
                    }

                    if (conjunctIds != null)
                    {
                        restrictions ??= new Dictionary<short, HashSet<ShardResourceKey>>();
                        foreach ((short shardId, HashSet<ShardResourceKey> ids) in conjunctIds)
                        {
                            if (restrictions.TryGetValue(shardId, out HashSet<ShardResourceKey> existing))
                            {
                                existing.IntersectWith(ids);
                            }
                            else
                            {
                                restrictions[shardId] = ids;
                            }
                        }
                    }

                    if (route.Count == 0)
                    {
                        break;
                    }
                }

                if (route != null && restrictions != null)
                {
                    // A shard every pointed resource of which another conjunct excludes can't match.
                    route.RemoveWhere(s => restrictions.TryGetValue(s, out HashSet<ShardResourceKey> ids) && ids.Count == 0);
                }

                shards = route == null ? map.ShardIds : map.ShardIds.Where(route.Contains).ToList();
            }

            return new ShardSearchPlan(analysis, shards, CreateNonCopyExpression(analysis), CreateRestrictions(shards, restrictions));
        }

        /// <summary>
        /// Resolves the shards a routable conjunct can match on.
        /// </summary>
        /// <returns>
        /// The shards, and, when the conjunct names only patients, the pointed resources on each shard that isn't the home shard
        /// of any of the patients. A resource on such a shard matches the conjunct only if it's in the patient's compartment,
        /// and so has a pointer (ADR 2611 §1), so the shard can only match those resources.
        /// </returns>
        private async Task<(HashSet<short> Shards, Dictionary<short, HashSet<ShardResourceKey>> PointedIds)> ResolveAtomsAsync(IReadOnlyList<ShardRouteAtom> atoms, IReadOnlySet<string> types, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            var shards = new HashSet<short>();
            var keys = new List<ShardResourceKey>();
            var patients = new List<string>();
            bool patientsOnly = true;
            foreach (ShardRouteAtom atom in atoms)
            {
                if (atom.IsPatient)
                {
                    patients.Add(atom.PatientId);
                }
                else if (_dataStore.IsCopiedToShards(atom.Resource.ResourceType))
                {
                    shards.Add(map.ShardIds[0]);
                    patientsOnly = false;
                }
                else
                {
                    keys.Add(atom.Resource);
                    patientsOnly = false;
                }
            }

            Dictionary<short, HashSet<ShardResourceKey>> pointedIds = null;
            if (patients.Count > 0)
            {
                string pointerType = types?.Count == 1 ? types.First() : null;
                if (pointerType != null && !_model.TryGetResourceTypeId(pointerType, out _))
                {
                    // No resource has a type the database doesn't know, so no shard can match.
                    return (new HashSet<short>(), null);
                }

                var homeShards = new ConcurrentBag<short>();
                var pointers = new ConcurrentBag<(short ShardId, ShardResourceKey Resource)>();
                await Parallel.ForEachAsync(
                    patients.Distinct(StringComparer.Ordinal),
                    new ParallelOptions { MaxDegreeOfParallelism = MaxParallelPointerReads, CancellationToken = cancellationToken },
                    async (patientId, ct) =>
                    {
                        short patientShard = map.GetShardId(ShardPlacementHash.GetPatientBucket(patientId, _placement.BucketCount));
                        homeShards.Add(patientShard);
                        foreach (CompartmentPointerEntry pointer in await _stores.GetShard(patientShard).GetCompartmentPointersAsync(patientId, pointerType, ct))
                        {
                            if (types == null || types.Contains(pointer.ResourceType))
                            {
                                pointers.Add((map.GetShardId(pointer.HomeBucket), new ShardResourceKey(pointer.ResourceType, pointer.ResourceId)));
                            }
                        }
                    });

                shards.UnionWith(homeShards);
                shards.UnionWith(pointers.Select(p => p.ShardId));

                if (patientsOnly)
                {
                    var homes = new HashSet<short>(homeShards);
                    pointedIds = pointers
                        .Where(p => !homes.Contains(p.ShardId))
                        .GroupBy(p => p.ShardId)
                        .ToDictionary(g => g.Key, g => new HashSet<ShardResourceKey>(g.Select(p => p.Resource)));
                }
            }

            if (keys.Count > 0)
            {
                IReadOnlyDictionary<ShardResourceKey, short> homes = await _dataStore.ResolveHomeShardsAsync(keys, map, cancellationToken);
                shards.UnionWith(homes.Values.Where(s => s != ShardStoreProvider.CatalogShardId));
            }

            return (shards, pointedIds);
        }

        /// <summary>
        /// Creates the conditions each restricted shard of the route adds to the search: an <c>_id</c> condition on the pointed
        /// resources, so the shard seeks them instead of scanning for the patient's references, and the pointed types, to which
        /// the shard narrows a patient compartment condition, so it doesn't compile the membership condition of every type.
        /// </summary>
        private Dictionary<short, ShardRestriction> CreateRestrictions(IReadOnlyList<short> shards, Dictionary<short, HashSet<ShardResourceKey>> restrictions)
        {
            if (restrictions == null)
            {
                return null;
            }

            SearchParameterInfo idParameter = null;
            var result = new Dictionary<short, ShardRestriction>();
            foreach (short shardId in shards)
            {
                if (!restrictions.TryGetValue(shardId, out HashSet<ShardResourceKey> keys) || keys.Count == 0)
                {
                    continue;
                }

                string[] ids = keys.Select(k => k.ResourceId).Distinct(StringComparer.Ordinal).OrderBy(i => i, StringComparer.Ordinal).ToArray();
                Expression idCondition = null;
                if (ids.Length <= MaxPointerIdRestriction)
                {
                    idParameter ??= _searchParameterDefinitionManagerResolver.Invoke().GetSearchParameter(KnownResourceTypes.Resource, SearchParameterNames.Id);
                    idCondition = Expression.SearchParameter(idParameter, Expression.In(FieldName.TokenCode, null, ids));
                }

                string[] types = keys.Select(k => k.ResourceType).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToArray();
                result[shardId] = new ShardRestriction(idCondition, types);
            }

            return result.Count == 0 ? null : result;
        }

        /// <summary>
        /// Creates the expression the shards other than the first of the route run: it excludes the types copied to every shard.
        /// Returns the original expression when the search can't return those types.
        /// </summary>
        private ShardSearchExpression CreateNonCopyExpression(ShardSearchAnalysis analysis)
        {
            IReadOnlyCollection<string> types = (IReadOnlyCollection<string>)analysis.Types ?? AllResourceTypes;
            if (!types.Any(_dataStore.IsCopiedToShards))
            {
                return ShardSearchExpression.Unchanged;
            }

            string[] nonCopyTypes = types.Where(t => !_dataStore.IsCopiedToShards(t)).OrderBy(t => t, StringComparer.Ordinal).ToArray();
            if (nonCopyTypes.Length == 0)
            {
                return ShardSearchExpression.Skip;
            }

            SearchParameterInfo typeParameter = analysis.TypeConjuncts.OfType<SearchParameterExpression>().FirstOrDefault()?.Parameter
                ?? _searchParameterDefinitionManagerResolver.Invoke().GetSearchParameter(KnownResourceTypes.Resource, SearchParameterNames.ResourceType);

            var conjuncts = new List<Expression> { Expression.SearchParameter(typeParameter, Expression.In(FieldName.TokenCode, null, nonCopyTypes)) };
            conjuncts.AddRange(analysis.OtherConjuncts);
            return new ShardSearchExpression(conjuncts.Count == 1 ? conjuncts[0] : Expression.And(conjuncts));
        }

        private static List<ShardedContinuationToken.ShardToken> GetCursor(string continuationToken, ShardSearchPlan plan, ShardMapSnapshot map)
        {
            if (continuationToken == null)
            {
                return plan.Shards.Select(s => new ShardedContinuationToken.ShardToken(s, null)).ToList();
            }

            ShardedContinuationToken token = ParseToken(continuationToken, map);
            return token.Shards.Where(s => plan.Shards.Contains(s.ShardId)).ToList();
        }

        private static ShardedContinuationToken ParseToken(string continuationToken, ShardMapSnapshot map)
        {
            // A token issued under another shard map can point at shards that no longer hold the buckets it was reading.
            if (!ShardedContinuationToken.TryParse(continuationToken, out ShardedContinuationToken token) || token.MapVersion != map.MapVersion)
            {
                throw new BadRequestException(Resources.InvalidContinuationToken);
            }

            return token;
        }

        private static SearchOptions ForShard(SearchOptions searchOptions, ShardSearchPlan plan, short shardId, out bool skip)
        {
            skip = false;
            Expression expression = searchOptions.Expression;
            if (shardId != plan.Shards[0] && !plan.NonCopyExpression.IsUnchanged)
            {
                if (plan.NonCopyExpression.IsSkip)
                {
                    skip = true;
                    return null;
                }

                expression = plan.NonCopyExpression.Expression;
            }

            // Historical and deleted versions can reference a patient their resource's pointers no longer name.
            if (plan.Restrictions != null
                && searchOptions.ResourceVersionTypes == ResourceVersionType.Latest
                && plan.Restrictions.TryGetValue(shardId, out ShardRestriction restriction))
            {
                var conjuncts = new List<Expression>();
                if (expression is MultiaryExpression { MultiaryOperation: MultiaryOperator.And } and)
                {
                    conjuncts.AddRange(and.Expressions);
                }
                else if (expression != null)
                {
                    conjuncts.Add(expression);
                }

                bool changed = restriction.IdCondition != null;
                for (int i = 0; i < conjuncts.Count; i++)
                {
                    Expression narrowed = NarrowCompartment(conjuncts[i], restriction.Types);
                    changed |= !ReferenceEquals(narrowed, conjuncts[i]);
                    conjuncts[i] = narrowed;
                }

                if (restriction.IdCondition != null)
                {
                    conjuncts.Add(restriction.IdCondition);
                }

                if (changed)
                {
                    expression = conjuncts.Count == 1 ? conjuncts[0] : Expression.And(conjuncts);
                }
            }

            if (ReferenceEquals(expression, searchOptions.Expression))
            {
                return searchOptions;
            }

            SearchOptions options = searchOptions.Clone();
            options.Expression = expression;
            return options;
        }

        /// <summary>
        /// Narrows a patient compartment condition to the resource types a shard can match, so the shard's query has a
        /// membership condition only for those types.
        /// </summary>
        private static Expression NarrowCompartment(Expression conjunct, IReadOnlyCollection<string> types)
        {
            if (conjunct is not CompartmentSearchExpression compartment
                || conjunct.GetType() != typeof(CompartmentSearchExpression)
                || !string.Equals(compartment.CompartmentType, KnownResourceTypes.Patient, StringComparison.Ordinal))
            {
                return conjunct;
            }

            bool filtered = compartment.FilteredResourceTypes.Any(t => !string.Equals(t, KnownResourceTypes.DomainResource, StringComparison.Ordinal));
            string[] narrowed = filtered ? types.Where(t => compartment.FilteredResourceTypes.Contains(t, StringComparer.Ordinal)).ToArray() : types.ToArray();

            // No pointed type the compartment allows means the shard matches nothing; the unchanged condition already says so.
            if (narrowed.Length == 0 || (filtered && narrowed.Length == compartment.FilteredResourceTypes.Count))
            {
                return conjunct;
            }

            return Expression.CompartmentSearch(compartment.CompartmentType, compartment.CompartmentId, narrowed);
        }

        private async Task<SearchResult> SearchSingleShardAsync(SearchOptions searchOptions, ShardSearchPlan plan, ShardMapSnapshot map, ShardedContinuationToken.ShardToken shard, CancellationToken cancellationToken)
        {
            SearchOptions options = ForShard(searchOptions, plan, shard.ShardId, out bool skip);
            if (skip)
            {
                return await EmptyAsync(searchOptions, plan, cancellationToken);
            }

            if (options.ContinuationToken != shard.Token)
            {
                options = options.Clone();
                options.ContinuationToken = shard.Token;
            }

            SearchResult result = await _stores.GetShard(shard.ShardId).SearchAsync(options, cancellationToken);
            IEnumerable<SearchResultEntry> entries = result.Results;
            string includesContinuationToken = Wrap(map, shard.ShardId, result.IncludesContinuationToken);
            if (plan.Analysis.HasIncludes)
            {
                var completed = result.Results.ToList();
                List<(short, ResourceWrapper)> matches = completed
                    .Where(e => e.SearchEntryMode == ValueSets.SearchEntryMode.Match)
                    .Select(e => (shard.ShardId, e.Resource))
                    .ToList();
                ShardedContinuationToken.ShardToken[] ownTokens = result.IncludesContinuationToken == null
                    ? Array.Empty<ShardedContinuationToken.ShardToken>()
                    : new[] { new ShardedContinuationToken.ShardToken(shard.ShardId, result.IncludesContinuationToken) };
                ShardedIncludesContinuationToken.MatchPage[] matchPages = matches.Count == 0
                    ? Array.Empty<ShardedIncludesContinuationToken.MatchPage>()
                    : new[] { new ShardedIncludesContinuationToken.MatchPage(shard.ShardId, shard.Token, matches.Count) };
                includesContinuationToken = await CompleteIncludesAsync(searchOptions, matches, completed, map, ownTokens, matchPages, cancellationToken);
                entries = completed;
            }

            var searchResult = new SearchResult(
                entries,
                Wrap(map, shard.ShardId, result.ContinuationToken),
                result.SortOrder,
                result.UnsupportedSearchParameters,
                result.SearchIssues,
                includesContinuationToken);
            searchResult.TotalCount = result.TotalCount;
            return searchResult;
        }

        private async Task<SearchResult> SearchShardsAsync(
            SearchOptions searchOptions,
            ShardSearchPlan plan,
            ShardMapSnapshot map,
            List<ShardedContinuationToken.ShardToken> cursor,
            CancellationToken cancellationToken)
        {
            MergeOrder order = GetMergeOrder(searchOptions, cursor.Count, out SortOrder direction);
            bool fullIncludes = IsFullIncludeMode(searchOptions, map);

            var queries = new List<ShardQuery>();
            foreach (ShardedContinuationToken.ShardToken shard in cursor)
            {
                SearchOptions options = ForShard(searchOptions, plan, shard.ShardId, out bool skip);
                if (skip)
                {
                    continue;
                }

                options = order == MergeOrder.CustomSort
                    ? new SqlSearchOptions(options) { SortValueCollector = new SortValueCollector() }
                    : options.Clone();
                options.ContinuationToken = shard.Token;
                options.IncludeTotal = TotalType.None;
                if (fullIncludes)
                {
                    // The coordinator reads every included resource itself, so each page holds at most _includesCount of them.
                    options.Expression = WithoutIncludes(options.Expression);
                }

                queries.Add(new ShardQuery(shard, options));
            }

            if (queries.Count == 0)
            {
                return await EmptyAsync(searchOptions, plan, cancellationToken);
            }

            SearchResult[] results = await FanOutAsync(queries, (store, query, ct) => store.SearchAsync(query.Options, ct), cancellationToken);

            var shardMatches = new List<ShardEntry>[queries.Count];
            for (int i = 0; i < queries.Count; i++)
            {
                SortValueCollector sortValues = (queries[i].Options as SqlSearchOptions)?.SortValueCollector;
                shardMatches[i] = results[i].Results
                    .Where(e => e.SearchEntryMode == ValueSets.SearchEntryMode.Match)
                    .Select((e, j) => CreateEntry(queries[i].Shard.ShardId, i, j, e, sortValues))
                    .ToList();
            }

            IReadOnlyDictionary<string, int> stringRanks = order == MergeOrder.CustomSort ? await RankStringSortValuesAsync(queries, shardMatches, cancellationToken) : null;
            List<ShardEntry> page = MergePage(shardMatches, results, new ShardEntryComparer(order, direction, stringRanks), searchOptions.MaxItemCount);

            int[] consumed = new int[queries.Count];
            int[] lastConsumed = Enumerable.Repeat(-1, queries.Count).ToArray();
            foreach (ShardEntry entry in page)
            {
                consumed[entry.QueryIndex]++;
                lastConsumed[entry.QueryIndex] = Math.Max(lastConsumed[entry.QueryIndex], entry.Position);
            }

            var next = new List<ShardedContinuationToken.ShardToken>();
            for (int i = 0; i < queries.Count; i++)
            {
                int returned = results[i].Results.Count(e => e.SearchEntryMode == ValueSets.SearchEntryMode.Match);
                string shardToken = results[i].ContinuationToken;
                if (returned == 0 || consumed[i] == returned)
                {
                    if (shardToken != null)
                    {
                        next.Add(new ShardedContinuationToken.ShardToken(queries[i].Shard.ShardId, shardToken));
                    }
                }
                else if (consumed[i] == 0)
                {
                    next.Add(queries[i].Shard);
                }
                else
                {
                    ShardEntry last = page.Last(e => e.QueryIndex == i);
                    next.Add(new ShardedContinuationToken.ShardToken(queries[i].Shard.ShardId, CreateShardToken(order, last)));
                }
            }

            var entries = new List<SearchResultEntry>(page.Select(e => e.Entry));
            string includesContinuationToken = null;
            if (plan.Analysis.HasIncludes)
            {
                List<ShardedIncludesContinuationToken.MatchPage> matchPages = Enumerable.Range(0, queries.Count)
                    .Where(i => consumed[i] > 0)
                    .Select(i => new ShardedIncludesContinuationToken.MatchPage(queries[i].Shard.ShardId, queries[i].Shard.Token, consumed[i]))
                    .ToList();
                IReadOnlyList<(short ShardId, ResourceWrapper Resource)> pageMatches = page.Select(e => (e.ShardId, e.Entry.Resource)).ToList();

                if (fullIncludes)
                {
                    includesContinuationToken = await ReadAllIncludesAsync(searchOptions, pageMatches, entries, map, matchPages, cancellationToken);
                }
                else
                {
                    (IReadOnlyList<SearchResultEntry> includes, List<ShardedContinuationToken.ShardToken> ownTokens) = await GetIncludesAsync(queries, results, consumed, entries, cancellationToken);
                    entries.AddRange(includes);
                    includesContinuationToken = await CompleteIncludesAsync(searchOptions, pageMatches, entries, map, ownTokens, matchPages, cancellationToken);
                }
            }

            string continuationToken = next.Count == 0 ? null : new ShardedContinuationToken(map.MapVersion, next).ToJson();
            var searchResult = new SearchResult(
                entries,
                continuationToken,
                results.Select(r => r.SortOrder).FirstOrDefault(s => s != null),
                searchOptions.UnsupportedSearchParams,
                MergeIssues(results),
                includesContinuationToken);

            if (searchOptions.IncludeTotal == TotalType.Accurate)
            {
                searchResult.TotalCount = searchOptions.ContinuationToken == null && continuationToken == null
                    ? page.Count
                    : await CountAsync(searchOptions, plan, plan.Shards, cancellationToken);
            }

            return searchResult;
        }

        /// <summary>
        /// Gets the included resources of the matches on the page. A shard whose page was partly consumed is queried again
        /// for exactly the consumed matches, so the page doesn't include resources of matches on later pages.
        /// </summary>
        private async Task<(IReadOnlyList<SearchResultEntry> Includes, List<ShardedContinuationToken.ShardToken> IncludesTokens)> GetIncludesAsync(
            IReadOnlyList<ShardQuery> queries,
            SearchResult[] results,
            int[] consumed,
            IReadOnlyList<SearchResultEntry> matches,
            CancellationToken cancellationToken)
        {
            var includeResults = new SearchResult[queries.Count];
            var requery = new List<(int Index, ShardQuery Query)>();
            for (int i = 0; i < queries.Count; i++)
            {
                int returned = results[i].Results.Count(e => e.SearchEntryMode == ValueSets.SearchEntryMode.Match);
                if (consumed[i] == 0)
                {
                    continue;
                }

                if (consumed[i] == returned)
                {
                    includeResults[i] = results[i];
                }
                else
                {
                    SearchOptions options = queries[i].Options.Clone();
                    options.MaxItemCount = consumed[i];
                    requery.Add((i, new ShardQuery(queries[i].Shard, options)));
                }
            }

            if (requery.Count > 0)
            {
                SearchResult[] requeried = await FanOutAsync(requery.Select(r => r.Query).ToList(), (store, query, ct) => store.SearchAsync(query.Options, ct), cancellationToken);
                for (int i = 0; i < requery.Count; i++)
                {
                    includeResults[requery[i].Index] = requeried[i];
                }
            }

            var seen = new HashSet<ShardResourceKey>(matches.Select(m => new ShardResourceKey(m.Resource.ResourceTypeName, m.Resource.ResourceId)));
            var includes = new List<SearchResultEntry>();
            var includesTokens = new List<ShardedContinuationToken.ShardToken>();
            for (int i = 0; i < queries.Count; i++)
            {
                if (includeResults[i] == null)
                {
                    continue;
                }

                foreach (SearchResultEntry entry in includeResults[i].Results.Where(e => e.SearchEntryMode != ValueSets.SearchEntryMode.Match))
                {
                    if (seen.Add(new ShardResourceKey(entry.Resource.ResourceTypeName, entry.Resource.ResourceId)))
                    {
                        includes.Add(entry);
                    }
                }

                if (includeResults[i].IncludesContinuationToken != null)
                {
                    includesTokens.Add(new ShardedContinuationToken.ShardToken(queries[i].Shard.ShardId, includeResults[i].IncludesContinuationToken));
                }
            }

            return (includes, includesTokens);
        }

        /// <summary>
        /// Runs an <c>$includes</c> request: reads the remaining included resources of each shard's own includes in turn, then
        /// the included resources on other shards than the matches of the page that include them.
        /// </summary>
        private async Task<SearchResult> SearchIncludesAsync(SearchOptions searchOptions, ShardSearchPlan plan, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            // A token issued under another shard map can point at shards that no longer hold the buckets it was reading.
            if (!ShardedIncludesContinuationToken.TryParse(searchOptions.IncludesContinuationToken, out ShardedIncludesContinuationToken token) || token.MapVersion != map.MapVersion)
            {
                throw new BadRequestException(Resources.InvalidContinuationToken);
            }

            if (searchOptions.CountOnly && IsFullIncludeMode(searchOptions, map))
            {
                return await CountAllIncludesAsync(searchOptions, plan, map, cancellationToken);
            }

            if (token.Full)
            {
                return await ReadIncludesPageAsync(searchOptions, plan, map, token, cancellationToken);
            }

            var shardQueries = new List<ShardQuery>();
            foreach (ShardedContinuationToken.ShardToken shard in token.Shards)
            {
                SearchOptions options = ForShard(searchOptions, plan, shard.ShardId, out bool skip);
                if (!skip)
                {
                    options = options.Clone();
                    options.ContinuationToken = null;
                    options.IncludesContinuationToken = shard.Token;
                    shardQueries.Add(new ShardQuery(shard, options));
                }
            }

            if (searchOptions.CountOnly)
            {
                SearchResult[] counts = await FanOutAsync(shardQueries, (store, query, ct) => store.SearchAsync(query.Options, ct), cancellationToken);
                return new SearchResult(counts.Sum(c => c.TotalCount ?? 0), searchOptions.UnsupportedSearchParams);
            }

            var entries = new List<SearchResultEntry>();
            var next = new List<ShardedContinuationToken.ShardToken>();
            var issues = new List<OperationOutcomeIssue>();
            int remaining = searchOptions.IncludeCount;
            for (int i = 0; i < shardQueries.Count; i++)
            {
                if (remaining <= 0)
                {
                    next.AddRange(shardQueries.Skip(i).Select(q => q.Shard));
                    break;
                }

                ShardQuery query = shardQueries[i];
                query.Options.IncludeCount = remaining;
                SearchResult result = await _stores.GetShard(query.Shard.ShardId).SearchAsync(query.Options, cancellationToken);
                entries.AddRange(result.Results);
                if (result.SearchIssues != null)
                {
                    issues.AddRange(result.SearchIssues);
                }

                remaining -= result.Results.Count();
                if (result.IncludesContinuationToken != null)
                {
                    next.Add(new ShardedContinuationToken.ShardToken(query.Shard.ShardId, result.IncludesContinuationToken));
                    next.AddRange(shardQueries.Skip(i + 1).Select(q => q.Shard));
                    break;
                }
            }

            ShardedIncludesContinuationToken.CompletionCursor completion = token.Completion;
            if (next.Count == 0 && completion != null)
            {
                if (HasFineGrainedAccessControl())
                {
                    // The token was issued without fine-grained access control; completed resources would bypass it now.
                    _metrics.IncludesWithheld();
                    AddWarning(Core.Resources.TruncatedIncludeMessage);
                    completion = null;
                }
                else
                {
                    IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches = await GetPageMatchesAsync(searchOptions, plan, token.Matches, cancellationToken);
                    List<IncludeExpression> includes = GetIncludes(searchOptions.Expression);
                    var seen = new HashSet<ShardResourceKey>(entries.Select(e => new ShardResourceKey(e.Resource.ResourceTypeName, e.Resource.ResourceId)));
                    (List<SearchResultEntry> added, completion) = await EnumerateCrossShardIncludesAsync(searchOptions, includes, matches, completion, remaining, map, seen, false, cancellationToken);
                    entries.AddRange(added);
                    _metrics.IncludesCompleted(added.Count);
                }
            }

            string includesContinuationToken = next.Count == 0 && completion == null
                ? null
                : new ShardedIncludesContinuationToken(map.MapVersion, next, token.Matches, completion).ToJson();

            return new SearchResult(
                entries,
                null,
                searchOptions.Sort,
                searchOptions.UnsupportedSearchParams,
                issues,
                includesContinuationToken);
        }

        /// <summary>
        /// Runs an <c>$includes</c> request for a token of a page whose included resources the coordinator reads from every shard.
        /// </summary>
        private async Task<SearchResult> ReadIncludesPageAsync(
            SearchOptions searchOptions,
            ShardSearchPlan plan,
            ShardMapSnapshot map,
            ShardedIncludesContinuationToken token,
            CancellationToken cancellationToken)
        {
            if (HasFineGrainedAccessControl())
            {
                // The token was issued without fine-grained access control; resources read by the coordinator would bypass it now.
                _metrics.IncludesWithheld();
                AddWarning(Core.Resources.TruncatedIncludeMessage);
                return new SearchResult(Array.Empty<SearchResultEntry>(), null, searchOptions.Sort, searchOptions.UnsupportedSearchParams);
            }

            IReadOnlyList<(short ShardId, ResourceWrapper Resource)> matches = await GetPageMatchesAsync(searchOptions, plan, token.Matches, cancellationToken);
            var seen = new HashSet<ShardResourceKey>(matches.Select(m => new ShardResourceKey(m.Resource.ResourceTypeName, m.Resource.ResourceId)));
            (List<SearchResultEntry> entries, ShardedIncludesContinuationToken.CompletionCursor next) = await EnumerateCrossShardIncludesAsync(
                searchOptions, GetIncludes(searchOptions.Expression), matches, token.Completion, searchOptions.IncludeCount, map, seen, true, cancellationToken);
            _metrics.IncludesCompleted(entries.Count);

            string includesContinuationToken = next == null
                ? null
                : new ShardedIncludesContinuationToken(map.MapVersion, null, token.Matches, next, full: true).ToJson();

            return new SearchResult(entries, null, searchOptions.Sort, searchOptions.UnsupportedSearchParams, null, includesContinuationToken);
        }

        /// <summary>
        /// Counts the distinct included resources of the whole search, other than its matches, for <c>$includes</c> with
        /// <c>_summary=count</c>. The count doesn't depend on the page the token was issued for, like a single database's.
        /// </summary>
        private async Task<SearchResult> CountAllIncludesAsync(SearchOptions searchOptions, ShardSearchPlan plan, ShardMapSnapshot map, CancellationToken cancellationToken)
        {
            var matches = new List<(short ShardId, ResourceWrapper Resource)>();
            foreach (short shardId in plan.Shards)
            {
                SearchOptions options = ForShard(searchOptions, plan, shardId, out bool skip);
                if (skip)
                {
                    continue;
                }

                options = options.Clone();
                options.Expression = WithoutIncludes(options.Expression);
                options.ContinuationToken = null;
                options.IncludesContinuationToken = null;
                options.CountOnly = false;
                options.IncludeTotal = TotalType.None;
                options.MaxItemCount = IncludesCountBatchSize;

                IShardStore store = _stores.GetShard(shardId);
                do
                {
                    SearchResult result = await store.SearchAsync(options, cancellationToken);
                    matches.AddRange(result.Results
                        .Where(e => e.SearchEntryMode == ValueSets.SearchEntryMode.Match)
                        .Select(e => (shardId, e.Resource)));
                    if (matches.Count > MaxIncludesCountMatches)
                    {
                        throw new BadRequestException(string.Format(CultureInfo.InvariantCulture, Resources.ShardingIncludesCountTooManyMatches, MaxIncludesCountMatches));
                    }

                    options.ContinuationToken = result.ContinuationToken;
                }
                while (options.ContinuationToken != null);
            }

            var matchKeys = new HashSet<ShardResourceKey>(matches.Select(m => new ShardResourceKey(m.Resource.ResourceTypeName, m.Resource.ResourceId)));
            var included = new HashSet<ShardResourceKey>();
            List<IncludeExpression> includes = GetIncludes(searchOptions.Expression);
            for (int start = 0; start < matches.Count; start += IncludesCountBatchSize)
            {
                List<(short ShardId, ResourceWrapper Resource)> batch = matches.GetRange(start, Math.Min(IncludesCountBatchSize, matches.Count - start));
                var seen = new HashSet<ShardResourceKey>(matchKeys);
                ShardedIncludesContinuationToken.CompletionCursor cursor = ShardedIncludesContinuationToken.CompletionCursor.Start;
                do
                {
                    List<SearchResultEntry> added;
                    (added, cursor, _) = await EnumerateIncludesFromAsync(searchOptions, includes, batch, cursor, IncludesCountBatchSize, map, seen, true, true, cancellationToken);
                    included.UnionWith(added.Select(e => new ShardResourceKey(e.Resource.ResourceTypeName, e.Resource.ResourceId)));
                }
                while (cursor != null);
            }

            return new SearchResult(included.Count, searchOptions.UnsupportedSearchParams);
        }

        /// <summary>
        /// Reads the matches of a page again from each shard's continuation token and match count, without their includes.
        /// </summary>
        private async Task<IReadOnlyList<(short ShardId, ResourceWrapper Resource)>> GetPageMatchesAsync(
            SearchOptions searchOptions,
            ShardSearchPlan plan,
            IReadOnlyList<ShardedIncludesContinuationToken.MatchPage> pages,
            CancellationToken cancellationToken)
        {
            var queries = new List<(ShardQuery Query, int Count)>();
            foreach (ShardedIncludesContinuationToken.MatchPage page in pages)
            {
                SearchOptions options = ForShard(searchOptions, plan, page.ShardId, out bool skip);
                if (skip)
                {
                    continue;
                }

                options = options.Clone();
                options.Expression = WithoutIncludes(options.Expression);
                options.ContinuationToken = page.Token;
                options.IncludesContinuationToken = null;
                options.MaxItemCount = page.Count;
                options.IncludeTotal = TotalType.None;
                options.CountOnly = false;
                queries.Add((new ShardQuery(new ShardedContinuationToken.ShardToken(page.ShardId, page.Token), options), page.Count));
            }

            SearchResult[] results = await FanOutAsync(queries.Select(q => q.Query).ToList(), (store, query, ct) => store.SearchAsync(query.Options, ct), cancellationToken);
            var matches = new List<(short ShardId, ResourceWrapper Resource)>();
            for (int i = 0; i < queries.Count; i++)
            {
                matches.AddRange(results[i].Results
                    .Where(e => e.SearchEntryMode == ValueSets.SearchEntryMode.Match)
                    .Take(queries[i].Count)
                    .Select(e => (queries[i].Query.Shard.ShardId, e.Resource)));
            }

            return matches;
        }

        private static Expression WithoutIncludes(Expression expression)
        {
            if (expression is IncludeExpression)
            {
                return null;
            }

            if (expression is not MultiaryExpression { MultiaryOperation: MultiaryOperator.And } and)
            {
                return expression;
            }

            List<Expression> rest = and.Expressions.Where(e => e is not IncludeExpression).ToList();
            return rest.Count switch
            {
                0 => null,
                1 => rest[0],
                _ => rest.Count == and.Expressions.Count ? expression : Expression.And(rest),
            };
        }

        private async Task<int> CountAsync(SearchOptions searchOptions, ShardSearchPlan plan, IReadOnlyList<short> shards, CancellationToken cancellationToken)
        {
            var queries = new List<ShardQuery>();
            foreach (short shardId in shards)
            {
                SearchOptions options = ForShard(searchOptions, plan, shardId, out bool skip);
                if (!skip)
                {
                    options = options.Clone();
                    options.CountOnly = true;
                    options.ContinuationToken = null;
                    options.IncludeTotal = TotalType.None;
                    queries.Add(new ShardQuery(new ShardedContinuationToken.ShardToken(shardId, null), options));
                }
            }

            SearchResult[] results = await FanOutAsync(queries, (store, query, ct) => store.SearchAsync(query.Options, ct), cancellationToken);
            return results.Sum(r => r.TotalCount ?? 0);
        }

        private async Task<SearchResult> EmptyAsync(SearchOptions searchOptions, ShardSearchPlan plan, CancellationToken cancellationToken)
        {
            var result = SearchResult.Empty(searchOptions.UnsupportedSearchParams);
            if (searchOptions.IncludeTotal == TotalType.Accurate)
            {
                result.TotalCount = searchOptions.ContinuationToken == null ? 0 : await CountAsync(searchOptions, plan, plan.Shards, cancellationToken);
            }

            return result;
        }

        /// <summary>
        /// Runs a query on several shards in parallel. Each shard query gets its own request context for bundle issues, which are
        /// merged into the request afterwards.
        /// </summary>
        private async Task<T[]> FanOutAsync<T>(IReadOnlyList<ShardQuery> queries, Func<IShardStore, ShardQuery, CancellationToken, Task<T>> query, CancellationToken cancellationToken)
        {
            IFhirRequestContext parent = _requestContextAccessor.RequestContext;
            if (queries.Count == 1 || parent == null)
            {
                return await Task.WhenAll(queries.Select(q => query(_stores.GetShard(q.Shard.ShardId), q, cancellationToken)));
            }

            var contexts = queries.Select(_ => new ShardFanOutRequestContext(parent)).ToArray();
            try
            {
                return await Task.WhenAll(queries.Select((q, i) => RunWithContextAsync(contexts[i], () => query(_stores.GetShard(q.Shard.ShardId), q, cancellationToken))));
            }
            finally
            {
                ShardFanOutRequestContext.MergeBundleIssues(parent, contexts);
            }
        }

        private async Task<T> RunWithContextAsync<T>(ShardFanOutRequestContext context, Func<Task<T>> action)
        {
            // The request context lives in an AsyncLocal, so this change stays in this shard query's flow.
            _requestContextAccessor.RequestContext = context;
            return await action();
        }

        private static List<OperationOutcomeIssue> MergeIssues(IEnumerable<SearchResult> results)
        {
            var seen = new HashSet<(string, string, string)>();
            var issues = new List<OperationOutcomeIssue>();
            foreach (OperationOutcomeIssue issue in results.Where(r => r.SearchIssues != null).SelectMany(r => r.SearchIssues))
            {
                if (seen.Add((issue.Severity, issue.Code, issue.Diagnostics)))
                {
                    issues.Add(issue);
                }
            }

            return issues;
        }

        private MergeOrder GetMergeOrder(SearchOptions searchOptions, int shardCount, out SortOrder direction)
        {
            IReadOnlyList<(SearchParameterInfo searchParameterInfo, SortOrder sortOrder)> sort = searchOptions.Sort ?? Array.Empty<(SearchParameterInfo, SortOrder)>();
            direction = sort.Count > 0 ? sort[0].sortOrder : SortOrder.Ascending;

            if (!SqlServerSearchService.ContainsVectorSearch(searchOptions.Expression))
            {
                if (sort.Count == 0)
                {
                    return MergeOrder.TypeThenSurrogateId;
                }

                bool isHistory = searchOptions.ResourceVersionTypes.HasFlag(ResourceVersionType.History);
                if (sort.Count == 1 && sort[0].searchParameterInfo.Name == SearchParameterNames.LastUpdated)
                {
                    return MergeOrder.SurrogateId;
                }

                if (!isHistory && sort[0].searchParameterInfo.Name == SearchParameterNames.ResourceType
                    && (sort.Count == 1 || (sort.Count == 2 && sort[1].searchParameterInfo.Name == SearchParameterNames.LastUpdated && sort[1].sortOrder == sort[0].sortOrder)))
                {
                    return MergeOrder.TypeThenSurrogateId;
                }

                if (!isHistory
                    && sort[0].searchParameterInfo.Type is ValueSets.SearchParamType.Date or ValueSets.SearchParamType.String
                    && sort[0].searchParameterInfo.Name is not (SearchParameterNames.ResourceType or SearchParameterNames.LastUpdated or SearchParameterNames.Score)
                    && (sort.Count == 1 || (sort.Count == 2 && sort[1].searchParameterInfo.Name == SearchParameterNames.LastUpdated)))
                {
                    return MergeOrder.CustomSort;
                }
            }

            _logger.LogInformation("A search with a relevance, vector or multi-parameter sort matched {ShardCount} shards.", shardCount);
            throw new SearchOperationNotSupportedException(Resources.ShardingSortNotSupported);
        }

        /// <summary>
        /// Selects the next page from the matches each shard returned, each in the shard's own order: repeatedly takes the
        /// smallest head. It stops when the page is full, or when a shard with more results has no buffered match left,
        /// because that shard's next match could sort first. Each shard's matches are consumed as a prefix, so a shard
        /// resumes exactly after its last consumed match even if the comparer and a database collation disagree slightly.
        /// </summary>
        private static List<ShardEntry> MergePage(List<ShardEntry>[] shardMatches, SearchResult[] results, ShardEntryComparer comparer, int pageSize)
        {
            int[] heads = new int[shardMatches.Length];
            var page = new List<ShardEntry>();
            while (page.Count < pageSize)
            {
                int best = -1;
                bool blocked = false;
                for (int i = 0; i < shardMatches.Length; i++)
                {
                    if (heads[i] < shardMatches[i].Count)
                    {
                        if (best < 0 || comparer.Compare(shardMatches[i][heads[i]], shardMatches[best][heads[best]]) < 0)
                        {
                            best = i;
                        }
                    }
                    else if (shardMatches[i].Count > 0 && results[i].ContinuationToken != null)
                    {
                        blocked = true;
                    }
                }

                if (blocked || best < 0)
                {
                    break;
                }

                page.Add(shardMatches[best][heads[best]++]);
            }

            return page;
        }

        /// <summary>
        /// Ranks the string sort values of the shards' matches by the column's SQL collation, so the merge orders them as each shard does.
        /// The collation's word sort, which gives apostrophes and hyphens minimal weight, has no exact .NET equivalent.
        /// </summary>
        /// <returns>The rank of each distinct value, or <c>null</c> when no two queries hold string values.</returns>
        private async Task<IReadOnlyDictionary<string, int>> RankStringSortValuesAsync(IReadOnlyList<ShardQuery> queries, List<ShardEntry>[] shardMatches, CancellationToken cancellationToken)
        {
            // The merge only compares the heads of different queries, so the ranks matter only when two of them hold strings.
            if (shardMatches.Count(m => m.Exists(e => e.SortValue is string)) < 2)
            {
                return null;
            }

            List<string> values = shardMatches.SelectMany(m => m).Select(e => e.SortValue).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            IReadOnlyList<int> ranks = await _stores.GetShard(queries[0].Shard.ShardId).RankStringsAsync(values, cancellationToken);
            var result = new Dictionary<string, int>(values.Count, StringComparer.Ordinal);
            for (int i = 0; i < values.Count; i++)
            {
                result[values[i]] = ranks[i];
            }

            return result;
        }

        private ShardEntry CreateEntry(short shardId, int queryIndex, int position, SearchResultEntry entry, SortValueCollector sortValues)
        {
            short typeId = _model.GetResourceTypeId(entry.Resource.ResourceTypeName);
            object sortValue = null;
            bool hasSortValue = sortValues != null
                && sortValues.TryGetValue(typeId, entry.Resource.ResourceSurrogateId, out sortValue)
                && sortValue != null
                && sortValue is not DBNull;
            return new(shardId, queryIndex, position, typeId, entry.Resource.ResourceSurrogateId, hasSortValue, hasSortValue ? sortValue : null, entry);
        }

        /// <summary>
        /// Creates the continuation token a shard returns after <paramref name="last"/>, in the shape the shard's search creates.
        /// A custom sort's token holds the sort value, or null when the match was read in the phase for resources missing it.
        /// </summary>
        private static string CreateShardToken(MergeOrder order, ShardEntry last)
        {
            object[] values = order switch
            {
                MergeOrder.TypeThenSurrogateId => new object[] { last.ResourceTypeId, last.SurrogateId },
                MergeOrder.CustomSort => new object[] { last.HasSortValue ? FormatSortValue(last.SortValue) : null, last.SurrogateId },
                _ => new object[] { last.SurrogateId },
            };
            return new SqlContinuationToken(values).ToJson();
        }

        private static string FormatSortValue(object value)
            => value is DateTime dateTime ? dateTime.ToString("o", CultureInfo.InvariantCulture) : Convert.ToString(value, CultureInfo.InvariantCulture);

        private static string Wrap(ShardMapSnapshot map, short shardId, string token)
            => token == null ? null : new ShardedContinuationToken(map.MapVersion, new[] { new ShardedContinuationToken.ShardToken(shardId, token) }).ToJson();

        private readonly record struct ShardQuery(ShardedContinuationToken.ShardToken Shard, SearchOptions Options);

        /// <summary>
        /// A position within one part of the include enumeration: the step and its token, each shard's position when the part reads
        /// its shards in parallel, and whether a resource is known to be left past the position.
        /// </summary>
        private readonly record struct IncludePosition(int Step, string Token, IReadOnlyList<ShardedContinuationToken.ShardToken> Shards, bool KnownMore);

        private readonly record struct ShardEntry(short ShardId, int QueryIndex, int Position, short ResourceTypeId, long SurrogateId, bool HasSortValue, object SortValue, SearchResultEntry Entry);

        private sealed class ShardEntryComparer : IComparer<ShardEntry>
        {
            // Approximates the case- and accent-insensitive collation of the string search parameter table. Used only for strings
            // without a SQL rank, which the merge never compares across shards.
            private const CompareOptions StringSortOptions = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth;

            private readonly MergeOrder _order;
            private readonly int _sign;
            private readonly IReadOnlyDictionary<string, int> _stringRanks;

            public ShardEntryComparer(MergeOrder order, SortOrder direction, IReadOnlyDictionary<string, int> stringRanks = null)
            {
                _order = order;
                _sign = direction == SortOrder.Descending ? -1 : 1;
                _stringRanks = stringRanks;
            }

            public int Compare(ShardEntry x, ShardEntry y)
            {
                int result = 0;
                if (_order == MergeOrder.CustomSort)
                {
                    // Like a single database: ascending returns the resources missing the value first, descending last,
                    // and ties on the value are broken by type and surrogate id ascending.
                    result = _sign * x.HasSortValue.CompareTo(y.HasSortValue);
                    if (result == 0 && x.HasSortValue)
                    {
                        result = _sign * CompareSortValues(x.SortValue, y.SortValue);
                    }

                    if (result == 0)
                    {
                        result = x.ResourceTypeId.CompareTo(y.ResourceTypeId);
                    }

                    if (result == 0)
                    {
                        result = x.SurrogateId.CompareTo(y.SurrogateId);
                    }

                    return result != 0 ? result : x.ShardId.CompareTo(y.ShardId);
                }

                if (_order == MergeOrder.TypeThenSurrogateId)
                {
                    result = _sign * x.ResourceTypeId.CompareTo(y.ResourceTypeId);
                }

                if (result == 0)
                {
                    result = _sign * x.SurrogateId.CompareTo(y.SurrogateId);
                }

                return result != 0 ? result : x.ShardId.CompareTo(y.ShardId);
            }

            private int CompareSortValues(object x, object y)
            {
                return (x, y) switch
                {
                    (DateTime a, DateTime b) => a.CompareTo(b),
                    (string a, string b) when _stringRanks != null && _stringRanks.TryGetValue(a, out int rankA) && _stringRanks.TryGetValue(b, out int rankB) => rankA.CompareTo(rankB),
                    (string a, string b) => CultureInfo.InvariantCulture.CompareInfo.Compare(a, b, StringSortOptions),
                    _ => string.CompareOrdinal(FormatSortValue(x), FormatSortValue(y)),
                };
            }
        }

        private sealed class ShardSearchPlan
        {
            public ShardSearchPlan(ShardSearchAnalysis analysis, IReadOnlyList<short> shards, ShardSearchExpression nonCopyExpression, IReadOnlyDictionary<short, ShardRestriction> restrictions)
            {
                Analysis = analysis;
                Shards = shards;
                NonCopyExpression = nonCopyExpression;
                Restrictions = restrictions;
            }

            public ShardSearchAnalysis Analysis { get; }

            /// <summary>
            /// Gets the shards the search must query, in shard map order. The first one reads the types copied to every shard.
            /// </summary>
            public IReadOnlyList<short> Shards { get; }

            public ShardSearchExpression NonCopyExpression { get; }

            /// <summary>
            /// Gets the restriction of each shard that can only match a patient's pointed resources, or <c>null</c> when no shard
            /// has one.
            /// </summary>
            public IReadOnlyDictionary<short, ShardRestriction> Restrictions { get; }
        }

        /// <summary>
        /// The pointed resources a shard can match: an <c>_id</c> condition on them, or <c>null</c> when they're too many, and
        /// their types.
        /// </summary>
        private sealed record ShardRestriction(Expression IdCondition, IReadOnlyCollection<string> Types);

        private sealed class ShardSearchExpression
        {
            public static readonly ShardSearchExpression Unchanged = new(null);

            public static readonly ShardSearchExpression Skip = new(null);

            public ShardSearchExpression(Expression expression)
            {
                Expression = expression;
            }

            public Expression Expression { get; }

            public bool IsUnchanged => ReferenceEquals(this, Unchanged);

            public bool IsSkip => ReferenceEquals(this, Skip);
        }
    }
}
