// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class TruncatedSearchValueFinderTests : IClassFixture<ModelInfoProviderFixture>
    {
        private static readonly SearchParameterInfo Identifier = new SearchParameterInfo("identifier", "identifier", SearchParamType.Token, new Uri("http://hl7.org/fhir/SearchParameter/Patient-identifier"));

        private static readonly SearchParameterInfo ValueQuantity = new SearchParameterInfo("value-quantity", "value-quantity", SearchParamType.Quantity, new Uri("http://hl7.org/fhir/SearchParameter/Observation-value-quantity"));

        private static readonly SearchParameterInfo Subject = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"));

        private static readonly SearchParameterInfo CodeValueQuantity = new SearchParameterInfo("code-value-quantity", "code-value-quantity", SearchParamType.Composite, new Uri("http://hl7.org/fhir/SearchParameter/Observation-code-value-quantity"));

        private static readonly SearchParameterInfo Probability = new SearchParameterInfo("probability", "probability", SearchParamType.Number, new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-probability"));

        public static TheoryData<FieldName, SearchParameterInfo, int, bool> Boundaries => new TheoryData<FieldName, SearchParameterInfo, int, bool>
        {
            { FieldName.TokenSystem, Identifier, 254, false },
            { FieldName.TokenSystem, Identifier, 255, true },
            { FieldName.TokenSystem, Identifier, 256, true },
            { FieldName.TokenSystem, Identifier, 257, true },
            { FieldName.QuantitySystem, ValueQuantity, 254, false },
            { FieldName.QuantitySystem, ValueQuantity, 255, true },
            { FieldName.QuantityCode, ValueQuantity, 254, false },
            { FieldName.QuantityCode, ValueQuantity, 255, true },
            { FieldName.QuantityCode, ValueQuantity, 256, true },
            { FieldName.ReferenceBaseUri, Subject, 127, false },
            { FieldName.ReferenceBaseUri, Subject, 128, true },
            { FieldName.ReferenceBaseUri, Subject, 129, true },
        };

        [Theory]
        [MemberData(nameof(Boundaries))]
        public void GivenASearchValue_WhenVisited_ThenItIsFoundOnlyFromTheComparedLength(FieldName fieldName, SearchParameterInfo parameter, int length, bool expected)
        {
            // Arrange
            Expression expression = Expression.SearchParameter(parameter, Expression.StringEquals(fieldName, null, new string('a', length), false));

            // Act
            IReadOnlyCollection<string> codes = expression.AcceptVisitor(TruncatedSearchValueFinder.Instance, null);

            // Assert
            if (expected)
            {
                Assert.Equal(new[] { parameter.Code }, codes);
            }
            else
            {
                Assert.Null(codes);
            }
        }

        [Theory]
        [InlineData("é", 127, false)]
        [InlineData("é", 128, true)]
        [InlineData("€", 127, false)]
        [InlineData("€", 128, true)]
        [InlineData("\U0001F600", 63, false)]
        [InlineData("\U0001F600", 64, true)]
        public void GivenANonAsciiReferenceBaseUri_WhenVisited_ThenItIsFoundExactlyWhenItCanReachTheComparedBytes(string character, int repeat, bool expected)
        {
            // Arrange
            string value = string.Concat(Enumerable.Repeat(character, repeat));
            Expression expression = Expression.SearchParameter(Subject, Expression.StringEquals(FieldName.ReferenceBaseUri, null, value, false));

            // Act
            IReadOnlyCollection<string> codes = expression.AcceptVisitor(TruncatedSearchValueFinder.Instance, null);

            // Assert: each value exceeds 128 bytes in UTF-8, but BaseUri is stored in code page 1252, where it never takes
            // more bytes than UTF-16 code units, so a value that is not found cannot reach the compared width.
            Assert.True(Encoding.UTF8.GetByteCount(value) > 128);
            if (expected)
            {
                Assert.Equal(new[] { Subject.Code }, codes);
            }
            else
            {
                Assert.Null(codes);
                Assert.True(CodePagesEncodingProvider.Instance.GetEncoding(1252).GetByteCount(value) < 128);
            }
        }

        [Fact]
        public void GivenTheReferenceBaseUriColumns_ThenTheyAreSingleByteVarCharOfTheComparedWidth()
        {
            // The base URI checks count UTF-16 code units as an upper bound on stored bytes, which holds only for a
            // non-Unicode varchar in a single-byte (non-UTF8) collation. If this fails, those checks must measure bytes.
            foreach (var column in new[] { VLatest.ReferenceSearchParam.BaseUri, VLatest.ReferenceTokenCompositeSearchParam.BaseUri1 })
            {
                Assert.Equal(SqlDbType.VarChar, column.Metadata.SqlDbType);
                Assert.Equal(TruncatedSearchValueFinder.BaseUriComparedBytes, column.Metadata.MaxLength);
                Assert.Equal("Latin1_General_100_CS_AS", column.Collation);
            }
        }

        [Theory]
        [InlineData("1.5", false)]
        [InlineData("1.000000000000000001", false)]
        [InlineData("1.0000000000000000000", false)]
        [InlineData("1.0000000000000000003", true)]
        [InlineData("-0.00000000000000000005", true)]
        public void GivenANumberOrQuantityValue_WhenVisited_ThenItIsFoundOnlyWhenItNeedsMoreDecimalPlacesThanTheIndex(string value, bool expected)
        {
            // Arrange: parsing keeps the scale, so trailing zeros are kept as written.
            decimal number = decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
            var parameters = new[]
            {
                (ValueQuantity, Expression.GreaterThanOrEqual(FieldName.Quantity, null, number)),
                (Probability, Expression.LessThan(FieldName.Number, null, number)),
            };

            foreach ((SearchParameterInfo parameter, Expression valueExpression) in parameters)
            {
                // Act
                IReadOnlyCollection<string> codes = Expression.SearchParameter(parameter, valueExpression).AcceptVisitor(TruncatedSearchValueFinder.Instance, null);

                // Assert
                if (expected)
                {
                    Assert.Equal(new[] { parameter.Code }, codes);
                }
                else
                {
                    Assert.Null(codes);
                }
            }
        }

        [Fact]
        public void GivenAnEqualityRangeImpliedByA19DecimalPlaceValue_WhenVisited_ThenTheParameterIsFound()
        {
            // Arrange: "eq1.0000000000000000000" searches the range 1 +/- 0.00000000000000000005, whose bounds need 20 decimal places.
            Expression expression = Expression.SearchParameter(
                ValueQuantity,
                Expression.And(
                    Expression.GreaterThanOrEqual(FieldName.Quantity, null, 0.99999999999999999995m),
                    Expression.LessThanOrEqual(FieldName.Quantity, null, 1.00000000000000000005m)));

            // Act
            IReadOnlyCollection<string> codes = expression.AcceptVisitor(TruncatedSearchValueFinder.Instance, null);

            // Assert
            Assert.Equal(new[] { ValueQuantity.Code }, codes);
        }

        [Fact]
        public void GivenAPreciseQuantityInACompositeComponent_WhenVisited_ThenTheCompositeParameterIsFound()
        {
            // Arrange
            Expression expression = Expression.SearchParameter(
                CodeValueQuantity,
                Expression.And(
                    Expression.StringEquals(FieldName.TokenCode, 0, "code", false),
                    Expression.GreaterThan(FieldName.Quantity, 1, 1.0000000000000000003m)));

            // Act
            IReadOnlyCollection<string> codes = expression.AcceptVisitor(TruncatedSearchValueFinder.Instance, null);

            // Assert
            Assert.Equal(new[] { "code-value-quantity" }, codes);
        }

        [Fact]
        public void GivenTheNumberAndQuantityValueColumns_ThenTheyStoreTheIndexedDecimalPlaces()
        {
            // The decimal checks assume every number and quantity value column has the same scale.
            foreach (var metadata in new[] { VLatest.QuantitySearchParam.SingleValue.Metadata, VLatest.QuantitySearchParam.LowValue.Metadata, VLatest.QuantitySearchParam.HighValue.Metadata, VLatest.NumberSearchParam.SingleValue.Metadata, VLatest.NumberSearchParam.LowValue.Metadata, VLatest.NumberSearchParam.HighValue.Metadata })
            {
                Assert.Equal(TruncatedSearchValueFinder.DecimalScale, metadata.Scale);
            }

            Assert.Equal(18, TruncatedSearchValueFinder.DecimalScale);
        }

        [Fact]
        public void GivenALongTokenCode_WhenVisited_ThenNothingIsFound()
        {
            // Arrange
            Expression expression = Expression.SearchParameter(Identifier, Expression.StringEquals(FieldName.TokenCode, null, new string('a', 1000), false));

            // Act
            IReadOnlyCollection<string> codes = expression.AcceptVisitor(TruncatedSearchValueFinder.Instance, null);

            // Assert
            Assert.Null(codes);
        }

        [Fact]
        public void GivenALongSystemInACompositeComponent_WhenVisited_ThenTheCompositeParameterIsFound()
        {
            // Arrange
            Expression expression = Expression.SearchParameter(
                CodeValueQuantity,
                Expression.And(
                    Expression.StringEquals(FieldName.TokenSystem, 0, new string('a', 300), false),
                    Expression.StringEquals(FieldName.TokenCode, 0, "code", false),
                    Expression.StringEquals(FieldName.QuantityCode, 1, "mg", false)));

            // Act
            IReadOnlyCollection<string> codes = expression.AcceptVisitor(TruncatedSearchValueFinder.Instance, null);

            // Assert
            Assert.Equal(new[] { "code-value-quantity" }, codes);
        }

        [Fact]
        public void GivenLongValuesInAScopeUnionAndAChain_WhenVisited_ThenEachParameterIsFoundOnce()
        {
            // Arrange: SMART scope restrictions are combined with the query as unions of search parameter expressions.
            Expression longIdentifier = Expression.SearchParameter(Identifier, Expression.StringEquals(FieldName.TokenSystem, null, new string('a', 255), false));
            Expression expression = Expression.And(
                Expression.Union(UnionOperator.All, new[] { longIdentifier, longIdentifier }),
                Expression.Chained(
                    new[] { "Observation" },
                    Subject,
                    new[] { "Patient" },
                    false,
                    Expression.SearchParameter(Subject, Expression.StringEquals(FieldName.ReferenceBaseUri, null, new string('b', 128), false))));

            // Act
            IReadOnlyCollection<string> codes = expression.AcceptVisitor(TruncatedSearchValueFinder.Instance, null);

            // Assert
            var sorted = new List<string>(codes);
            sorted.Sort(StringComparer.Ordinal);
            Assert.Equal(new[] { "identifier", "subject" }, sorted);
        }
    }
}
