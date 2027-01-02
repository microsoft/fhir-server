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
    public class NumericRangeRewriterTests
    {
        private static readonly SearchParameterInfo Parameter = new("value", "value", SearchParamType.Quantity, new Uri("http://hl7.org/fhir/SearchParameter/Observation-value-quantity"));

        public static TheoryData<FieldName, BinaryOperator, FieldName> Comparisons => new()
        {
            { FieldName.Quantity, BinaryOperator.GreaterThan, SqlFieldName.QuantityHigh },
            { FieldName.Quantity, BinaryOperator.GreaterThanOrEqual, SqlFieldName.QuantityHigh },
            { FieldName.Quantity, BinaryOperator.LessThan, SqlFieldName.QuantityLow },
            { FieldName.Quantity, BinaryOperator.LessThanOrEqual, SqlFieldName.QuantityLow },
            { FieldName.Number, BinaryOperator.GreaterThan, SqlFieldName.NumberHigh },
            { FieldName.Number, BinaryOperator.GreaterThanOrEqual, SqlFieldName.NumberHigh },
            { FieldName.Number, BinaryOperator.LessThan, SqlFieldName.NumberLow },
            { FieldName.Number, BinaryOperator.LessThanOrEqual, SqlFieldName.NumberLow },
        };

        [Theory]
        [MemberData(nameof(Comparisons))]
        public void GivenNumericComparison_WhenExpanded_ThenTheRangeColumnIsASecondArm(FieldName field, BinaryOperator comparison, FieldName rangeField)
        {
            var predicate = Expression.SearchParameter(Parameter, new BinaryExpression(comparison, field, 1, 5.0m));

            var arms = NumericRangeRewriter.Instance.ExpandArms(predicate).ToArray();

            Assert.Equal(2, arms.Length);
            Assert.Same(predicate, arms[0]);
            var range = Assert.IsType<BinaryExpression>(arms[1].Expression);
            Assert.Equal(rangeField, range.FieldName);
            Assert.Equal(comparison, range.BinaryOperator);
            Assert.Equal(5.0m, range.Value);
            Assert.Equal(1, range.ComponentIndex);
        }

        [Fact]
        public void GivenSeveralComparisons_WhenExpanded_ThenOnlyNumericOnesMoveToTheRangeColumns()
        {
            var code = Expression.StringEquals(FieldName.QuantityCode, null, "mg", false);
            var predicate = Expression.SearchParameter(
                Parameter,
                Expression.And(Expression.GreaterThan(FieldName.Quantity, null, 5.0m), Expression.LessThan(FieldName.Quantity, null, 10.0m), code));

            var arms = NumericRangeRewriter.Instance.ExpandArms(predicate).ToArray();

            Assert.Equal(2, arms.Length);
            var range = Assert.IsType<MultiaryExpression>(arms[1].Expression);
            Assert.Equal(SqlFieldName.QuantityHigh, Assert.IsType<BinaryExpression>(range.Expressions[0]).FieldName);
            Assert.Equal(SqlFieldName.QuantityLow, Assert.IsType<BinaryExpression>(range.Expressions[1]).FieldName);
            Assert.Same(code, range.Expressions[2]);
        }

        [Fact]
        public void GivenPredicateWithoutNumericComparison_WhenExpanded_ThenItIsTheOnlyArm()
        {
            SearchParameterExpression[] unchanged =
            [
                Expression.SearchParameter(Parameter, Expression.GreaterThan(FieldName.DateTimeStart, null, DateTimeOffset.UnixEpoch)),
                Expression.SearchParameter(Parameter, Expression.StringEquals(FieldName.TokenCode, null, "code", false)),
            ];

            foreach (var predicate in unchanged)
            {
                Assert.Same(predicate, Assert.Single(NumericRangeRewriter.Instance.ExpandArms(predicate)));
            }
        }
    }
}
