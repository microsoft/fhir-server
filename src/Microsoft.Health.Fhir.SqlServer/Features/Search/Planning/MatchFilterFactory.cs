// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal static class MatchFilterFactory
{
    internal static MatchFilter All { get; } = new MatchFilter.All();

    internal static MatchFilter Empty { get; } = new MatchFilter.Empty();

    internal static MatchFilter Chain(ChainLink link, MatchFilter target) =>
        target is MatchFilter.Empty ? Empty : new MatchFilter.Chain(link, target);

    internal static MatchFilter Probe(TableProbe probe, bool negated) =>
        negated ? new MatchFilter.TableNotExists(probe) : new MatchFilter.TableExists(probe);

    internal static MatchFilter Resource(SearchParameterExpressionBase expression, bool negated = false)
    {
        if (expression is MissingSearchParameterExpression missing)
        {
            return missing.IsMissing == negated ? All : Empty;
        }

        if (!negated && expression is SearchParameterExpression { Expression: MultiaryExpression { MultiaryOperation: MultiaryOperator.And } group })
        {
            return And(group.Expressions.Select(child => Resource(new SearchParameterExpression(expression.Parameter, child))));
        }

        return And(new MatchFilter.ResourcePredicate(new(expression, negated)));
    }

    internal static MatchFilter Or(params IEnumerable<MatchFilter> operands)
    {
        List<MatchFilter> terms = [];
        foreach (var operand in operands)
        {
            switch (operand)
            {
                case MatchFilter.All:
                    return All;
                case MatchFilter.Empty:
                    break;
                case MatchFilter.Or group:
                    terms.AddRange(group.Operands);
                    break;
                default:
                    terms.Add(operand);
                    break;
            }
        }

        return terms.Count switch
        {
            0 => Empty,
            1 => terms[0],
            _ => new MatchFilter.Or([.. terms]),
        };
    }

    internal static MatchFilter And(params IEnumerable<MatchFilter> operands)
    {
        List<MatchFilter> terms = [];
        var range = new ScalarInterval<long>(null, null);
        Dictionary<string, (SearchParameterExpression Source, HashSet<string> Values)> sets = [];
        foreach (var operand in operands.SelectMany(Conjuncts))
        {
            if (operand is MatchFilter.Empty)
            {
                return Empty;
            }

            if (operand is MatchFilter.All)
            {
                continue;
            }

            if (operand is MatchFilter.ResourcePredicate { Predicate: { Negated: false, Expression: SearchParameterExpression scalar } })
            {
                if (TryInterval(scalar, out var interval))
                {
                    range = range.Intersect(interval);
                    if (range.IsEmpty)
                    {
                        return Empty;
                    }

                    continue;
                }

                if (TryValues(scalar, out var values))
                {
                    if (sets.TryGetValue(scalar.Parameter.Code, out var existing))
                    {
                        values.IntersectWith(existing.Values);
                    }

                    if (values.Count == 0)
                    {
                        return Empty;
                    }

                    sets[scalar.Parameter.Code] = (scalar, values);
                    continue;
                }
            }

            terms.Add(operand);
        }

        foreach (var missing in terms.OfType<MatchFilter.TableNotExists>().Where(x => x.Probe.Arms.Count == 0))
        {
            if (terms.OfType<MatchFilter.TableExists>().Any(x =>
                x.Probe.SearchParamId == missing.Probe.SearchParamId && x.Probe.Generator.Table == missing.Probe.Generator.Table))
            {
                return Empty;
            }
        }

        foreach (var (source, values) in sets.Values)
        {
            var comparisons = values.Order(StringComparer.Ordinal).Select(value => Expression.StringEquals(FieldName.TokenCode, null, value, false)).ToArray();
            Expression expression = comparisons.Length == 1 ? comparisons[0] :
                source.Parameter.Code == SearchParameterNames.ResourceType
                    ? Expression.In(FieldName.TokenCode, null, values.Order(StringComparer.Ordinal))
                    : Expression.Or(comparisons);
            terms.Add(new MatchFilter.ResourcePredicate(new(new SearchParameterExpression(source.Parameter, expression))));
        }

        if (range.Lower == range.Upper)
        {
            AddBound(BinaryOperator.Equal, range.Lower);
        }
        else
        {
            if (range.Lower != long.MinValue)
            {
                AddBound(BinaryOperator.GreaterThanOrEqual, range.Lower);
            }

            if (range.Upper != long.MaxValue)
            {
                AddBound(BinaryOperator.LessThanOrEqual, range.Upper);
            }
        }

        return terms.Count switch
        {
            0 => All,
            1 => terms[0],
            _ => new MatchFilter.And([.. terms]),
        };

        void AddBound(BinaryOperator op, long value)
        {
            var bound = new BinaryExpression(op, SqlFieldName.ResourceSurrogateId, null, value);
            terms.Add(new MatchFilter.ResourcePredicate(new(new SearchParameterExpression(SqlSearchParameters.ResourceSurrogateIdParameter, bound))));
        }
    }

    internal static IEnumerable<MatchFilter> Conjuncts(MatchFilter filter) =>
        filter is MatchFilter.And andFilter ? andFilter.Operands : [filter];

    internal static bool TryInterval(SearchParameterExpression expression, out ScalarInterval<long> range)
    {
        range = default;
        if (expression.Parameter.Url != SqlSearchParameters.ResourceSurrogateIdUri ||
            expression.Expression is not BinaryExpression { FieldName: SqlFieldName.ResourceSurrogateId, Value: long value } binary ||
            binary.BinaryOperator == BinaryOperator.NotEqual)
        {
            return false;
        }

        var bound = new Bound<long>(value, binary.BinaryOperator is not (BinaryOperator.LessThan or BinaryOperator.GreaterThan));
        range = binary.BinaryOperator switch
        {
            BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual => new(bound, null),
            BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual => new(null, bound),
            BinaryOperator.Equal => new(bound, bound),
            _ => throw new ArgumentOutOfRangeException(nameof(expression)),
        };
        return true;
    }

    internal static bool TryValues(SearchParameterExpression expression, out HashSet<string> values)
    {
        values = new(StringComparer.Ordinal);
        if (expression.Parameter.Code is not (SearchParameterNames.Id or SearchParameterNames.ResourceType))
        {
            return false;
        }

        IEnumerable<Expression> items = expression.Expression is MultiaryExpression { MultiaryOperation: MultiaryOperator.Or } group
            ? group.Expressions
            : [expression.Expression];
        foreach (var item in items)
        {
            switch (item)
            {
                case StringExpression { StringOperator: StringOperator.Equals, IgnoreCase: false, RequiresBinaryMatch: false } text:
                    values.Add(text.Value);
                    break;
                case InExpression<string> list:
                    values.UnionWith(list.Values);
                    break;
                default:
                    return false;
            }
        }

        // SQL pads operands for equality. Ordinal intersection is sound only for valid FHIR ids.
        return values.All(v => v is { Length: >= 1 and <= 64 } && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.'));
    }
}
