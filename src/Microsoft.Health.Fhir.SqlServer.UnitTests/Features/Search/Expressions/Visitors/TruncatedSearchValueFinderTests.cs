// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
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
