// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class DateTimeBoundedRangeRewriterTests
    {
        private static readonly DateTimeOffset BaseDate = new DateTimeOffset(2024, 1, 15, 12, 0, 0, TimeSpan.Zero);
        private static readonly SearchParameterInfo Date = new("date", "date", SearchParamType.Date, new Uri("http://hl7.org/fhir/SearchParameter/clinical-date"));
        private static readonly SearchParameterInfo Code = new("code", "code", SearchParamType.Token, new Uri("http://hl7.org/fhir/SearchParameter/clinical-code"));

        [Theory]
        [InlineData(BinaryOperator.GreaterThanOrEqual, BinaryOperator.LessThan)]
        [InlineData(BinaryOperator.GreaterThan, BinaryOperator.LessThanOrEqual)]
        [InlineData(BinaryOperator.GreaterThanOrEqual, BinaryOperator.LessThanOrEqual)]
        [InlineData(BinaryOperator.GreaterThan, BinaryOperator.LessThan)]
        public void GivenBoundedRange_WhenExpanded_ThenLongRangesAndBoundedShortRangesAreSeparateArms(BinaryOperator lower, BinaryOperator upper)
        {
            var end = new BinaryExpression(lower, FieldName.DateTimeEnd, null, BaseDate);
            var start = new BinaryExpression(upper, FieldName.DateTimeStart, null, BaseDate.AddHours(6));

            var arms = Expand(Date, Expression.And(end, start));

            Assert.Equal(2, arms.Length);
            AssertComparison(arms[0].Expressions[0], SqlFieldName.DateTimeIsLongerThanADay, BinaryOperator.Equal, true);
            AssertComparison(arms[0].Expressions[1], FieldName.DateTimeEnd, lower, BaseDate);
            AssertComparison(arms[0].Expressions[2], FieldName.DateTimeStart, upper, BaseDate.AddHours(6));
            Assert.Equal(3, arms[0].Expressions.Count);

            // A range shorter than a day cannot start more than a day before it ends.
            AssertComparison(arms[1].Expressions[0], SqlFieldName.DateTimeIsLongerThanADay, BinaryOperator.Equal, false);
            AssertComparison(arms[1].Expressions[1], FieldName.DateTimeEnd, lower, BaseDate);
            AssertComparison(arms[1].Expressions[2], FieldName.DateTimeStart, lower, BaseDate.AddTicks(-TimeSpan.TicksPerDay));
            AssertComparison(arms[1].Expressions[3], FieldName.DateTimeStart, upper, BaseDate.AddHours(6));
            Assert.Equal(4, arms[1].Expressions.Count);
        }

        [Fact]
        public void GivenStrictGreaterThanMinimumDate_WhenExpanded_ThenShortRangeBoundIncludesMinimumDate()
        {
            var end = Expression.GreaterThan(FieldName.DateTimeEnd, null, DateTimeOffset.MinValue);
            var start = Expression.LessThan(FieldName.DateTimeStart, null, DateTimeOffset.MinValue.AddHours(12));

            var arms = Expand(Date, Expression.And(end, start));

            AssertComparison(arms[1].Expressions[2], FieldName.DateTimeStart, BinaryOperator.GreaterThanOrEqual, DateTimeOffset.MinValue);
        }

        [Fact]
        public void GivenBoundsInReverseOrder_WhenExpanded_ThenBothArmsAreReturned()
        {
            var start = Expression.LessThan(FieldName.DateTimeStart, null, BaseDate.AddHours(6));
            var end = Expression.GreaterThanOrEqual(FieldName.DateTimeEnd, null, BaseDate);

            var arms = Expand(Date, Expression.And(start, end));

            Assert.Equal(2, arms.Length);
            AssertComparison(arms[1].Expressions[1], FieldName.DateTimeEnd, BinaryOperator.GreaterThanOrEqual, BaseDate);
        }

        [Fact]
        public void GivenComponentIndex_WhenExpanded_ThenComponentIndexIsPreserved()
        {
            var end = Expression.GreaterThanOrEqual(FieldName.DateTimeEnd, 1, BaseDate);
            var start = Expression.LessThan(FieldName.DateTimeStart, 1, BaseDate.AddHours(6));

            var arms = Expand(Date, Expression.And(end, start));

            Assert.All(arms.SelectMany(arm => arm.Expressions).Cast<BinaryExpression>(), comparison => Assert.Equal(1, comparison.ComponentIndex));
        }

        [Fact]
        public void GivenPredicateWithoutTheBoundedRangePattern_WhenExpanded_ThenItIsTheOnlyArm()
        {
            var end = Expression.GreaterThanOrEqual(FieldName.DateTimeEnd, null, BaseDate);
            var start = Expression.LessThan(FieldName.DateTimeStart, null, BaseDate.AddHours(6));
            SearchParameterExpression[] unchanged =
            [
                Expression.SearchParameter(Code, Expression.And(end, start)),
                Expression.SearchParameter(Date, end),
                Expression.SearchParameter(Date, Expression.Or(end, start)),
                Expression.SearchParameter(Date, Expression.And(Expression.GreaterThanOrEqual(FieldName.DateTimeStart, null, BaseDate), Expression.LessThan(FieldName.DateTimeEnd, null, BaseDate.AddHours(6)))),
                Expression.SearchParameter(Date, Expression.And(Expression.LessThan(FieldName.DateTimeEnd, null, BaseDate), Expression.GreaterThan(FieldName.DateTimeStart, null, BaseDate.AddHours(6)))),
                Expression.SearchParameter(Date, Expression.And(end, start, Expression.LessThan(FieldName.DateTimeStart, null, BaseDate.AddDays(1)))),
            ];

            foreach (var predicate in unchanged)
            {
                Assert.Same(predicate, Assert.Single(DateTimeBoundedRangeRewriter.Instance.ExpandArms(predicate)));
            }
        }

        private static MultiaryExpression[] Expand(SearchParameterInfo parameter, Expression predicate) =>
            DateTimeBoundedRangeRewriter.Instance.ExpandArms(Expression.SearchParameter(parameter, predicate))
                .Select(arm => Assert.IsType<MultiaryExpression>(arm.Expression))
                .ToArray();

        private static void AssertComparison(Expression expression, FieldName field, BinaryOperator comparison, object value)
        {
            var binary = Assert.IsType<BinaryExpression>(expression);
            Assert.Equal(field, binary.FieldName);
            Assert.Equal(comparison, binary.BinaryOperator);
            Assert.Equal(value, binary.Value);
        }
    }
}
