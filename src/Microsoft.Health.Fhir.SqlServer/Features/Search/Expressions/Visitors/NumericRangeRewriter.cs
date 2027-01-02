// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors
{
    /// <summary>
    /// Rewrites expressions over Quantity and Number values to take ranges into account.
    /// A comparison matches the single-value column or, for entries stored as a range, the low and high columns.
    /// </summary>
    internal class NumericRangeRewriter : ExpressionRewriterWithInitialContext<object>
    {
        internal static readonly NumericRangeRewriter Instance = new NumericRangeRewriter();

        private static readonly Scout ComparesNumbers = new Scout();

        private NumericRangeRewriter()
        {
        }

        /// <summary>
        /// Returns the predicate over the single-value column, followed by the predicate over the range columns when the predicate compares numbers.
        /// </summary>
        /// <param name="predicate">The search parameter predicate.</param>
        /// <returns>The alternatives that together match the predicate.</returns>
        internal IEnumerable<SearchParameterExpression> ExpandArms(SearchParameterExpression predicate)
        {
            yield return predicate;
            if (predicate.AcceptVisitor(ComparesNumbers, null))
            {
                yield return (SearchParameterExpression)predicate.AcceptVisitor(this, null);
            }
        }

        public override Expression VisitBinary(BinaryExpression expression, object context)
        {
            FieldName highField;
            FieldName lowField;
            switch (expression.FieldName)
            {
                case FieldName.Quantity:
                    highField = SqlFieldName.QuantityHigh;
                    lowField = SqlFieldName.QuantityLow;
                    break;
                case FieldName.Number:
                    highField = SqlFieldName.NumberHigh;
                    lowField = SqlFieldName.NumberLow;
                    break;
                default:
                    return expression;
            }

            switch (expression.BinaryOperator)
            {
                case BinaryOperator.GreaterThan:
                    return Expression.GreaterThan(highField, expression.ComponentIndex, expression.Value);
                case BinaryOperator.GreaterThanOrEqual:
                    return Expression.GreaterThanOrEqual(highField, expression.ComponentIndex, expression.Value);
                case BinaryOperator.LessThan:
                    return Expression.LessThan(lowField, expression.ComponentIndex, expression.Value);
                case BinaryOperator.LessThanOrEqual:
                    return Expression.LessThanOrEqual(lowField, expression.ComponentIndex, expression.Value);
                case BinaryOperator.Equal:
                case BinaryOperator.NotEqual:
                default:
                    throw new ArgumentOutOfRangeException(expression.BinaryOperator.ToString());
            }
        }

        private class Scout : DefaultExpressionVisitor<object, bool>
        {
            internal Scout()
                : base((accumulated, current) => accumulated || current)
            {
            }

            public override bool VisitBinary(BinaryExpression expression, object context)
            {
                return expression.FieldName == FieldName.Quantity || expression.FieldName == FieldName.Number;
            }
        }
    }
}
