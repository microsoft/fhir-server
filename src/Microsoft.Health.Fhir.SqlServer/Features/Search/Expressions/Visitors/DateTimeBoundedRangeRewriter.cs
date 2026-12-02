// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors
{
    /// <summary>
    /// Looks for the pattern (And (FieldGreaterThan DateTimeEnd X) (FieldLessThan DateTimeStart Y))
    /// This is produced when the search expression ?date=gtX&amp;date=ltY after the <see cref="TableExpressionCombiner"/>
    /// visitor has run. The problem with this expression is that it can be very expensive because of the unbound ranges
    /// that have no relation to one another. One way we can optimize this is to notice that the vast majority of datetime ranges in
    /// the database will be less than a day. This means that for most of the data, we can apply a fixed range on DateTimeStart, knowing
    /// that it will greater than (X - 1 day) in addition to always being less than Y. We can create a filtered nonclustered
    /// index where the range is greater than one day. Over this index, we'll do the original query, but it will be on a much smaller
    /// set of row.
    /// </summary>
    internal class DateTimeBoundedRangeRewriter : ConcatenationRewriter
    {
        internal static readonly DateTimeBoundedRangeRewriter Instance = new DateTimeBoundedRangeRewriter();

        public DateTimeBoundedRangeRewriter()
            : base(new Scout())
        {
        }

        public override Expression VisitMultiary(MultiaryExpression expression, object context)
        {
            if (expression.MultiaryOperation == MultiaryOperator.And &&
                expression.Expressions.Count == 3 &&
                expression.Expressions[0] is BinaryExpression isLong &&
                isLong.FieldName == SqlFieldName.DateTimeIsLongerThanADay)
            {
                var left = (BinaryExpression)expression.Expressions[1];
                var right = (BinaryExpression)expression.Expressions[2];
                var leftValue = (DateTimeOffset)left.Value;
                DateTimeOffset boundedStart = leftValue.SafeAddTicks(-TimeSpan.TicksPerDay);
                BinaryOperator boundedStartOperator = left.BinaryOperator == BinaryOperator.GreaterThan &&
                    leftValue < DateTimeOffset.MinValue.AddTicks(TimeSpan.TicksPerDay)
                    ? BinaryOperator.GreaterThanOrEqual
                    : left.BinaryOperator;

                return Expression.And(
                    Expression.Equals(SqlFieldName.DateTimeIsLongerThanADay, left.ComponentIndex, false),
                    new BinaryExpression(left.BinaryOperator, FieldName.DateTimeEnd, left.ComponentIndex, left.Value),
                    new BinaryExpression(boundedStartOperator, FieldName.DateTimeStart, left.ComponentIndex, boundedStart),
                    new BinaryExpression(right.BinaryOperator, FieldName.DateTimeStart, right.ComponentIndex, right.Value));
            }

            // The marked range is usually nested under the pushed-down resource type predicate:
            // (And (SearchParameter date (And ...)) (SearchParameter _type ...)). Only conjunctions are descended.
            return expression.MultiaryOperation == MultiaryOperator.And ? base.VisitMultiary(expression, context) : expression;
        }

        // Union branches (e.g. SMART scope unions) are generated as independent CTE sets; concatenating a range
        // nested in one branch would duplicate the whole union instead of extending a single range leg.
        public override Expression VisitUnion(UnionExpression expression, object context) => expression;

        private class Scout : SqlExpressionRewriterWithInitialContext<object>
        {
            public override Expression VisitSearchParameter(SearchParameterExpression expression, object context)
            {
                // for now, we don't apply this optimization to composite parameters

                if (expression.Parameter.Type == SearchParamType.Date &&
                    expression.Expression is MultiaryExpression)
                {
                    return base.VisitSearchParameter(expression, context);
                }

                return expression;
            }

            public override Expression VisitMultiary(MultiaryExpression expression, object context)
            {
                if (expression.MultiaryOperation == MultiaryOperator.And &&
                    expression.Expressions.Count == 2 &&
                    expression.Expressions[0] is BinaryExpression left &&
                    expression.Expressions[1] is BinaryExpression right)
                {
                    if (left.BinaryOperator > right.BinaryOperator)
                    {
                        var tmp = left;
                        left = right;
                        right = tmp;
                    }

                    if (left.FieldName == FieldName.DateTimeEnd &&
                        right.FieldName == FieldName.DateTimeStart &&
                        (left.BinaryOperator == BinaryOperator.GreaterThanOrEqual || left.BinaryOperator == BinaryOperator.GreaterThan) &&
                        (right.BinaryOperator == BinaryOperator.LessThanOrEqual || right.BinaryOperator == BinaryOperator.LessThan))
                    {
                        return Expression.And(
                            Expression.Equals(SqlFieldName.DateTimeIsLongerThanADay, left.ComponentIndex, true),
                            new BinaryExpression(left.BinaryOperator, left.FieldName, left.ComponentIndex, left.Value),
                            new BinaryExpression(right.BinaryOperator, right.FieldName, right.ComponentIndex, right.Value));
                    }
                }

                // See the comment in the outer VisitMultiary: descend through conjunctions such as the _type pushdown.
                return expression.MultiaryOperation == MultiaryOperator.And ? base.VisitMultiary(expression, context) : expression;
            }

            public override Expression VisitUnion(UnionExpression expression, object context) => expression;
        }
    }
}
