// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors
{
    /// <summary>
    /// A string value longer than the Text column is stored in full in TextOverflow, so the predicate has to read both.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class StringOverflowRewriterTests
    {
        // VLatest.StringSearchParam.Text.Metadata.MaxLength
        private const int MaxTextLength = 256;

        private static readonly SearchParameterInfo StringSearchParam = new("name", "name", SearchParamType.String, new Uri("http://hl7.org/fhir/SearchParameter/Patient-name"));
        private static readonly SearchParameterInfo TokenSearchParam = new("status", "status", SearchParamType.Token, new Uri("http://hl7.org/fhir/SearchParameter/Patient-status"));

        [Theory]
        [InlineData(StringOperator.Equals, 4)]
        [InlineData(StringOperator.Equals, MaxTextLength)]
        [InlineData(StringOperator.StartsWith, 4)]
        [InlineData(StringOperator.StartsWith, MaxTextLength)]
        public void GivenValueThatFitsTheTextColumn_WhenRewritten_ThenThePredicateIsUnchanged(StringOperator stringOperator, int length)
        {
            var predicate = Expression.SearchParameter(StringSearchParam, new StringExpression(stringOperator, FieldName.String, null, new string('a', length), false));

            Assert.Same(predicate, Rewrite(predicate));
        }

        [Theory]
        [InlineData(StringOperator.Equals, false, null)]
        [InlineData(StringOperator.Equals, true, null)]
        [InlineData(StringOperator.Equals, false, 2)]
        [InlineData(StringOperator.StartsWith, false, null)]
        [InlineData(StringOperator.StartsWith, true, 1)]
        public void GivenValueLongerThanTheTextColumn_WhenRewritten_ThenThePrefixSeeksAndTheOverflowDecides(StringOperator stringOperator, bool ignoreCase, int? componentIndex)
        {
            var longValue = new string('a', MaxTextLength + 1);
            var predicate = Expression.SearchParameter(StringSearchParam, new StringExpression(stringOperator, FieldName.String, componentIndex, longValue, ignoreCase));

            var both = Assert.IsType<MultiaryExpression>(Rewrite(predicate).Expression);

            Assert.Equal(MultiaryOperator.And, both.MultiaryOperation);
            Assert.Equal(2, both.Expressions.Count);
            AssertString(both.Expressions[0], FieldName.String, stringOperator, longValue[..MaxTextLength], ignoreCase, componentIndex);
            AssertString(both.Expressions[1], SqlFieldName.TextOverflow, stringOperator, longValue, ignoreCase, componentIndex);
        }

        [Theory]
        [InlineData(4)]
        [InlineData(MaxTextLength + 44)]
        public void GivenContains_WhenRewritten_ThenEitherColumnCanMatchTheSameValue(int length)
        {
            var value = new string('a', length);
            var original = new StringExpression(StringOperator.Contains, FieldName.String, 1, value, true);

            var either = Assert.IsType<MultiaryExpression>(Rewrite(Expression.SearchParameter(StringSearchParam, original)).Expression);

            Assert.Equal(MultiaryOperator.Or, either.MultiaryOperation);
            Assert.Equal(2, either.Expressions.Count);
            Assert.Same(original, either.Expressions[0]);
            AssertString(either.Expressions[1], SqlFieldName.TextOverflow, StringOperator.Contains, value, true, 1);
        }

        [Fact]
        public void GivenPredicateThatIsNotAStringValue_WhenRewritten_ThenItIsUnchanged()
        {
            var longValue = new string('a', MaxTextLength + 1);
            SearchParameterExpression[] unchanged =
            [
                Expression.SearchParameter(TokenSearchParam, Expression.StringEquals(FieldName.String, null, longValue, false)),
                Expression.SearchParameter(StringSearchParam, Expression.StringEquals(FieldName.TokenCode, null, longValue, false)),
                Expression.SearchParameter(StringSearchParam, Expression.GreaterThan(FieldName.Number, null, 5)),
            ];

            foreach (var predicate in unchanged)
            {
                Assert.Same(predicate, Rewrite(predicate));
            }
        }

        [Fact]
        public void GivenSeveralStringValues_WhenRewritten_ThenOnlyTheLongOneChanges()
        {
            var shortValue = Expression.StringEquals(FieldName.String, null, "John", false);
            var longValue = Expression.StringEquals(FieldName.String, null, new string('a', MaxTextLength + 1), false);

            var rewritten = Assert.IsType<MultiaryExpression>(Rewrite(Expression.SearchParameter(StringSearchParam, Expression.Or(shortValue, longValue))).Expression);

            Assert.Same(shortValue, rewritten.Expressions[0]);
            Assert.Equal(MultiaryOperator.And, Assert.IsType<MultiaryExpression>(rewritten.Expressions[1]).MultiaryOperation);
        }

        [Theory]
        [InlineData(StringOperator.EndsWith)]
        [InlineData(StringOperator.NotStartsWith)]
        [InlineData(StringOperator.NotContains)]
        [InlineData(StringOperator.NotEndsWith)]
        public void GivenOperatorWithoutAnOverflowForm_WhenRewritten_ThenItIsRejected(StringOperator unsupportedOperator)
        {
            var predicate = Expression.SearchParameter(StringSearchParam, new StringExpression(unsupportedOperator, FieldName.String, null, "value", false));

            Assert.Throws<InvalidOperationException>(() => Rewrite(predicate));
        }

        private static SearchParameterExpression Rewrite(SearchParameterExpression predicate) =>
            Assert.IsType<SearchParameterExpression>(predicate.AcceptVisitor(StringOverflowRewriter.Instance, null));

        private static void AssertString(Expression expression, FieldName field, StringOperator stringOperator, string value, bool ignoreCase, int? componentIndex)
        {
            var text = Assert.IsType<StringExpression>(expression);
            Assert.Equal(field, text.FieldName);
            Assert.Equal(stringOperator, text.StringOperator);
            Assert.Equal(value, text.Value);
            Assert.Equal(ignoreCase, text.IgnoreCase);
            Assert.Equal(componentIndex, text.ComponentIndex);
        }
    }
}
