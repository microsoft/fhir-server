// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Collection(ModelInfoProviderSerialCollection.Name)]
public class SqlQueryGeneratorAppLevelTxTests : IClassFixture<ModelInfoProviderFixture>
{
    private const string GoldenSimpleSql =
        "\nSELECT TOP (@p0) * FROM (SELECT DISTINCT r.ResourceTypeId, r.ResourceId, r.Version, r.IsDeleted, r.ResourceSurrogateId, r.RequestMethod, CAST(1 AS bit) AS IsMatch, CAST(0 AS bit) AS IsPartial, r.IsRawResourceMetaSet, r.SearchParamHash, r.RawResource\n" +
        "FROM dbo.Resource r WITH (INDEX(IX_Resource_ResourceTypeId_ResourceSurrgateId))\n" +
        "WHERE ResourceTypeId = 1\n" +
        "    AND IsHistory = 0 \n" +
        "    AND IsDeleted = 0 \n" +
        ") AS t ORDER BY t.ResourceSurrogateId ASC\n";

    private const string GoldenSortSql =
        "DECLARE @FilteredData AS TABLE (T1 smallint, Sid1 bigint, IsMatch bit, IsPartial bit, Row int, SortValue nvarchar(256))\n" +
        ";WITH\n" +
        "cte0 AS\n" +
        "(\n" +
        "    SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1\n" +
        "    FROM dbo.StringSearchParam\n" +
        "    WHERE SearchParamId = 10\n" +
        "        AND Text = @p0\n" +
        ")\n" +
        ",cte1 AS\n" +
        "(\n" +
        "    SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1, Text AS SortValue\n" +
        "    FROM dbo.StringSearchParam\n" +
        "    WHERE IsMin = 1\n" +
        "        AND SearchParamId = 10\n" +
        "        AND Text = @p0\n" +
        "        AND EXISTS (SELECT * FROM cte0 WHERE ResourceTypeId = T1 AND ResourceSurrogateId = Sid1)\n" +
        ")\n" +
        ",cte2 AS\n" +
        "(\n" +
        "    SELECT DISTINCT TOP (@p1) T1, Sid1, 1 AS IsMatch, 0 AS IsPartial , cte1.SortValue\n" +
        "    FROM cte1\n" +
        "    ORDER BY SortValue  ASC, Sid1 ASC\n" +
        ")\n" +
        "/* HASH A/1TqpL+UOkAbNO0NKt1BzxspfCeWPjsyatTf+y4H20= params=@p0 */\n" +
        "SELECT * FROM (SELECT DISTINCT r.ResourceTypeId, r.ResourceId, r.Version, r.IsDeleted, r.ResourceSurrogateId, r.RequestMethod, CAST(IsMatch AS bit) AS IsMatch, CAST(IsPartial AS bit) AS IsPartial, r.IsRawResourceMetaSet, r.SearchParamHash, r.RawResource, cte2.SortValue\n" +
        "FROM dbo.Resource r\n" +
        "     JOIN cte2 ON r.ResourceTypeId = cte2.T1 AND r.ResourceSurrogateId = cte2.Sid1\n" +
        "WHERE IsHistory = 0 \n" +
        "    AND IsDeleted = 0 \n" +
        ") AS t ORDER BY t.SortValue ASC, t.ResourceTypeId ASC, t.ResourceSurrogateId ASC \n";

