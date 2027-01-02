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
                    foreach (var nested in group.Operands)
                    {
                        terms.Add(nested);
                    }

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

        // Only _id and _type hold value sets, so a conjunction keeps at most one of each, in the order met.
        ValueSet ids = default;
        ValueSet types = default;
        bool idsFirst = false;
        foreach (var operand in operands)
        {
            foreach (var term in Conjuncts(in operand))
            {
                if (term is MatchFilter.Empty)
                {
                    return Empty;
                }

                if (term is MatchFilter.All)
                {
                    continue;
                }

                if (term is MatchFilter.ResourcePredicate { Predicate: { Negated: false, Expression: SearchParameterExpression scalar } })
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
                        bool isId = scalar.Parameter.Code == SearchParameterNames.Id;
                        ref var set = ref isId ? ref ids : ref types;
                        if (set.Values == null)
                        {
                            idsFirst |= isId && types.Values == null;
                            set = new(IsCanonical(scalar, values) ? term : null, scalar, values);
                        }
                        else
                        {
                            var known = set.Values;
                            set = new(null, scalar, Array.FindAll(values, value => Array.BinarySearch(known, value, StringComparer.Ordinal) >= 0));
                        }

                        if (set.Values.Length == 0)
                        {
                            return Empty;
                        }

                        continue;
                    }
                }

                terms.Add(term);
            }
        }

        foreach (var term in terms)
        {
            if (term is MatchFilter.TableNotExists { Probe.Arms.Count: 0 } missing && IsProbed(terms, missing.Probe))
            {
                return Empty;
            }
        }

        AddValues(idsFirst ? ids : types);
        AddValues(idsFirst ? types : ids);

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

        static Expression Equal(string value) => Expression.StringEquals(FieldName.TokenCode, null, value, false);

        void AddValues(ValueSet set)
        {
            if (set.Filter != null)
            {
                terms.Add(set.Filter);
            }
            else if (set.Values is { } values)
            {
                Expression expression = values.Length == 1 ? Equal(values[0]) :
                    set.Source.Parameter.Code == SearchParameterNames.ResourceType
                        ? Expression.In<string>(FieldName.TokenCode, null, values)
                        : Expression.Or(Array.ConvertAll(values, Equal));
                terms.Add(new MatchFilter.ResourcePredicate(new(new SearchParameterExpression(set.Source.Parameter, expression))));
            }
        }

        void AddBound(BinaryOperator op, long value)
        {
            var bound = new BinaryExpression(op, SqlFieldName.ResourceSurrogateId, null, value);
            terms.Add(new MatchFilter.ResourcePredicate(new(new SearchParameterExpression(SqlSearchParameters.ResourceSurrogateIdParameter, bound))));
        }
    }

    /// <summary>Gets the operands of a conjunction. Any other filter is its own single conjunct, read from the caller's variable.</summary>
    /// <param name="filter">The filter to split.</param>
    /// <returns>The conjuncts, without copying them.</returns>
    internal static ReadOnlySpan<MatchFilter> Conjuncts(in MatchFilter filter) =>
        filter is MatchFilter.And conjunction ? conjunction.Operands.AsSpan() : new ReadOnlySpan<MatchFilter>(in filter);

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

    /// <summary>Reads the ids or types a predicate allows.</summary>
    /// <param name="expression">A predicate on a resource column.</param>
    /// <param name="values">The allowed values in ordinal order, without duplicates.</param>
    /// <returns>Whether the predicate is a set of valid FHIR ids on <c>_id</c> or <c>_type</c>.</returns>
    internal static bool TryValues(SearchParameterExpression expression, out string[] values)
    {
        values = [];
        if (expression.Parameter.Code is not (SearchParameterNames.Id or SearchParameterNames.ResourceType))
        {
            return false;
        }

        if (expression.Expression is StringExpression { StringOperator: StringOperator.Equals, IgnoreCase: false, RequiresBinaryMatch: false } single)
        {
            values = [single.Value];
        }
        else
        {
            List<string> alternatives = [];
            if (expression.Expression is MultiaryExpression { MultiaryOperation: MultiaryOperator.Or } group)
            {
                for (int i = 0; i < group.Expressions.Count; i++)
                {
                    if (!TryAdd(group.Expressions[i], alternatives))
                    {
                        return false;
                    }
                }
            }
            else if (!TryAdd(expression.Expression, alternatives))
            {
                return false;
            }

            alternatives.Sort(StringComparer.Ordinal);
            values = [.. alternatives.Distinct()];
        }

        // SQL pads operands for equality. Ordinal intersection is sound only for valid FHIR ids.
        foreach (var value in values)
        {
            if (!IsId(value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsCanonical(SearchParameterExpression scalar, string[] values) =>
        values.Length == 1 && scalar.Expression is StringExpression { FieldName: FieldName.TokenCode, ComponentIndex: null };

    private static bool IsId(string value)
    {
        if (value is not { Length: >= 1 and <= 64 })
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryAdd(Expression item, List<string> values)
    {
        switch (item)
        {
            case StringExpression { StringOperator: StringOperator.Equals, IgnoreCase: false, RequiresBinaryMatch: false } text:
                values.Add(text.Value);
                return true;
            case InExpression<string> list:
                values.AddRange(list.Values);
                return true;
            default:
                return false;
        }
    }

    private static bool IsProbed(List<MatchFilter> terms, TableProbe missing)
    {
        foreach (var term in terms)
        {
            if (term is MatchFilter.TableExists exists &&
                exists.Probe.SearchParamId == missing.SearchParamId && exists.Probe.Generator.Table == missing.Generator.Table)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The values one parameter allows. <paramref name="Filter"/> is the predicate they came from while it is still their canonical form.</summary>
    private readonly record struct ValueSet(MatchFilter Filter, SearchParameterExpression Source, string[] Values);
}
