// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.ValueSets;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

/// <summary>
/// Tests for the CTE that each table expression restricts once a union has added CTEs of its own.
/// </summary>
public partial class SqlQueryGeneratorTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void GivenSmartScopeUnionAndFilter_WhenLaterNumericPredicateIsSplit_ThenEveryCteRestrictsTheCteBeforeIt(int scopeCount)
    {
        // Arrange - RiskAssessment?method=m&probability=gt0.5 under filtered scopes; the numeric predicate is split into Normal + Concatenation.
        var statusUrl = new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-status");
        var methodUrl = new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-method");
        var probabilityUrl = new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-probability");
        var status = new SearchParameterInfo("status", "status", SearchParamType.Token, statusUrl, null, "RiskAssessment.status", ["RiskAssessment"]);
        var method = new SearchParameterInfo("method", "method", SearchParamType.Token, methodUrl, null, "RiskAssessment.method", ["RiskAssessment"]);
        var probability = new SearchParameterInfo("probability", "probability", SearchParamType.Number, probabilityUrl, null, "RiskAssessment.prediction.probability", ["RiskAssessment"]);

        UnionExpression smartUnion = Expression.Union(
            UnionOperator.All,
            Enumerable.Range(0, scopeCount)
                .Select(i => (Expression)CreateSmartScopeAnd(Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, $"status{i}", false))))
                .ToList());
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(
                    TokenQueryGenerator.Instance,
                    Expression.SearchParameter(method, Expression.StringEquals(FieldName.TokenCode, null, "m", false)),
                    SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(
                    NumberQueryGenerator.Instance,
                    Expression.SearchParameter(probability, Expression.GreaterThan(FieldName.Number, null, 0.5m)),
                    SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(
                    NumberQueryGenerator.Instance,
                    Expression.SearchParameter(probability, Expression.GreaterThan(SqlFieldName.NumberHigh, null, 0.5m)),
                    SearchParamTableExpressionKind.Concatenation),
            ],
            []);

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(statusUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(methodUrl).Returns((short)41);
        _fhirModel.GetSearchParamId(probabilityUrl).Returns((short)43);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, new SearchOptions { Sort = [], CountOnly = true, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert - the scopes are aggregated in cte{scopeCount}; the method filter follows it and both numeric branches follow the method filter.
        string generatedSql = _strBuilder.ToString();
        Match methodInput = Regex.Match(generatedSql, @"FROM dbo\.TokenSearchParam\s+WHERE EXISTS \(SELECT \* FROM (cte\d+) WHERE");
        MatchCollection numberInputs = Regex.Matches(generatedSql, @"FROM dbo\.NumberSearchParam\s+WHERE EXISTS \(SELECT \* FROM (cte\d+) WHERE");
        Assert.Equal($"cte{scopeCount}", methodInput.Groups[1].Value);
        Assert.Equal(2, numberInputs.Count);
        Assert.All(numberInputs, numberInput => Assert.Equal($"cte{scopeCount + 1}", numberInput.Groups[1].Value));
    }

    [Fact]
    public void GivenSmartScopeUnionWithSortAndInclude_WhenSqlGenerated_ThenScopeUnionRepeatedForIncludesMatchesTheFirstStatement()
    {
        // Arrange - Observation?_sort=-date&_include=Observation:subject under a scope with two search parameters (status=final&category=lab).
        var statusUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-status");
        var categoryUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-category");
        var dateUrl = new Uri("http://hl7.org/fhir/SearchParameter/clinical-date");
        var subjectUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var status = new SearchParameterInfo("status", "status", SearchParamType.Token, statusUrl, null, "Observation.status", ["Observation"]);
        var category = new SearchParameterInfo("category", "category", SearchParamType.Token, categoryUrl, null, "Observation.category", ["Observation"]);
        var date = new SearchParameterInfo("date", "date", SearchParamType.Date, dateUrl, null, "Observation.effective", ["Observation"]);
        var subject = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, subjectUrl, null, "Observation.subject", ["Patient"]);

        MultiaryExpression statusAnd = Expression.And(Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false)));
        statusAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        MultiaryExpression categoryAnd = Expression.And(Expression.SearchParameter(category, Expression.StringEquals(FieldName.TokenCode, null, "lab", false)));
        categoryAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        MultiaryExpression scope = Expression.And(statusAnd, categoryAnd);
        scope.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        UnionExpression smartUnion = Expression.Union(UnionOperator.All, [scope]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        var include = new IncludeExpression(["Observation"], subject, "Observation", "Patient", null, false, false, false);
        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(DateTimeQueryGenerator.Instance, new SortExpression(date), SearchParamTableExpressionKind.Sort),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.Top),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, include, SearchParamTableExpressionKind.Include),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeLimit),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeUnionAll),
            ],
            []);
        SearchOptions searchOptions = new()
        {
            IncludeCount = 1,
            MaxItemCount = 10,
            Sort = [(date, SortOrder.Descending)],
            ResourceVersionTypes = ResourceVersionType.Latest,
        };

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(statusUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(categoryUrl).Returns((short)41);
        _fhirModel.GetSearchParamId(dateUrl).Returns((short)42);
        _fhirModel.GetSearchParamId(subjectUrl).Returns((short)43);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        // Assert - the include statement cannot read the CTEs of the first statement, so it starts with the same scope CTEs.
        string[] statements = _strBuilder.ToString().Split(";WITH");
        Assert.Equal(3, statements.Length);
        string repeatedScope = statements[2][..statements[2].IndexOf($"{Environment.NewLine},cte", StringComparison.Ordinal)];
        Assert.StartsWith(repeatedScope, statements[1], StringComparison.Ordinal);
    }

    [Fact]
    public void GivenSmartScopeUnionWithEightQuantityComparisons_WhenRewrittenAndGenerated_ThenCteCountIsLinearAndCoversSingleAndRangeColumns()
    {
        // Arrange - 8 quantity comparisons in a single SMART scope leg.
        var quantityUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-value-quantity");
        var quantity = new SearchParameterInfo("value-quantity", "value-quantity", SearchParamType.Quantity, quantityUrl, null, "Observation.value", ["Observation"]);
        var comparisons = Enumerable.Range(1, 8)
            .Select(i =>
            {
                Expression comparison = i % 2 == 1
                    ? Expression.GreaterThan(FieldName.Quantity, null, (decimal)i)
                    : Expression.LessThan(FieldName.Quantity, null, (decimal)(i + 10));
                return (Expression)Expression.SearchParameter(quantity, comparison);
            })
            .ToList();

        MultiaryExpression scopeParameters = Expression.And(comparisons);
        scopeParameters.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        MultiaryExpression scope = Expression.And(scopeParameters);
        scope.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        UnionExpression smartUnion = Expression.Union(UnionOperator.All, [scope]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        SqlRootExpression raw = new(
            [
                new SearchParamTableExpression(QuantityQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
            ],
            []);
        var afterNumeric = (SqlRootExpression)raw.AcceptVisitor(NumericRangeRewriter.Instance);
        var searchOptions = new SearchOptions { MaxItemCount = 10, Sort = [], ResourceVersionTypes = ResourceVersionType.Latest };
        var rewritten = (SqlRootExpression)afterNumeric.AcceptVisitor(TopRewriter.Instance, searchOptions);

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(quantityUrl).Returns((short)50);

        // Act
        _queryGenerator.VisitSqlRoot(rewritten, searchOptions);

        // Assert - 16 leg CTEs (2 per comparison) + 1 union aggregate + 1 Top = 18 CTEs total (linear O(k), not 2^8 = 256 legs / 2,050 CTEs).
        string sql = _strBuilder.ToString();
        int cteCount = Regex.Matches(sql, @"\bcte\d+ AS\b").Count;
        Assert.Equal(18, cteCount);
        Assert.Equal(8, Regex.Matches(sql, @"\bUNION ALL\b").Count);
        Assert.Contains("SingleValue >", sql, StringComparison.Ordinal);
        Assert.Contains("HighValue >", sql, StringComparison.Ordinal);
        Assert.Contains("SingleValue <", sql, StringComparison.Ordinal);
        Assert.Contains("LowValue <", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void GivenChainedNotExpressionWithSort_WhenSqlGenerated_ThenUsesNotExistsAntiJoinOnChainTargetAndPreservesSortValue()
    {
        // Arrange - Observation?subject:Patient.identifier:not=x&_sort=-date after ChainFlatteningRewriter + NotExpressionRewriter.
        var subjectUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var identifierUrl = new Uri("http://hl7.org/fhir/SearchParameter/Patient-identifier");
        var dateUrl = new Uri("http://hl7.org/fhir/SearchParameter/clinical-date");
        var subject = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, subjectUrl, null, "Observation.subject", ["Patient"]);
        var identifier = new SearchParameterInfo("identifier", "identifier", SearchParamType.Token, identifierUrl, null, "Patient.identifier", ["Patient"]);
        var date = new SearchParameterInfo("date", "date", SearchParamType.Date, dateUrl, null, "Observation.effective", ["Observation"]);

        var chainLink = new SqlChainLinkExpression(["Observation"], subject, ["Patient"], reversed: false);
        var targetNotExists = new SearchParamTableExpression(
            TokenQueryGenerator.Instance,
            Expression.SearchParameter(identifier, Expression.StringEquals(FieldName.TokenCode, null, "x", false)),
            SearchParamTableExpressionKind.NotExists,
            chainLevel: 1);

        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(ChainLinkQueryGenerator.Instance, chainLink, SearchParamTableExpressionKind.Chain, chainLevel: 1),
                targetNotExists,
                new SearchParamTableExpression(DateTimeQueryGenerator.Instance, new SortExpression(date), SearchParamTableExpressionKind.Sort),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.Top),
            ],
            []);

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(subjectUrl).Returns((short)43);
        _fhirModel.GetSearchParamId(identifierUrl).Returns((short)44);
        _fhirModel.GetSearchParamId(dateUrl).Returns((short)42);

        // Act
        _queryGenerator.VisitSqlRoot(
            sqlExpression,
            new SearchOptions { MaxItemCount = 10, Sort = [(date, SortOrder.Descending)], ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert - target negation uses anti-join on (T2, Sid2) so mixed-value {x, y} targets are excluded and absent {} targets are kept.
        string sql = _strBuilder.ToString();
        Assert.Contains("SELECT T1, Sid1, T2, Sid2", sql, StringComparison.Ordinal);
        Assert.Contains("WHERE NOT EXISTS", sql, StringComparison.Ordinal);
        Assert.Contains("ResourceTypeId = cte0.T2 AND ResourceSurrogateId = cte0.Sid2", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("NOT (Code =", sql, StringComparison.Ordinal);
        Assert.Contains("SortValue", sql, StringComparison.Ordinal);
    }
}