    private const string GoldenIncludeSql =
        "DECLARE @FilteredData AS TABLE (T1 smallint, Sid1 bigint, IsMatch bit, IsPartial bit, Row int)\n" +
        ";WITH\n" +
        "cte0 AS\n" +
        "(\n" +
        "    SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1\n" +
        "    FROM dbo.StringSearchParam\n" +
        "    WHERE SearchParamId = 10\n" +
        "        AND Text = @p0\n" +
        ")\n" +
        ",cte1 AS\n" +
        "(\n" +
        "    SELECT row_number() OVER (ORDER BY Sid1 ASC) AS Row, *\n" +
        "    FROM\n" +
        "    (\n" +
        "        SELECT DISTINCT TOP (@p1) T1, Sid1, 1 AS IsMatch, 0 AS IsPartial \n" +
        "        FROM cte0\n" +
        "        ORDER BY Sid1 ASC\n" +
        "    ) t\n" +
        ")\n" +
        "/* HASH A/1TqpL+UOkAbNO0NKt1BzxspfCeWPjsyatTf+y4H20= params=@p0 */\n" +
        "INSERT INTO @FilteredData SELECT T1, Sid1, IsMatch, IsPartial, Row FROM cte1\n" +
        ";WITH cte1 AS (SELECT * FROM @FilteredData)\n" +
        ",cte2 AS\n" +
        "(\n" +
        "    SELECT DISTINCT TOP (@p2) refTarget.ResourceTypeId AS T1, refTarget.ResourceSurrogateId AS Sid1, 0 AS IsMatch, 0 AS IsPartial \n" +
        "    FROM dbo.ReferenceSearchParam refSource\n" +
        "         JOIN dbo.Resource refTarget ON refSource.ReferenceResourceTypeId = refTarget.ResourceTypeId AND refSource.ReferenceResourceId = refTarget.ResourceId\n" +
        "    WHERE refSource.SearchParamId = 10\n" +
        "        AND refSource.ReferenceResourceTypeId = 2\n" +
        "        AND refTarget.IsHistory = 0 \n" +
        "        AND refTarget.IsDeleted = 0 \n" +
        "        AND refSource.ResourceTypeId IN (1)\n" +
        "        AND EXISTS (SELECT * FROM cte1 WHERE refSource.ResourceTypeId = T1 AND refSource.ResourceSurrogateId = Sid1 AND Row < @p3)\n" +
        ")\n" +
        ",cte3 AS\n" +
        "(\n" +
        "    SELECT T1, Sid1, IsMatch, IsPartial \n" +
        "    FROM cte1\n" +
        ")\n" +
        "SELECT * FROM (SELECT DISTINCT r.ResourceTypeId, r.ResourceId, r.Version, r.IsDeleted, r.ResourceSurrogateId, r.RequestMethod, CAST(IsMatch AS bit) AS IsMatch, CAST(IsPartial AS bit) AS IsPartial, r.IsRawResourceMetaSet, r.SearchParamHash, r.RawResource\n" +
        "FROM dbo.Resource r\n" +
        "     JOIN cte3 ON r.ResourceTypeId = cte3.T1 AND r.ResourceSurrogateId = cte3.Sid1\n" +
        "WHERE IsHistory = 0 \n" +
        "    AND IsDeleted = 0 \n" +
        ") AS t ORDER BY IsMatch DESC, (CASE WHEN IsMatch = 1 THEN t.ResourceSurrogateId ELSE NULL END) ASC, (CASE WHEN IsMatch = 0 THEN t.ResourceTypeId ELSE NULL END) ASC, (CASE WHEN IsMatch = 0 THEN t.ResourceSurrogateId ELSE NULL END) ASC \n";

    private const string GoldenCountSql =
        "DECLARE @FilteredData AS TABLE (T1 smallint, Sid1 bigint, IsMatch bit, IsPartial bit, Row int)\n" +
        ";WITH\n" +
        "cte0 AS\n" +
        "(\n" +
        "    SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1\n" +
        "    FROM dbo.StringSearchParam\n" +
        "    WHERE SearchParamId = 10\n" +
        "        AND Text = @p0\n" +
        ")\n" +
        "/* HASH A/1TqpL+UOkAbNO0NKt1BzxspfCeWPjsyatTf+y4H20= params=@p0 */\n" +
        "SELECT count_big(DISTINCT Sid1)\n" +
        "FROM cte0\n";

