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

    internal static EquatableArray<ScalarPredicate> Arms(SearchParameterExpression predicate, bool instant, bool partitioned)
    {
        if (instant)
        {
            predicate = (SearchParameterExpression)predicate.AcceptVisitor(Instant, null);
        }

        var dates = DateTimeBoundedRangeRewriter.Instance.ExpandArms(predicate);
        IEnumerable<SearchParameterExpression> strings = partitioned
            ? dates.Select(arm => (SearchParameterExpression)arm.AcceptVisitor(StringOverflowRewriter.Instance, null))
            : dates.SelectMany(LegacyStringOverflowRewriter.Instance.ExpandArms);
        return [.. strings.SelectMany(NumericRangeRewriter.Instance.ExpandArms).Select(arm => new ScalarPredicate(arm))];
    }

    internal static Expression ExpandIn(Expression value) => value switch
    {
        IFieldExpression => value.AcceptVisitor(Lists, null) ?? value,
        MultiaryExpression group => new MultiaryExpression(group.MultiaryOperation, group.Expressions.Select(ExpandIn).ToArray()),
        _ => value,
    };

    private sealed class InExpander : DefaultExpressionVisitor<object, Expression>
    {
        public override Expression VisitIn<T>(InExpression<T> expression, object context) =>
            Expression.Or(expression.Values.Select(value => Expression.StringEquals(expression.FieldName, expression.ComponentIndex, value.ToString(), false)).ToArray());
    }
}
