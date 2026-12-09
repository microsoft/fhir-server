// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Health.Fhir.Core.Features.Persistence;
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
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class TokenCodeCharacterValidationRewriterTests
    {
        private static readonly SearchParameterInfo CodeSearchParam = new SearchParameterInfo(
            name: "code",
            code: "code",
            searchParamType: SearchParamType.Token,
            url: new Uri("http://hl7.org/fhir/SearchParameter/clinical-code"));

        [Theory]
        [InlineData("頭暈")]
        [InlineData("abc頭")]
        [InlineData("Ω")]
        [InlineData("\U0001F600")]
        public void GivenSmartScopeTokenCodeOutsideWindows1252_WhenVisited_ThenThrowsBadRequest(string code)
        {
            // Arrange
            SqlRootExpression sqlRoot = CreateSmartScopeRoot(Expression.StringEquals(FieldName.TokenCode, null, code, false));

            // Act
            var exception = Assert.Throws<BadRequestException>(() => TokenCodeCharacterValidationRewriter.Instance.VisitSqlRoot(sqlRoot, default));

            // Assert
            Assert.Contains("'code'", exception.Message);
        }

        [Theory]
        [InlineData("8867-4")]
        [InlineData("café")]
        [InlineData("€™")]
        [InlineData("?")]
        public void GivenSmartScopeTokenCodeWithinWindows1252_WhenVisited_ThenReturnsUnchanged(string code)
        {
            // Arrange
            SqlRootExpression sqlRoot = CreateSmartScopeRoot(Expression.StringEquals(FieldName.TokenCode, null, code, false));

            // Act
            Expression result = TokenCodeCharacterValidationRewriter.Instance.VisitSqlRoot(sqlRoot, default);

            // Assert
            Assert.Same(sqlRoot, result);
        }

        [Fact]
        public void GivenSmartScopeCompositeTokenCodeComponentOutsideWindows1252_WhenVisited_ThenThrowsBadRequest()
        {
            // Arrange
            SqlRootExpression sqlRoot = CreateSmartScopeRoot(Expression.And(
                Expression.StringEquals(FieldName.TokenCode, 0, "8867-4", false),
                Expression.StringEquals(FieldName.TokenCode, 1, "流產", false)));

            // Act & Assert
            Assert.Throws<BadRequestException>(() => TokenCodeCharacterValidationRewriter.Instance.VisitSqlRoot(sqlRoot, default));
        }

        [Fact]
        public void GivenSmartScopeNonTokenCodeFieldOutsideWindows1252_WhenVisited_ThenReturnsUnchanged()
        {
            // Arrange
            SqlRootExpression sqlRoot = CreateSmartScopeRoot(Expression.StringEquals(FieldName.TokenSystem, null, "頭暈", false));

            // Act
            Expression result = TokenCodeCharacterValidationRewriter.Instance.VisitSqlRoot(sqlRoot, default);

            // Assert
            Assert.Same(sqlRoot, result);
        }

        [Theory]
        [InlineData("頭暈")]
        [InlineData("Ω")]
        public void GivenNonSmartScopeTokenCodeOutsideWindows1252_WhenVisited_ThenReturnsUnchanged(string code)
        {
            // Arrange
            SqlRootExpression sqlRoot = CreateRoot(new SearchParameterExpression(CodeSearchParam, Expression.StringEquals(FieldName.TokenCode, null, code, false)));

            // Act
            Expression result = TokenCodeCharacterValidationRewriter.Instance.VisitSqlRoot(sqlRoot, default);

            // Assert
            Assert.Same(sqlRoot, result);
        }

        [Fact]
        public void GivenUnflaggedUnionWithTokenCodeOutsideWindows1252_WhenVisited_ThenReturnsUnchanged()
        {
            // Arrange
            SqlRootExpression sqlRoot = CreateRoot(Expression.Union(
                UnionOperator.All,
                new[] { Expression.And(new SearchParameterExpression(CodeSearchParam, Expression.StringEquals(FieldName.TokenCode, null, "頭暈", false))) }));

            // Act
            Expression result = TokenCodeCharacterValidationRewriter.Instance.VisitSqlRoot(sqlRoot, default);

            // Assert
            Assert.Same(sqlRoot, result);
        }

        [Fact]
        public void GivenFlaggedScopeAndExpression_WhenTokenCodeOutsideWindows1252_ThenThrowsBadRequest()
        {
            // Arrange
            MultiaryExpression scope = Expression.And(new SearchParameterExpression(CodeSearchParam, Expression.StringEquals(FieldName.TokenCode, null, "頭暈", false)));
            scope.IsSmartV2UnionExpressionForScopesSearchParameters = true;
            SqlRootExpression sqlRoot = CreateRoot(scope);

            // Act & Assert
            Assert.Throws<BadRequestException>(() => TokenCodeCharacterValidationRewriter.Instance.VisitSqlRoot(sqlRoot, default));
        }

        private static SqlRootExpression CreateSmartScopeRoot(Expression predicate)
        {
            UnionExpression scopes = Expression.Union(
                UnionOperator.All,
                new[] { Expression.And(new SearchParameterExpression(CodeSearchParam, predicate)) });
            scopes.IsSmartV2UnionExpressionForScopesSearchParameters = true;

            return CreateRoot(scopes);
        }

        private static SqlRootExpression CreateRoot(Expression predicate)
        {
            return SqlRootExpression.WithSearchParamTableExpressions(
                new SearchParamTableExpression(null, predicate, SearchParamTableExpressionKind.Normal));
        }
    }
}