    private const string GoldenContinuationSql =
        "\nSELECT TOP (@p0) * FROM (SELECT DISTINCT r.ResourceTypeId, r.ResourceId, r.Version, r.IsDeleted, r.ResourceSurrogateId, r.RequestMethod, CAST(1 AS bit) AS IsMatch, CAST(0 AS bit) AS IsPartial, r.IsRawResourceMetaSet, r.SearchParamHash, r.RawResource\n" +
        "FROM dbo.Resource r WITH (INDEX(IX_Resource_ResourceTypeId_ResourceSurrgateId))\n" +
        "WHERE ResourceTypeId = 1\n" +
        "    AND ResourceSurrogateId > @p1\n" +
        "    AND IsHistory = 0 \n" +
        "    AND IsDeleted = 0 \n" +
        ") AS t ORDER BY t.ResourceSurrogateId ASC\n";

    private readonly ISqlServerFhirModel _fhirModel;
    private readonly SearchParamTableExpressionQueryGeneratorFactory _queryGeneratorFactory;
    private readonly SchemaInformation _schemaInformation = new(SchemaVersionConstants.Min, SchemaVersionConstants.Max);

    public SqlQueryGeneratorAppLevelTxTests(ModelInfoProviderFixture modelInfoProviderFixture)
    {
        _ = modelInfoProviderFixture;
        _fhirModel = Substitute.For<ISqlServerFhirModel>();
        _fhirModel.GetResourceTypeId("Patient").Returns((short)1);
        _fhirModel.GetResourceTypeId("Organization").Returns((short)2);
        _fhirModel.TryGetResourceTypeId("Patient", out Arg.Any<short>()).Returns(x =>
        {
            x[1] = (short)1;
            return true;
        });
        _fhirModel.TryGetResourceTypeId("Organization", out Arg.Any<short>()).Returns(x =>
        {
            x[1] = (short)2;
            return true;
        });
        _fhirModel.GetSearchParamId(Arg.Any<Uri>()).Returns((short)10);

        var map = new SearchParameterToSearchValueTypeMap();
        _queryGeneratorFactory = new SearchParamTableExpressionQueryGeneratorFactory(map);
        _schemaInformation.Current = SchemaVersionConstants.Max;
    }

    [Fact]
    public void GivenSearchParamQuery_WhenRewriteIsOff_ThenPreservesEarlyTopPushdownWithoutVisibilityOrRowNumber()
    {
        // Arrange
        SqlRootExpression sqlExpression = CreateStringSearchParamWithTopExpression();
        SearchOptions searchOptions = CreateLatestSearchOptions(maxItemCount: 20);

        // Act
        (string sql, _) = GenerateSql(sqlExpression, searchOptions, appLevelTxVisibility: null);

        // Assert
        int cte1Index = sql.IndexOf("cte1 AS", StringComparison.Ordinal);
        int finalSelectIndex = sql.IndexOf("SELECT * FROM (", StringComparison.Ordinal);
        Assert.True(cte1Index >= 0);
        Assert.True(finalSelectIndex > cte1Index);

        string topCteSql = sql.Substring(cte1Index, finalSelectIndex - cte1Index);
        Assert.Contains("SELECT DISTINCT TOP (", topCteSql);
        Assert.DoesNotContain("TransactionId <=", sql);
        Assert.DoesNotContain("ROW_NUMBER() OVER", sql);
    }

