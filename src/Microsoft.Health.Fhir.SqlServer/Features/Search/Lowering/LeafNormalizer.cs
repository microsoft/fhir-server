// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Lowering;

internal static class LeafNormalizer
{
    private static readonly InstantDateTimeRewriter Instant = new();
    private static readonly InExpander Lists = new();

    internal static EquatableArray<ScalarPredicate> Arms(SearchParameterExpression predicate, bool instant)
    {
        if (instant)
        {
            predicate = (SearchParameterExpression)predicate.AcceptVisitor(Instant, null);
        }

        var ranges = DateTimeBoundedRangeRewriter.Instance.ExpandArms(predicate);
        var arms = new List<ScalarPredicate>(ranges.Length);
        foreach (var range in ranges)
        {
            var bounded = (SearchParameterExpression)range.AcceptVisitor(StringOverflowRewriter.Instance, null);
            foreach (var arm in NumericRangeRewriter.Instance.ExpandArms(bounded))
            {
                arms.Add(new ScalarPredicate(arm));
            }
        }

        return [.. arms];
    }

    internal static SearchParameterExpression ExpandIn(SearchParameterExpression predicate)
    {
        var expanded = ExpandIn(predicate.Expression);
        return ReferenceEquals(expanded, predicate.Expression) ? predicate : new SearchParameterExpression(predicate.Parameter, expanded);
    }

    private static Expression ExpandIn(Expression value)
    {
        if (value is IFieldExpression)
        {
            return value.AcceptVisitor(Lists, null) ?? value;
        }

        if (value is not MultiaryExpression group)
        {
            return value;
        }

        Expression[] expanded = null;
        for (int i = 0; i < group.Expressions.Count; i++)
        {
            var child = ExpandIn(group.Expressions[i]);
            if (expanded == null && !ReferenceEquals(child, group.Expressions[i]))
            {
                expanded = [.. group.Expressions];
            }

            if (expanded != null)
            {
                expanded[i] = child;
            }
        }

        return expanded == null ? group : new MultiaryExpression(group.MultiaryOperation, expanded);
    }

    private sealed class InExpander : DefaultExpressionVisitor<object, Expression>
    {
        public override Expression VisitIn<T>(InExpression<T> expression, object context) =>
            Expression.Or(expression.Values.Select(value => Expression.StringEquals(expression.FieldName, expression.ComponentIndex, value.ToString(), false)).ToArray());
    }
}
