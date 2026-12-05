// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Features.Search.SemanticSearch;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.ValueSets;
using NSubstitute;
using Xunit;
using SqlParameter = Microsoft.Data.SqlClient.SqlParameter;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

/// <summary>
/// Exact and approximate vector search SQL emitted through <see cref="SemanticSearchSqlWriter"/>.
/// </summary>
public partial class SqlQueryGeneratorTests
{
    [Fact]
    public void GivenPreparedVectorQueryAndStructuredCandidates_WhenSqlGenerated_ThenRanksBeforePagination()
    {
        // Arrange
        var vectorSearchParameter = new SearchParameterInfo(
            name: "SemanticText",
            code: "semantic-text",
            searchParamType: SearchParamType.Special,
            url: new Uri("https://example.org/fhir/SearchParameter/semantic-text"));
        _fhirModel.GetSearchParamId(vectorSearchParameter.Url).Returns((short)71);

        Expression predicate = Expression.And(
            [new SearchParameterExpression(
                new SearchParameterInfo("_type", "_type"),
                new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false))]);
        var sqlExpression = new SqlRootExpression(
            [new SearchParamTableExpression(null, predicate, SearchParamTableExpressionKind.All)],
            new List<SearchParameterExpressionBase>());
        var searchOptions = new SqlSearchOptions(new SearchOptions
        {
            MaxItemCount = 10,
            SearchParameters = Array.Empty<SearchParameterInfo>(),
            UnsupportedSearchParams = Array.Empty<Tuple<string, string>>(),
            Sort = Array.Empty<(SearchParameterInfo, SortOrder)>(),
            ResourceVersionTypes = ResourceVersionType.Latest,
        })
        {
            PreparedVectorQuery = new PreparedVectorSearchQuery(
                vectorSearchParameter,
                embeddingModelId: 3,
                Enumerable.Repeat(0.25f, VectorSearchConfiguration.SupportedDimensions).ToArray(),
                minimumScore: 0.65m),
        };

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);
        string generatedSql = _strBuilder.ToString();

        // Assert
        int candidateJoinIndex = generatedSql.IndexOf("JOIN cte0", StringComparison.Ordinal);
        int vectorApplyIndex = generatedSql.IndexOf("CROSS APPLY", StringComparison.Ordinal);

        Assert.True(candidateJoinIndex >= 0, generatedSql);
        Assert.True(vectorApplyIndex > candidateJoinIndex, generatedSql);
        Assert.Contains("SELECT TOP (", generatedSql, StringComparison.Ordinal);
        Assert.Contains("dbo.VectorSearchParam", generatedSql, StringComparison.Ordinal);
        Assert.Contains("VECTOR_DISTANCE(", generatedSql, StringComparison.Ordinal);
        Assert.Contains("AS VECTOR(1536)", generatedSql, StringComparison.Ordinal);
        Assert.Contains("semantic.SemanticDistance", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("SemanticEvidence", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("FOR JSON PATH", generatedSql, StringComparison.Ordinal);
        Assert.Contains("AND v.SearchParamId =", generatedSql, StringComparison.Ordinal);
        Assert.Contains("))) <= ", generatedSql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY SemanticDistance ASC", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("[0.25,0.25", generatedSql, StringComparison.Ordinal);

        // The Top CTE that normally carries IsMatch/IsPartial is suppressed for vector search,
        // so the outer projection must emit constant match bits instead of reading them from the last CTE.
        Assert.Contains("CAST(1 AS bit) AS IsMatch", generatedSql, StringComparison.Ordinal);
        Assert.Contains("CAST(0 AS bit) AS IsPartial", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("CAST(IsMatch AS bit)", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("CAST(IsPartial AS bit)", generatedSql, StringComparison.Ordinal);
    }

    [Fact]
    public void GivenPreparedVectorQueryAndScoreSort_WhenSqlGenerated_ThenRanksByDistanceWithoutSortValueLookup()
    {
        // Arrange
        var vectorSearchParameter = new SearchParameterInfo(
            name: "SemanticText",
            code: "semantic-text",
            searchParamType: SearchParamType.Special,
            url: new Uri("https://example.org/fhir/SearchParameter/semantic-text"));
        _fhirModel.GetSearchParamId(vectorSearchParameter.Url).Returns((short)71);
        Expression predicate = Expression.And(
            [new SearchParameterExpression(
                new SearchParameterInfo("_type", "_type"),
                new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false))]);
        var sqlExpression = new SqlRootExpression(
            [new SearchParamTableExpression(null, predicate, SearchParamTableExpressionKind.All)],
            new List<SearchParameterExpressionBase>());
        var searchOptions = CreateVectorSearchOptions(
            vectorSearchParameter,
            [
                (SearchParameterInfo.ScoreSearchParameter, SortOrder.Ascending),
                (SearchParameterInfo.ResourceTypeSearchParameter, SortOrder.Ascending),
                (new SearchParameterInfo(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated), SortOrder.Ascending),
            ]);

        // Act
        Expression rewritten = new SortRewriter(_queryGeneratorFactory).VisitSqlRoot(sqlExpression, searchOptions);
        _queryGenerator.VisitSqlRoot((SqlRootExpression)rewritten, searchOptions);
        string generatedSql = _strBuilder.ToString();

        // Assert
        Assert.Same(sqlExpression, rewritten);
        Assert.Contains("ORDER BY SemanticDistance ASC", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("SortValue", generatedSql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivenPreparedVectorQuery_WhenSqlGenerated_ThenSemanticContinuationIsAppliedOnlyWhenPresent(bool hasContinuation)
    {
        // Arrange
        var vectorSearchParameter = new SearchParameterInfo(
            name: "SemanticText",
            code: "semantic-text",
            searchParamType: SearchParamType.Special,
            url: new Uri("https://example.org/fhir/SearchParameter/semantic-text"));
        _fhirModel.GetSearchParamId(vectorSearchParameter.Url).Returns((short)71);
        Expression predicate = Expression.And(
            [new SearchParameterExpression(
                new SearchParameterInfo("_type", "_type"),
                new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false))]);
        var sqlExpression = new SqlRootExpression(
            [new SearchParamTableExpression(null, predicate, SearchParamTableExpressionKind.All)],
            new List<SearchParameterExpressionBase>());
        var searchOptions = CreateVectorSearchOptions(
            vectorSearchParameter,
            [(SearchParameterInfo.ScoreSearchParameter, SortOrder.Ascending)]);
        if (hasContinuation)
        {
            Assert.True(SemanticSearchContinuationToken.TryCreate(0.125, 103, 12345, out SemanticSearchContinuationToken continuationToken));
            searchOptions.SemanticContinuationToken = continuationToken;
        }

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);
        string generatedSql = _strBuilder.ToString();

        // Assert
        Assert.Contains("ORDER BY SemanticDistance ASC", generatedSql, StringComparison.Ordinal);
        if (hasContinuation)
        {
            SqlParameter distanceParameter = Assert.Single(
                _sqlParameters.Cast<SqlParameter>(), parameter => parameter.Value is double value && Math.Abs(value - 0.125) < 1e-12);
            SqlParameter resourceTypeParameter = Assert.Single(
                _sqlParameters.Cast<SqlParameter>(), parameter => parameter.Value is short value && value == 103);
            SqlParameter surrogateIdParameter = Assert.Single(
                _sqlParameters.Cast<SqlParameter>(), parameter => parameter.Value is long value && value == 12345L);

            Assert.Contains($"semantic.SemanticDistance > {distanceParameter.ParameterName}", generatedSql, StringComparison.Ordinal);
            Assert.Contains($"semantic.SemanticDistance = {distanceParameter.ParameterName}", generatedSql, StringComparison.Ordinal);
            Assert.Contains($"ResourceTypeId > {resourceTypeParameter.ParameterName}", generatedSql, StringComparison.Ordinal);
            Assert.Contains($"ResourceTypeId = {resourceTypeParameter.ParameterName}", generatedSql, StringComparison.Ordinal);
            Assert.Contains($"ResourceSurrogateId > {surrogateIdParameter.ParameterName}", generatedSql, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("semantic.SemanticDistance >", generatedSql, StringComparison.Ordinal);
            Assert.DoesNotContain("semantic.SemanticDistance =", generatedSql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GivenPreparedVectorQueryAndLastUpdatedSort_WhenSqlGenerated_ThenRequestedSortOverridesRelevanceOrder()
    {
        // Arrange
        var vectorSearchParameter = new SearchParameterInfo(
            name: "SemanticText",
            code: "semantic-text",
            searchParamType: SearchParamType.Special,
            url: new Uri("https://example.org/fhir/SearchParameter/semantic-text"));
        _fhirModel.GetSearchParamId(vectorSearchParameter.Url).Returns((short)71);

        Expression predicate = Expression.And(
            [new SearchParameterExpression(
                new SearchParameterInfo("_type", "_type"),
                new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false))]);
        var sqlExpression = new SqlRootExpression(
            [new SearchParamTableExpression(null, predicate, SearchParamTableExpressionKind.All)],
            new List<SearchParameterExpressionBase>());
        var searchOptions = CreateVectorSearchOptions(
            vectorSearchParameter,
            [(new SearchParameterInfo(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated), SortOrder.Descending)]);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);
        string generatedSql = _strBuilder.ToString();

        // Assert
        Assert.Contains("ResourceSurrogateId DESC", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY SemanticDistance ASC", generatedSql, StringComparison.Ordinal);
        Assert.Contains("semantic.SemanticDistance", generatedSql, StringComparison.Ordinal);
    }

    [Fact]
    public void GivenPreparedVectorQueryAndDateSort_WhenSqlGenerated_ThenRequestedSortOverridesRelevanceOrder()
    {
        // Arrange
        var vectorSearchParameter = new SearchParameterInfo(
            name: "SemanticText",
            code: "semantic-text",
            searchParamType: SearchParamType.Special,
            url: new Uri("https://example.org/fhir/SearchParameter/semantic-text"));
        var dateSortParameter = new SearchParameterInfo(
            name: "date",
            code: "date",
            searchParamType: SearchParamType.Date,
            url: new Uri("https://example.org/fhir/SearchParameter/date"));
        _fhirModel.GetSearchParamId(vectorSearchParameter.Url).Returns((short)71);
        _fhirModel.GetSearchParamId(dateSortParameter.Url).Returns((short)72);

        Expression predicate = Expression.And(
            [new SearchParameterExpression(
                new SearchParameterInfo("_type", "_type"),
                new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false))]);
        var sqlExpression = new SqlRootExpression(
            [new SearchParamTableExpression(null, predicate, SearchParamTableExpressionKind.All)],
            new List<SearchParameterExpressionBase>());
        var searchOptions = CreateVectorSearchOptions(vectorSearchParameter, [(dateSortParameter, SortOrder.Descending)]);
        sqlExpression = (SqlRootExpression)new SortRewriter(_queryGeneratorFactory).VisitSqlRoot(sqlExpression, searchOptions);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);
        string generatedSql = _strBuilder.ToString();

        // Assert
        Assert.Contains("SortValue DESC", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY SemanticDistance ASC", generatedSql, StringComparison.Ordinal);
        Assert.Contains("semantic.SemanticDistance", generatedSql, StringComparison.Ordinal);
    }

    private static SqlSearchOptions CreateVectorSearchOptions(
        SearchParameterInfo vectorSearchParameter,
        IReadOnlyList<(SearchParameterInfo searchParameterInfo, SortOrder sortOrder)> sort,
        int? approximateCandidateMultiplier = null,
        bool countOnly = false)
    {
        return new SqlSearchOptions(new SearchOptions
        {
            MaxItemCount = 10,
            CountOnly = countOnly,
            SearchParameters = Array.Empty<SearchParameterInfo>(),
            UnsupportedSearchParams = Array.Empty<Tuple<string, string>>(),
            Sort = sort,
            ResourceVersionTypes = ResourceVersionType.Latest,
        })
        {
            ApproximateVectorCandidateMultiplier = approximateCandidateMultiplier,
            PreparedVectorQuery = new PreparedVectorSearchQuery(
                vectorSearchParameter,
                embeddingModelId: 3,
                Enumerable.Repeat(0.25f, VectorSearchConfiguration.SupportedDimensions).ToArray(),
                minimumScore: 0.65m),
        };
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public void GivenSemanticIncludes_WhenSqlGenerated_ThenRankingAndPagePrecedeIncludeExpansion(bool approximate, bool reversed, bool wildcard = false)
    {
        // Arrange
        SearchParameterInfo vectorSearchParameter = CreateSemanticSearchParameter();
        var referenceParameter = new SearchParameterInfo(
            "subject", "subject", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"));
        var include = wildcard
            ? new IncludeExpression(["Patient"], null, null, null, ["Organization", "Practitioner"], wildCard: true, reversed: false, iterate: false)
            : new IncludeExpression([reversed ? "Patient" : "Observation"], referenceParameter, "Observation", "Patient", null, wildCard: false, reversed: reversed, iterate: false);
        var tables = CreatePatientTypeCandidates().SearchParamTableExpressions.ToList();
        tables.Add(new SearchParamTableExpression(IncludeQueryGenerator.Instance, include, SearchParamTableExpressionKind.Include));
        SqlSearchOptions options = CreateVectorSearchOptions(vectorSearchParameter, [], approximate ? 5 : null);
        var expression = (SqlRootExpression)new SqlRootExpression(tables, [])
            .AcceptVisitor(TopRewriter.Instance, options)
            .AcceptVisitor(IncludeRewriter.Instance);

        // Act
        _queryGenerator.VisitSqlRoot(expression, options);
        string sql = _strBuilder.ToString();

        // Assert
        int persist = sql.IndexOf("INSERT INTO @FilteredData", StringComparison.Ordinal);
        string matchSql = sql[..persist];
        string includeSql = sql[persist..];
        Assert.Contains("SemanticDistance", matchSql, StringComparison.Ordinal);
        Assert.Contains("ROW_NUMBER() OVER (ORDER BY SemanticDistance ASC, T1 ASC, Sid1 ASC)", matchSql, StringComparison.Ordinal);
        Assert.Contains("CAST(IsMatch AS bit) AS IsMatch", includeSql, StringComparison.Ordinal);
        Assert.DoesNotContain("VECTOR_SEARCH(", includeSql, StringComparison.Ordinal);
        Assert.DoesNotContain("VECTOR_DISTANCE(", includeSql, StringComparison.Ordinal);
        Assert.DoesNotContain(") * FROM (", includeSql, StringComparison.Ordinal);
        Assert.Contains("NULL AS SemanticDistance", includeSql, StringComparison.Ordinal);
        if (wildcard)
        {
            Assert.DoesNotContain("refSource.SearchParamId =", includeSql, StringComparison.Ordinal);
            Assert.Contains("EXISTS (SELECT * FROM cte1 WHERE refSource.ResourceTypeId = T1 AND refSource.ResourceSurrogateId = Sid1 AND Row < ", includeSql, StringComparison.Ordinal);
        }

        if (approximate)
        {
            Assert.Contains("WITH APPROXIMATE", matchSql, StringComparison.Ordinal);
            Assert.Contains("EXISTS (SELECT 1 FROM cte0 AS f", matchSql, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("CROSS APPLY", matchSql, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivenSemanticCountOnly_WhenSqlGenerated_ThenSingleSelectCountsDistinctResources(bool withStructuredCandidates)
    {
        // Arrange
        SearchParameterInfo vectorSearchParameter = CreateSemanticSearchParameter();
        SqlRootExpression sqlExpression = withStructuredCandidates
            ? CreatePatientTypeCandidates()
            : SqlRootExpression.WithResourceTableExpressions(
                new SearchParameterExpression(
                    new SearchParameterInfo("_type", "_type"),
                    new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false)));

        // Approximate retrieval is configured but must not be used: a count sees every match.
        SqlSearchOptions searchOptions = CreateVectorSearchOptions(vectorSearchParameter, [], approximateCandidateMultiplier: 5, countOnly: true);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);
        string generatedSql = _strBuilder.ToString();

        // Assert
        Assert.DoesNotMatch(@"\bSELECT\s+SELECT\b", generatedSql);
        Assert.Contains("SELECT count_big(DISTINCT r.ResourceSurrogateId)", generatedSql, StringComparison.Ordinal);
        Assert.Contains("CROSS APPLY", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("WITH APPROXIMATE", generatedSql, StringComparison.Ordinal);
    }

    [Fact]
    public void GivenApproximateVectorSearchAndStructuredCandidates_WhenSqlGenerated_ThenFiltersAreAppliedInsideTheApproximateSearch()
    {
        // Arrange
        SearchParameterInfo vectorSearchParameter = CreateSemanticSearchParameter();
        SqlRootExpression sqlExpression = CreatePatientTypeCandidates();
        SqlSearchOptions searchOptions = CreateVectorSearchOptions(vectorSearchParameter, [], approximateCandidateMultiplier: 5);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);
        string generatedSql = _strBuilder.ToString();

        // Assert
        Assert.StartsWith("DECLARE @SemanticQuery VECTOR(1536) = CAST(@p", generatedSql.TrimStart(), StringComparison.Ordinal);
        SqlParameter embeddingParameter = Assert.Single(
            _sqlParameters.Cast<SqlParameter>(), parameter => parameter.Value is string value && value.StartsWith("[0.25,", StringComparison.Ordinal));
        Assert.Contains($"CAST({embeddingParameter.ParameterName} AS VECTOR(1536));", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("[0.25,0.25", generatedSql, StringComparison.Ordinal);

        // One page of ten plus the look-ahead row, five candidate chunks for each.
        SqlParameter candidateLimit = Assert.Single(_sqlParameters.Cast<SqlParameter>(), parameter => parameter.Value is int value && value == 55);
        Assert.Contains($"SELECT TOP ({candidateLimit.ParameterName}) WITH APPROXIMATE v.ResourceTypeId, v.ResourceSurrogateId, s.distance", generatedSql, StringComparison.Ordinal);
        Assert.Contains("FROM VECTOR_SEARCH(TABLE = dbo.VectorSearchParam AS v, COLUMN = Embedding, SIMILAR_TO = @SemanticQuery, METRIC = 'cosine') AS s", generatedSql, StringComparison.Ordinal);
        Assert.Contains("AND s.distance <=", generatedSql, StringComparison.Ordinal);
        Assert.Contains("GROUP BY c.ResourceTypeId, c.ResourceSurrogateId", generatedSql, StringComparison.Ordinal);
        Assert.Contains(") AS semantic ON semantic.ResourceTypeId = r.ResourceTypeId AND semantic.ResourceSurrogateId = r.ResourceSurrogateId", generatedSql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY SemanticDistance ASC", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("CROSS APPLY", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("VECTOR_DISTANCE(", generatedSql, StringComparison.Ordinal);

        // The structured candidates must narrow the search itself, not filter its already-limited output.
        int searchStart = generatedSql.IndexOf("VECTOR_SEARCH(", StringComparison.Ordinal);
        int searchEnd = generatedSql.IndexOf("ORDER BY s.distance", StringComparison.Ordinal);
        int candidateFilter = generatedSql.IndexOf("EXISTS (SELECT 1 FROM cte0 AS f WHERE f.T1 = v.ResourceTypeId AND f.Sid1 = v.ResourceSurrogateId)", StringComparison.Ordinal);
        Assert.True(searchStart >= 0 && searchEnd > searchStart, generatedSql);
        Assert.InRange(candidateFilter, searchStart, searchEnd);
        Assert.True(generatedSql.IndexOf("DECLARE @SemanticQuery", StringComparison.Ordinal) < generatedSql.IndexOf("WITH", StringComparison.Ordinal), generatedSql);
    }

    [Fact]
    public void GivenApproximateVectorSearchAndResourceTableFilters_WhenSqlGenerated_ThenFiltersAreAppliedInsideTheApproximateSearch()
    {
        // Arrange
        SearchParameterInfo vectorSearchParameter = CreateSemanticSearchParameter();
        var sqlExpression = SqlRootExpression.WithResourceTableExpressions(
            new SearchParameterExpression(
                new SearchParameterInfo("_type", "_type"),
                new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false)));
        SqlSearchOptions searchOptions = CreateVectorSearchOptions(vectorSearchParameter, [], approximateCandidateMultiplier: 10);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);
        string generatedSql = _strBuilder.ToString();

        // Assert
        int searchStart = generatedSql.IndexOf("VECTOR_SEARCH(", StringComparison.Ordinal);
        int searchEnd = generatedSql.IndexOf("ORDER BY s.distance", StringComparison.Ordinal);
        int filterJoin = generatedSql.IndexOf("INNER JOIN dbo.Resource AS rr ON rr.ResourceTypeId = v.ResourceTypeId AND rr.ResourceSurrogateId = v.ResourceSurrogateId", StringComparison.Ordinal);
        int filterPredicate = generatedSql.IndexOf("rr.ResourceTypeId =", filterJoin + 1, StringComparison.Ordinal);
        Assert.True(searchStart >= 0 && searchEnd > searchStart, generatedSql);
        Assert.InRange(filterJoin, searchStart, searchEnd);
        Assert.InRange(filterPredicate, searchStart, searchEnd);
        Assert.DoesNotContain("EXISTS (SELECT 1 FROM", generatedSql, StringComparison.Ordinal);
    }

    [Fact]
    public void GivenApproximateVectorSearchWithContinuation_WhenSqlGenerated_ThenIndexSkipsEarlierPagesAndOuterQueryAppliesTheExactBoundary()
    {
        // Arrange
        SearchParameterInfo vectorSearchParameter = CreateSemanticSearchParameter();
        SqlRootExpression sqlExpression = CreatePatientTypeCandidates();
        SqlSearchOptions searchOptions = CreateVectorSearchOptions(vectorSearchParameter, [(SearchParameterInfo.ScoreSearchParameter, SortOrder.Ascending)], approximateCandidateMultiplier: 5);
        Assert.True(SemanticSearchContinuationToken.TryCreate(0.125, 103, 12345, out SemanticSearchContinuationToken continuationToken));
        searchOptions.SemanticContinuationToken = continuationToken;

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);
        string generatedSql = _strBuilder.ToString();

        // Assert
        SqlParameter[] distanceParameters = _sqlParameters.Cast<SqlParameter>()
            .Where(parameter => parameter.Value is double value && Math.Abs(value - 0.125) < 1e-12)
            .ToArray();
        Assert.Equal(2, distanceParameters.Length);
        Assert.Contains(distanceParameters, parameter => generatedSql.Contains($"AND s.distance >= {parameter.ParameterName}", StringComparison.Ordinal));
        Assert.Contains(distanceParameters, parameter => generatedSql.Contains($"semantic.SemanticDistance > {parameter.ParameterName}", StringComparison.Ordinal));
        Assert.True(generatedSql.IndexOf("AND s.distance >=", StringComparison.Ordinal) < generatedSql.IndexOf("ORDER BY s.distance", StringComparison.Ordinal), generatedSql);

        // A resource whose best chunk precedes the boundary was served on an earlier page and must not return with a worse chunk.
        SqlParameter outerBoundary = Assert.Single(distanceParameters, parameter => generatedSql.Contains($"semantic.SemanticDistance > {parameter.ParameterName}", StringComparison.Ordinal));
        Assert.Contains("NOT EXISTS (SELECT 1 FROM dbo.VectorSearchParam AS b", generatedSql, StringComparison.Ordinal);
        Assert.Contains($"VECTOR_DISTANCE('cosine', b.Embedding, @SemanticQuery) < {outerBoundary.ParameterName})", generatedSql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void GivenApproximateVectorSearchThatMustSeeEveryMatch_WhenSqlGenerated_ThenRanksExactly(bool countOnly, bool explicitSort)
    {
        // Arrange
        SearchParameterInfo vectorSearchParameter = CreateSemanticSearchParameter();
        SqlRootExpression sqlExpression = CreatePatientTypeCandidates();
        SqlSearchOptions searchOptions = CreateVectorSearchOptions(
            vectorSearchParameter,
            explicitSort ? [(new SearchParameterInfo(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated), SortOrder.Descending)] : [],
            approximateCandidateMultiplier: 5,
            countOnly: countOnly);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);
        string generatedSql = _strBuilder.ToString();

        // Assert
        Assert.Contains("CROSS APPLY", generatedSql, StringComparison.Ordinal);
        Assert.Contains("VECTOR_DISTANCE(", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("WITH APPROXIMATE", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("@SemanticQuery", generatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("VECTOR_SEARCH(", generatedSql, StringComparison.Ordinal);
    }

    [Fact]
    public void GivenApproximateCandidateMultiplierBeyondIntegerRange_WhenSqlGenerated_ThenCandidateLimitIsCapped()
    {
        // Arrange
        SearchParameterInfo vectorSearchParameter = CreateSemanticSearchParameter();
        SqlRootExpression sqlExpression = CreatePatientTypeCandidates();
        SqlSearchOptions searchOptions = CreateVectorSearchOptions(vectorSearchParameter, [], approximateCandidateMultiplier: int.MaxValue);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        // Assert
        Assert.Single(_sqlParameters.Cast<SqlParameter>(), parameter => parameter.Value is int value && value == int.MaxValue);
    }

    private SearchParameterInfo CreateSemanticSearchParameter()
    {
        var vectorSearchParameter = new SearchParameterInfo(
            name: "SemanticText",
            code: "semantic-text",
            searchParamType: SearchParamType.Special,
            url: new Uri("https://example.org/fhir/SearchParameter/semantic-text"));
        _fhirModel.GetSearchParamId(vectorSearchParameter.Url).Returns((short)71);
        return vectorSearchParameter;
    }

    private static SqlRootExpression CreatePatientTypeCandidates()
    {
        Expression predicate = Expression.And(
            [new SearchParameterExpression(
                new SearchParameterInfo("_type", "_type"),
                new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false))]);
        return new SqlRootExpression(
            [new SearchParamTableExpression(null, predicate, SearchParamTableExpressionKind.All)],
            new List<SearchParameterExpressionBase>());
    }
}