    [Fact]
    public void GivenSearchParamQuery_WhenFullDedupRewriteIsOn_ThenDefersTopFiltersIsDeletedPostDedupAndUsesScalarBoundaryOnly()
    {
        // Arrange
        SqlRootExpression sqlExpression = CreateStringSearchParamWithTopExpression();
        SearchOptions searchOptions = CreateLatestSearchOptions(maxItemCount: 20);
        var visibility = new GlobalTransactionVisibilitySnapshot(boundaryTransactionId: 5000L);

        // Act
        (string sql, SqlParameter[] parameters) = GenerateSql(
            sqlExpression,
            searchOptions,
            visibility,
            AppLevelTxSearchRewriteMode.FullDedup);

        // Assert
        int cte1Index = sql.IndexOf("cte1 AS", StringComparison.Ordinal);
        int outerSelectIndex = sql.IndexOf("SELECT TOP (", StringComparison.Ordinal);
        Assert.True(cte1Index >= 0);
        Assert.True(outerSelectIndex > cte1Index);

        // Early TOP pushdown inside the Top CTE must be removed so TOP executes AFTER ROW_NUMBER() = 1.
        string topCteSql = sql.Substring(cte1Index, outerSelectIndex - cte1Index);
        Assert.DoesNotContain("TOP (", topCteSql);
        Assert.Contains("SELECT DISTINCT T1, Sid1, 1 AS IsMatch, 0 AS IsPartial", topCteSql);

        string outerQuerySql = sql.Substring(outerSelectIndex);
        Assert.Contains("ROW_NUMBER() OVER (PARTITION BY dedupSrc.ResourceTypeId, dedupSrc.ResourceId ORDER BY dedupSrc.ResourceSurrogateId DESC) AS RowNum", outerQuerySql);
        Assert.Contains("WHERE t.RowNum = 1 AND t.IsDeleted = 0", outerQuerySql);
        Assert.Contains("(r.TransactionId IS NULL OR r.TransactionId <= ", outerQuerySql);
        Assert.DoesNotContain("NOT IN", outerQuerySql);
        Assert.DoesNotContain("IX_Resource_ResourceTypeId_ResourceSurrgateId", outerQuerySql);
        Assert.DoesNotContain("t.RowNum,", outerQuerySql);

        Assert.Contains(parameters, p => p.Value is long v && v == 5000L);
        Assert.Contains(parameters, p => p.Value is int v && v == 21);
    }

    [Fact]
    public void GivenSearchParamQuery_WhenKeyOnlyDedupRewriteIsOn_ThenDedupsKeysBeforeJoiningResourceForRawResource()
    {
        // Arrange
        SqlRootExpression sqlExpression = CreateStringSearchParamWithTopExpression();
        SearchOptions searchOptions = CreateLatestSearchOptions(maxItemCount: 20);
        var visibility = new GlobalTransactionVisibilitySnapshot(boundaryTransactionId: 5000L);

        // Act
        (string sql, SqlParameter[] parameters) = GenerateSql(
            sqlExpression,
            searchOptions,
            visibility,
            AppLevelTxSearchRewriteMode.KeyOnlyDedup);

        // Assert
        int pageSubqueryStart = sql.IndexOf("FROM (\r\nSELECT TOP (", StringComparison.Ordinal);
        if (pageSubqueryStart < 0)
        {
            pageSubqueryStart = sql.IndexOf("FROM (\nSELECT TOP (", StringComparison.Ordinal);
        }

        int joinOutIndex = sql.IndexOf("INNER JOIN dbo.Resource rOut ON rOut.ResourceTypeId = page.ResourceTypeId AND rOut.ResourceSurrogateId = page.ResourceSurrogateId", StringComparison.Ordinal);
        Assert.True(pageSubqueryStart > 0);
        Assert.True(joinOutIndex > pageSubqueryStart);

        // Inner page subquery must not carry RawResource through ROW_NUMBER() or sort.
        string innerPageSql = sql.Substring(pageSubqueryStart, joinOutIndex - pageSubqueryStart);
        Assert.DoesNotContain("RawResource", innerPageSql);
        Assert.Contains("ROW_NUMBER() OVER (PARTITION BY dedupSrc.ResourceTypeId, dedupSrc.ResourceId ORDER BY dedupSrc.ResourceSurrogateId DESC) AS RowNum", innerPageSql);
        Assert.Contains("WHERE t.RowNum = 1 AND t.IsDeleted = 0", innerPageSql);
        Assert.Contains("(r.TransactionId IS NULL OR r.TransactionId <= ", innerPageSql);
        Assert.DoesNotContain("IX_Resource_ResourceTypeId_ResourceSurrgateId", innerPageSql);

        // Outer select projects RawResource from rOut after TOP.
        Assert.Contains("rOut.RawResource", sql);
        Assert.Contains(parameters, p => p.Value is long v && v == 5000L);
        Assert.Contains(parameters, p => p.Value is int v && v == 21);
    }

