// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using static Microsoft.Health.Fhir.SqlServer.Features.Search.Planning.MatchFilterFactory;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Lowering;

internal sealed class SearchPlanner(
    ISqlServerFhirModel model,
    SearchParamTableExpressionQueryGeneratorFactory generators,
    SqlCompartmentSearchRewriter compartments,
    SmartCompartmentSearchRewriter smartCompartments)
{
    internal SqlSearchPlan Plan(SearchCompilationInput input, Expression expression)
    {
        var membership = SmartCompartmentMembershipContextFactory.Create(expression, compartments, smartCompartments);
        var lowering = new MatchFilterLowering(model, generators, input, membership);
        var normalized = expression?.AcceptVisitor(LastUpdatedToResourceSurrogateIdRewriter.Instance, null)
            .AcceptVisitor(compartments, null)
            .AcceptVisitor(smartCompartments, null);
        normalized = ApplyDateEqualitySemantics(normalized, input.EnableFhirDateContainment, input.EnableScalarTemporalEquality)
            ?.AcceptVisitor(FlatteningRewriter.Instance, null);
        List<Expression> terms = [];
        AddTopLevel(normalized, terms);
        SameRowDateCombiner.Combine(terms);
        List<MatchFilter> filters = [];
        List<MatchFilter> grants = [];
        List<IncludeExpression> included = null;
        foreach (var term in terms)
        {
            if (term is IncludeExpression include)
            {
                (included ??= []).Add(include);
                continue;
            }

            var filter = lowering.Lower(term);
            filters.Add(filter);
            if (term.IsSmartV2UnionExpressionForScopesSearchParameters)
            {
                grants.Add(filter);
            }
        }

        if (input.Projection != Projection.Count && input.IncludeMode != IncludeMode.OperationCount &&
            input.Page is { Order: OrderSpec.SearchValue sort, Phase: SortPhase.Missing })
        {
            filters.Add(lowering.Lower(new MissingSearchParameterExpression(sort.Parameter, true)));
        }

        var (scope, match) = ExtractScope(input, And(filters));
        var includes = included == null ? IncludePlan.None : new IncludeLowering(model).Lower(input, included, membership, And(grants));
        return new(scope, match, input.Page, includes, input.Projection);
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
        if (expression != null && enableScalarTemporalRewriter)
        {
            expression = expression.AcceptVisitor(ScalarTemporalEqualityRewriter.Instance, !enableFhirDateContainment);
        }

        return enableFhirDateContainment ? expression : expression?.AcceptVisitor(DateTimeEqualityRewriter.Instance, null);
    }

    private static void AddTopLevel(Expression expression, List<Expression> terms)
    {
        if (expression is MultiaryExpression { MultiaryOperation: MultiaryOperator.And, IsSmartV2UnionExpressionForScopesSearchParameters: false } group)
        {
            for (int i = 0; i < group.Expressions.Count; i++)
            {
                AddTopLevel(group.Expressions[i], terms);
            }
        }
        else if (expression != null)
        {
            terms.Add(expression);
        }
    }

    private (SearchScope Scope, MatchFilter Match) ExtractScope(SearchCompilationInput input, MatchFilter filter)
    {
        var types = ResourceTypeSet.All;
        var replay = input.IncludeMode == IncludeMode.Operation ? input.ReplayRange : default;
        var range = new ScalarInterval<long>(
            replay.Min is long min ? new(min, true) : null,
            replay.Max is long max ? new(max, true) : null);
        List<MatchFilter> remainder = [];
        foreach (var term in Conjuncts(in filter))
        {
            // The Sorted join supplies the existence test. A conflicting :missing rules out the phase.
            if (term is MatchFilter.TableNotExists { Probe.Arms.Count: 0 } absent &&
                input.Page is { Order: OrderSpec.SearchValue sort, Phase: SortPhase.Valued } &&
                input.Projection != Projection.Count && input.IncludeMode != IncludeMode.OperationCount &&
                absent.Probe.SearchParamId == model.GetSearchParamId(sort.Parameter.Url))
            {
                remainder.Add(Empty);
                continue;
            }

            if (term is MatchFilter.ResourcePredicate { Predicate: { Negated: false, Expression: SearchParameterExpression scalar } })
            {
                if (TryInterval(scalar, out var interval))
                {
                    range = range.Intersect(interval);
                    continue;
                }

                if (scalar.Parameter.Name == SearchParameterNames.ResourceType && TryValues(scalar, out _))
                {
                    var (_, permitted) = TypeConstraintVisitor.Instance.Visit(scalar, model);
                    List<short> allowed = [];
                    for (int i = 0; i < permitted?.Count; i++)
                    {
                        if (permitted[i])
                        {
                            allowed.Add((short)i);
                        }
                    }

                    types = new ResourceTypeSet(allowed);
                    continue;
                }
            }

            remainder.Add(term);
        }

        var ids = new SurrogateIdRange(range.Lower == long.MinValue ? null : range.Lower, range.Upper == long.MaxValue ? null : range.Upper);
        var scope = new SearchScope(types, ids, VersionFilter.From(input.Versions));
        return (scope, range.IsEmpty || (types.IsRestricted && types.Ids.Count == 0) ? Empty : And(remainder));
    }
}
