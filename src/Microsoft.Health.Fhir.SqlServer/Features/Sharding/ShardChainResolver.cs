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
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Resolves chained and <c>_has</c> conditions whose hops cross shards (ADR 2611 section 3).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A shard can join a chain only against the resources it holds. When the far side of a chain (the targets of a forward chain,
    /// or the sources of a <c>_has</c>) can be on another shard, the coordinator evaluates the chain inner-first:
    /// </para>
    /// <list type="bullet">
    /// <item>It searches every shard that can hold far-side resources for those matching the inner condition, after resolving any
    /// nested chains the same way.</item>
    /// <item>A forward chain becomes a reference condition on the matched ids, such as <c>specimen=Specimen/a,Specimen/b</c>.</item>
    /// <item>A <c>_has</c> becomes an <c>_id</c> condition on the resources that the matched sources reference, read from each
    /// source's shard.</item>
    /// </list>
    /// <para>
    /// The rewritten condition then routes the outer search like any reference or <c>_id</c> condition. A chain whose far side
    /// has a copy on every shard (replicated types and SearchParameter) runs on each shard unchanged.
    /// </para>
    /// <para>
    /// When the other conditions of the search name few resources, the coordinator first finds those resources and restricts the
    /// chain to them with <see cref="RestrictToOuterAsync"/>, so the far-side search is bounded by the outer resources rather than
    /// by <see cref="MaxIntermediateResults"/>.
    /// </para>
    /// <para>
    /// A rewritten expression is <c>null</c> when the condition can't match anything.
    /// </para>
    /// </remarks>
    internal sealed class ShardChainResolver
    {
        /// <summary>
        /// The largest number of far-side resources a chain may match. A larger match fails the search with a bad request.
        /// </summary>
        internal const int MaxIntermediateResults = 10000;

        private readonly IShardStoreProvider _stores;
        private readonly ShardedFhirDataStore _dataStore;
        private readonly ShardingMetrics _metrics;
        private readonly ISearchParameterDefinitionManager.SearchableSearchParameterDefinitionManagerResolver _searchParameterDefinitionManagerResolver;

        public ShardChainResolver(
            IShardStoreProvider stores,
            ShardedFhirDataStore dataStore,
            ShardingMetrics metrics,
            ISearchParameterDefinitionManager.SearchableSearchParameterDefinitionManagerResolver searchParameterDefinitionManagerResolver)
        {
            _stores = EnsureArg.IsNotNull(stores, nameof(stores));
            _dataStore = EnsureArg.IsNotNull(dataStore, nameof(dataStore));
            _metrics = EnsureArg.IsNotNull(metrics, nameof(metrics));
            _searchParameterDefinitionManagerResolver = EnsureArg.IsNotNull(searchParameterDefinitionManagerResolver, nameof(searchParameterDefinitionManagerResolver));
        }

        /// <summary>
        /// Finds the far-side resources of a chain: the resources of the given types that match the condition, on every shard.
        /// </summary>
        /// <param name="resourceTypes">The far-side resource types.</param>
        /// <param name="expression">The condition, which can contain nested chains.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The matched resources.</returns>
        public delegate Task<IReadOnlyList<Match>> FindMatches(IReadOnlyList<string> resourceTypes, Expression expression, CancellationToken cancellationToken);

        /// <summary>
        /// Returns whether an expression has a chain that can cross shards.
        /// </summary>
        /// <param name="expression">The expression.</param>
        /// <returns><c>true</c> when the expression must be rewritten.</returns>
        public bool HasCrossShardChain(Expression expression)
        {
            switch (expression)
            {
                case MultiaryExpression multiary:
                    return multiary.Expressions.Any(HasCrossShardChain);
                case ChainedExpression chain:
                    return !GetFarTypes(chain).All(_dataStore.IsCopiedToShards) || HasCrossShardChain(chain.Expression);
                default:
                    return false;
            }
        }

        /// <summary>
        /// Rewrites the cross-shard chains of an expression into conditions each shard can evaluate.
        /// </summary>
        /// <param name="expression">The expression.</param>
        /// <param name="resourceTypes">The resource types the expression applies to, or <c>null</c> when unknown.</param>
        /// <param name="findMatches">Searches the shards for the far-side resources of a chain.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The rewritten expression, the original expression when nothing changed, or <c>null</c> when it matches nothing.</returns>
        public async Task<Expression> RewriteAsync(Expression expression, IReadOnlyCollection<string> resourceTypes, FindMatches findMatches, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(findMatches, nameof(findMatches));

            switch (expression)
            {
                case MultiaryExpression multiary when multiary.MultiaryOperation is MultiaryOperator.And or MultiaryOperator.Or:
                    return await RewriteMultiaryAsync(multiary, resourceTypes, findMatches, cancellationToken);
                case ChainedExpression chain:
                    return await RewriteChainAsync(chain, resourceTypes, findMatches, cancellationToken);
                default:
                    return expression;
            }
        }

        private static string[] GetFarTypes(ChainedExpression chain) => chain.Reversed ? chain.ResourceTypes : chain.TargetResourceTypes;

        private async Task<Expression> RewriteMultiaryAsync(MultiaryExpression multiary, IReadOnlyCollection<string> resourceTypes, FindMatches findMatches, CancellationToken cancellationToken)
        {
            bool isAnd = multiary.MultiaryOperation == MultiaryOperator.And;
            var children = new List<Expression>(multiary.Expressions.Count);
            bool changed = false;
            foreach (Expression child in multiary.Expressions)
            {
                Expression rewritten = await RewriteAsync(child, resourceTypes, findMatches, cancellationToken);
                changed |= !ReferenceEquals(rewritten, child);
                if (rewritten == null)
                {
                    if (isAnd)
                    {
                        return null;
                    }

                    continue;
                }

                children.Add(rewritten);
            }

            if (!changed)
            {
                return multiary;
            }

            if (children.Count == 0)
            {
                return null;
            }

            if (children.Count == 1)
            {
                return children[0];
            }

            return isAnd ? Expression.And(children) : Expression.Or(children);
        }

        private async Task<Expression> RewriteChainAsync(ChainedExpression chain, IReadOnlyCollection<string> resourceTypes, FindMatches findMatches, CancellationToken cancellationToken)
        {
            string[] farTypes = GetFarTypes(chain);
            if (farTypes.All(_dataStore.IsCopiedToShards))
            {
                // Each shard has the far-side resources, so it can join the chain itself once its nested chains are resolved.
                Expression inner = await RewriteAsync(chain.Expression, farTypes, findMatches, cancellationToken);
                if (inner == null)
                {
                    return null;
                }

                return ReferenceEquals(inner, chain.Expression)
                    ? chain
                    : Expression.Chained(chain.ResourceTypes, chain.ReferenceSearchParameter, chain.TargetResourceTypes, chain.Reversed, inner);
            }

            IReadOnlyList<Match> matches = await findMatches(farTypes, chain.Expression, cancellationToken);
            _metrics.ChainResolved(chain.Reversed);

            return chain.Reversed
                ? await RewriteReversedAsync(chain, resourceTypes, matches, cancellationToken)
                : RewriteForward(chain, matches);
        }

        /// <summary>
        /// Restricts a cross-shard chain to the resources an outer search can return (outer-first evaluation).
        /// </summary>
        /// <remarks>
        /// The outer resources are those matching every other condition of the search, so a result of the search is one of them.
        /// Restricting the far side of the chain to the resources related to them leaves the results unchanged, but bounds the
        /// far-side search by the outer resources instead of by every resource that matches the chain's own condition.
        /// <list type="bullet">
        /// <item>A <c>_has</c> keeps only the sources that reference an outer resource.</item>
        /// <item>A forward chain keeps only the targets an outer resource references.</item>
        /// </list>
        /// </remarks>
        /// <param name="chain">The chain.</param>
        /// <param name="outer">The resources matching the other conditions of the search.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The restricted chain, or <c>null</c> when it can't match any outer resource.</returns>
        public async Task<ChainedExpression> RestrictToOuterAsync(ChainedExpression chain, IReadOnlyList<Match> outer, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(chain, nameof(chain));
            EnsureArg.IsNotNull(outer, nameof(outer));

            Expression restriction;
            if (chain.Reversed)
            {
                restriction = CreateReferenceCondition(
                    chain.ReferenceSearchParameter,
                    outer.Where(m => chain.TargetResourceTypes.Contains(m.ResourceType, StringComparer.Ordinal)).Select(m => new ShardResourceKey(m.ResourceType, m.ResourceId)));
            }
            else
            {
                IReadOnlyList<ShardResourceKey> targets = await GetReferenceTargetsAsync(
                    outer.Where(m => chain.ResourceTypes.Contains(m.ResourceType, StringComparer.Ordinal)),
                    chain.ReferenceSearchParameter,
                    chain.TargetResourceTypes,
                    cancellationToken);
                restriction = CreateIdCondition(chain.TargetResourceTypes, targets);
            }

            if (restriction == null)
            {
                return null;
            }

            var conjuncts = new List<Expression>();
            if (chain.Expression is MultiaryExpression { MultiaryOperation: MultiaryOperator.And } and)
            {
                conjuncts.AddRange(and.Expressions);
            }
            else if (chain.Expression != null)
            {
                conjuncts.Add(chain.Expression);
            }

            conjuncts.Add(restriction);
            return Expression.Chained(chain.ResourceTypes, chain.ReferenceSearchParameter, chain.TargetResourceTypes, chain.Reversed, Expression.And(conjuncts));
        }

        private static SearchParameterExpression RewriteForward(ChainedExpression chain, IReadOnlyList<Match> matches)
            => CreateReferenceCondition(
                chain.ReferenceSearchParameter,
                matches.Where(m => chain.TargetResourceTypes.Contains(m.ResourceType, StringComparer.Ordinal)).Select(m => new ShardResourceKey(m.ResourceType, m.ResourceId)));

        /// <summary>
        /// Creates a reference condition that matches references to any of the given resources, internal or external.
        /// </summary>
        private static SearchParameterExpression CreateReferenceCondition(SearchParameterInfo parameter, IEnumerable<ShardResourceKey> targets)
        {
            var conditions = new List<Expression>();
            foreach (IGrouping<string, ShardResourceKey> type in targets
                .GroupBy(m => m.ResourceType, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                string[] ids = type.Select(m => m.ResourceId).Distinct(StringComparer.Ordinal).OrderBy(i => i, StringComparer.Ordinal).ToArray();
                conditions.Add(Expression.And(
                    Expression.StringEquals(FieldName.ReferenceResourceType, null, type.Key, false),
                    Expression.In(FieldName.ReferenceResourceId, null, ids)));
            }

            return conditions.Count switch
            {
                0 => null,
                1 => Expression.SearchParameter(parameter, conditions[0]),
                _ => Expression.SearchParameter(parameter, Expression.Or(conditions)),
            };
        }

        /// <summary>
        /// Reads the resources of the given types that the matched resources reference through a parameter, from each match's shard.
        /// </summary>
        private async Task<IReadOnlyList<ShardResourceKey>> GetReferenceTargetsAsync(IEnumerable<Match> matches, SearchParameterInfo parameter, string[] targetTypes, CancellationToken cancellationToken)
        {
            Uri[] parameterUrls = { parameter.Url };
            IReadOnlyList<ShardResourceKey>[] targets = await Task.WhenAll(matches
                .GroupBy(m => (m.ShardId, m.ResourceType))
                .Select(g => _stores.GetShard(g.Key.ShardId).GetReferenceTargetsAsync(g.Key.ResourceType, g.Select(m => m.SurrogateId).ToArray(), parameterUrls, cancellationToken)));

            return targets
                .SelectMany(t => t)
                .Where(t => targetTypes.Contains(t.ResourceType, StringComparer.Ordinal))
                .Distinct()
                .ToList();
        }

        private async Task<Expression> RewriteReversedAsync(ChainedExpression chain, IReadOnlyCollection<string> resourceTypes, IReadOnlyList<Match> matches, CancellationToken cancellationToken)
        {
            IReadOnlyList<ShardResourceKey> targets = await GetReferenceTargetsAsync(matches, chain.ReferenceSearchParameter, chain.TargetResourceTypes, cancellationToken);
            return CreateIdCondition(resourceTypes, targets);
        }

        /// <summary>
        /// Creates an <c>_id</c> condition that matches the given resources, or <c>null</c> when there are none.
        /// </summary>
        /// <param name="resourceTypes">The resource types the condition applies to, or <c>null</c> when unknown.</param>
        /// <param name="keys">The resources.</param>
        private Expression CreateIdCondition(IReadOnlyCollection<string> resourceTypes, IReadOnlyList<ShardResourceKey> keys)
        {
            List<IGrouping<string, ShardResourceKey>> byType = keys
                .Distinct()
                .GroupBy(t => t.ResourceType, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToList();

            if (byType.Count == 0)
            {
                return null;
            }

            ISearchParameterDefinitionManager definitions = _searchParameterDefinitionManagerResolver.Invoke();
            if (byType.Count > 1)
            {
                // SQL can't OR resource-table conditions at the top level, so several types' ids form one type-qualified condition.
                var idsByType = new ResourceIdsByType(byType
                    .Select(t => (t.Key, (IReadOnlyList<string>)t.Select(k => k.ResourceId).OrderBy(i => i, StringComparer.Ordinal).ToArray()))
                    .ToList());
                return Expression.SearchParameter(SqlSearchParameters.ResourceKeyParameter, new BinaryExpression(BinaryOperator.Equal, SqlFieldName.ResourceKey, null, idsByType));
            }

            IGrouping<string, ShardResourceKey> type = byType[0];
            string[] ids = type.Select(t => t.ResourceId).OrderBy(i => i, StringComparer.Ordinal).ToArray();
            Expression id = Expression.SearchParameter(definitions.GetSearchParameter(KnownResourceTypes.Resource, SearchParameterNames.Id), Expression.In(FieldName.TokenCode, null, ids));

            // An id list applies only to its type, unless the search can't return another type.
            if (resourceTypes?.Count == 1 && resourceTypes.Contains(type.Key, StringComparer.Ordinal))
            {
                return id;
            }

            SearchParameterInfo typeParameter = definitions.GetSearchParameter(KnownResourceTypes.Resource, SearchParameterNames.ResourceType);
            return Expression.And(Expression.SearchParameter(typeParameter, Expression.StringEquals(FieldName.TokenCode, null, type.Key, false)), id);
        }

        /// <summary>
        /// A resource matched on a shard.
        /// </summary>
        /// <param name="ShardId">The shard.</param>
        /// <param name="ResourceType">The resource type.</param>
        /// <param name="ResourceId">The resource id.</param>
        /// <param name="SurrogateId">The surrogate id of the resource on the shard.</param>
        internal readonly record struct Match(short ShardId, string ResourceType, string ResourceId, long SurrogateId);
    }
}