    [Fact]
    public void GivenSimpleResourceTableSearch_WhenRewriteIsOn_ThenAppliesScalarVisibilityAndPostDedupIsDeleted()
    {
        // Arrange
        SqlRootExpression sqlExpression = CreateSimplePatientExpression();
        SearchOptions searchOptions = CreateLatestSearchOptions(maxItemCount: 10);
        var visibility = new GlobalTransactionVisibilitySnapshot(boundaryTransactionId: 1200L);

        // Act
        (string sql, SqlParameter[] parameters) = GenerateSql(sqlExpression, searchOptions, visibility);

        // Assert
        Assert.Contains("SELECT TOP (", sql);
        Assert.Contains("ROW_NUMBER() OVER (PARTITION BY dedupSrc.ResourceTypeId, dedupSrc.ResourceId ORDER BY dedupSrc.ResourceSurrogateId DESC) AS RowNum", sql);
        Assert.Contains("(r.TransactionId IS NULL OR r.TransactionId <= ", sql);
        Assert.DoesNotContain("NOT IN", sql);
        Assert.Contains("WHERE t.RowNum = 1 AND t.IsDeleted = 0", sql);
        Assert.DoesNotContain("IX_Resource_ResourceTypeId_ResourceSurrgateId", sql);
        Assert.Contains(parameters, p => p.Value is long v && v == 1200L);
    }

    [Fact]
    public void GivenCountOnlySearchParamQuery_WhenRewriteIsOn_ThenJoinsResourceTableAppliesVisibilityAndFiltersIsDeletedAfterDedup()
    {
        // Arrange
        SqlRootExpression sqlExpression = CreateStringSearchParamExpressionWithoutTop();
        SearchOptions searchOptions = CreateLatestSearchOptions(maxItemCount: 10, countOnly: true);
        var visibility = new GlobalTransactionVisibilitySnapshot(boundaryTransactionId: 777L);

        // Act
        (string sql, SqlParameter[] parameters) = GenerateSql(sqlExpression, searchOptions, visibility);

        // Assert
        Assert.Contains("SELECT count_big(*) FROM (", sql);
        Assert.Contains("ROW_NUMBER() OVER (PARTITION BY r.ResourceTypeId, r.ResourceId ORDER BY r.ResourceSurrogateId DESC) AS RowNum", sql);
        Assert.Contains("(r.TransactionId IS NULL OR r.TransactionId <= ", sql);
        Assert.Contains(") AS dedup WHERE dedup.RowNum = 1 AND dedup.IsDeleted = 0", sql);
        Assert.Contains(parameters, p => p.Value is long v && v == 777L);
    }

    [Fact]
    public void GivenHistorySearch_WhenRewriteIsOn_ThenAppliesVisibilityFilterWithoutRowNumberDedup()
    {
        // Arrange
        SqlRootExpression sqlExpression = CreateSimplePatientExpression();
        var searchOptions = new SearchOptions
        {
            Sort = [],
            MaxItemCount = 10,
            ResourceVersionTypes = ResourceVersionType.History,
        };
        var visibility = new GlobalTransactionVisibilitySnapshot(boundaryTransactionId: 777L);

        // Act
        (string sql, SqlParameter[] parameters) = GenerateSql(sqlExpression, searchOptions, visibility);

        // Assert
        Assert.Contains("IsHistory = 1", sql);
        Assert.Contains("(r.TransactionId IS NULL OR r.TransactionId <= ", sql);
        Assert.DoesNotContain("ROW_NUMBER() OVER", sql);
        Assert.Contains(parameters, p => p.Value is long v && v == 777L);
    }

    [Fact]
    public void GivenFlagOff_WhenGeneratingGoldenQueryShapes_ThenSqlIsByteIdenticalToBranch0Baseline()
    {
        // Arrange — 5 canonical query shapes: simple, sort, _include, count, continuation.
        var familyParam = new SearchParameterInfo("family", "family", SearchParamType.String, new Uri("http://hl7.org/fhir/SearchParameter/Patient-family"));
        var orgParam = new SearchParameterInfo("organization", "organization", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Patient-organization"));

        // 1. Simple search (Patient)
        SearchOptions simpleOptions = CreateLatestSearchOptions(maxItemCount: 10);
        simpleOptions.Sort = new[] { (new SearchParameterInfo(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated), Core.Features.Search.SortOrder.Ascending) };
        (string simpleSql, _) = GenerateSql(
            CreateSimplePatientExpression(),
            simpleOptions,
            appLevelTxVisibility: null);

        // 2. Sort search (Patient?family=Smith&_sort=family)
        var sortExpr = new SqlRootExpression(
            new[]
            {
                new SearchParamTableExpression(
                    StringQueryGenerator.Instance,
                    new SearchParameterExpression(familyParam, new StringExpression(StringOperator.Equals, FieldName.String, null, "Smith", ignoreCase: true)),
                    SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(
                    StringQueryGenerator.Instance,
                    new SearchParameterExpression(familyParam, new StringExpression(StringOperator.Equals, FieldName.String, null, "Smith", ignoreCase: true)),
                    SearchParamTableExpressionKind.Sort),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.Top),
            },
            Array.Empty<SearchParameterExpressionBase>());
        SearchOptions sortOptions = CreateLatestSearchOptions(maxItemCount: 10);
        sortOptions.Sort = new[] { (familyParam, Core.Features.Search.SortOrder.Ascending) };
        (string sortSql, _) = GenerateSql(sortExpr, sortOptions, appLevelTxVisibility: null);

        // 3. _include search (Patient?family=Smith&_include=Patient:organization)
        var includeExpr = new SqlRootExpression(
            new[]
            {
                new SearchParamTableExpression(
                    StringQueryGenerator.Instance,
                    new SearchParameterExpression(familyParam, new StringExpression(StringOperator.Equals, FieldName.String, null, "Smith", ignoreCase: true)),
                    SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.Top),
                new SearchParamTableExpression(
                    IncludeQueryGenerator.Instance,
                    new IncludeExpression(new[] { "Patient" }, orgParam, "Patient", "Organization", new[] { "Organization" }, wildCard: false, reversed: false, iterate: false, allowedResourceTypesByScope: new[] { "All" }),
                    SearchParamTableExpressionKind.Include),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeUnionAll),
            },
            Array.Empty<SearchParameterExpressionBase>());
        SearchOptions includeOptions = CreateLatestSearchOptions(maxItemCount: 10);
        includeOptions.Sort = new[] { (new SearchParameterInfo(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated), Core.Features.Search.SortOrder.Ascending) };
        (string includeSql, _) = GenerateSql(includeExpr, includeOptions, appLevelTxVisibility: null);

        // 4. Count search (Patient?family=Smith&_summary=count)
        (string countSql, _) = GenerateSql(
            CreateStringSearchParamExpressionWithoutTop(),
            CreateLatestSearchOptions(maxItemCount: 10, countOnly: true),
            appLevelTxVisibility: null);

        // 5. Continuation search (Patient with ResourceSurrogateId > 12345)
        var continuationExpr = new SqlRootExpression(
            Array.Empty<SearchParamTableExpression>(),
            new SearchParameterExpressionBase[]
            {
                new SearchParameterExpression(
                    new SearchParameterInfo("_type", "_type"),
                    new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false)),
                new SearchParameterExpression(
                    SqlSearchParameters.ResourceSurrogateIdParameter,
                    new BinaryExpression(BinaryOperator.GreaterThan, SqlFieldName.ResourceSurrogateId, null, 12345L)),
            });
        SearchOptions continuationOptions = CreateLatestSearchOptions(maxItemCount: 10);
        continuationOptions.Sort = new[] { (new SearchParameterInfo(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated), Core.Features.Search.SortOrder.Ascending) };
        (string continuationSql, _) = GenerateSql(continuationExpr, continuationOptions, appLevelTxVisibility: null);

        // Assert — exact golden SQL strings matching Branch 0 commit a871dfeb0 byte-for-byte (normalized to \n).
        Assert.Equal(GoldenSimpleSql, NormalizeNewlines(simpleSql));
        Assert.Equal(GoldenSortSql, NormalizeNewlines(sortSql));
        Assert.Equal(GoldenIncludeSql, NormalizeNewlines(includeSql));
        Assert.Equal(GoldenCountSql, NormalizeNewlines(countSql));
        Assert.Equal(GoldenContinuationSql, NormalizeNewlines(continuationSql));
    }

    private static string NormalizeNewlines(string s) => s.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static SqlRootExpression CreateSimplePatientExpression()
    {
        var typeParam = new SearchParameterExpression(
            new SearchParameterInfo("_type", "_type"),
            new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false));
        return new SqlRootExpression(
            Array.Empty<SearchParamTableExpression>(),
            new SearchParameterExpressionBase[] { typeParam });
    }

    private SqlRootExpression CreateStringSearchParamWithTopExpression()
    {
        var familyParam = new SearchParameterInfo("family", "family", SearchParamType.String, new Uri("http://hl7.org/fhir/SearchParameter/Patient-family"));
        var predicate = new SearchParameterExpression(
            familyParam,
            new StringExpression(StringOperator.Equals, FieldName.String, null, "Smith", ignoreCase: true));

        var stringTableExpr = new SearchParamTableExpression(StringQueryGenerator.Instance, predicate, SearchParamTableExpressionKind.Normal);
        var topTableExpr = new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.Top);

        return new SqlRootExpression(
            new[] { stringTableExpr, topTableExpr },
            Array.Empty<SearchParameterExpressionBase>());
    }

    private SqlRootExpression CreateStringSearchParamExpressionWithoutTop()
    {
        var familyParam = new SearchParameterInfo("family", "family", SearchParamType.String, new Uri("http://hl7.org/fhir/SearchParameter/Patient-family"));
        var predicate = new SearchParameterExpression(
            familyParam,
            new StringExpression(StringOperator.Equals, FieldName.String, null, "Smith", ignoreCase: true));

        var stringTableExpr = new SearchParamTableExpression(StringQueryGenerator.Instance, predicate, SearchParamTableExpressionKind.Normal);

        return new SqlRootExpression(
            new[] { stringTableExpr },
            Array.Empty<SearchParameterExpressionBase>());
    }

    private static SearchOptions CreateLatestSearchOptions(int maxItemCount, bool countOnly = false) =>
        new()
        {
            Sort = [],
            MaxItemCount = maxItemCount,
            CountOnly = countOnly,
            ResourceVersionTypes = ResourceVersionType.Latest,
        };

    private (string Sql, SqlParameter[] Parameters) GenerateSql(
        SqlRootExpression sqlExpression,
        SearchOptions searchOptions,
        GlobalTransactionVisibilitySnapshot appLevelTxVisibility,
        AppLevelTxSearchRewriteMode rewriteMode = AppLevelTxSearchRewriteMode.FullDedup)
    {
        var sb = new IndentedStringBuilder(new StringBuilder());
        using var command = new SqlCommand();
        var parameters = new HashingSqlQueryParameterManager(new SqlQueryParameterManager(command.Parameters));
        var generator = new SqlQueryGenerator(
            sb,
            parameters,
            _fhirModel,
            _schemaInformation,
            _queryGeneratorFactory,
            reuseQueryPlans: false,
            isAsyncOperation: false,
            appLevelTxVisibility: appLevelTxVisibility,
            appLevelTxSearchRewriteMode: rewriteMode);

        generator.VisitSqlRoot(sqlExpression, searchOptions);

        return (sb.ToString(), command.Parameters.Cast<SqlParameter>().ToArray());
    }
}
