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
    private readonly ISqlServerFhirModel _fhirModel;
    private readonly SearchParamTableExpressionQueryGeneratorFactory _queryGeneratorFactory;
    private readonly SchemaInformation _schemaInformation = new(SchemaVersionConstants.Min, SchemaVersionConstants.Max);

    public SqlQueryGeneratorAppLevelTxTests(ModelInfoProviderFixture modelInfoProviderFixture)
    {
        _ = modelInfoProviderFixture;
        _fhirModel = Substitute.For<ISqlServerFhirModel>();
        _fhirModel.GetResourceTypeId("Patient").Returns((short)1);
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
    public void GivenSearchParamQuery_WhenRewriteIsOn_ThenDefersTopAndAddsVisibilityFilterAndRowNumberDedup()
    {
        // Arrange
        SqlRootExpression sqlExpression = CreateStringSearchParamWithTopExpression();
        SearchOptions searchOptions = CreateLatestSearchOptions(maxItemCount: 20);
        var visibility = new GlobalTransactionVisibilitySnapshot(boundaryTransactionId: 5000L, abortedTransactionIds: Array.Empty<long>());

        // Act
        (string sql, SqlParameter[] parameters) = GenerateSql(sqlExpression, searchOptions, visibility);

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
        Assert.Contains("WHERE t.RowNum = 1", outerQuerySql);
        Assert.Contains("(r.TransactionId IS NULL OR r.TransactionId <= ", outerQuerySql);
        Assert.DoesNotContain("t.RowNum,", outerQuerySql);

        Assert.Contains(parameters, p => p.Value is long v && v == 5000L);
        Assert.Contains(parameters, p => p.Value is int v && v == 21);
    }

    [Fact]
    public void GivenSimpleResourceTableSearch_WhenRewriteIsOnWithAbortedTransactions_ThenAddsVisibilityNotInAndRowNumberDedup()
    {
        // Arrange
        var typeParam = new SearchParameterExpression(
            new SearchParameterInfo("_type", "_type"),
            new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false));
        var sqlExpression = new SqlRootExpression(
            Array.Empty<SearchParamTableExpression>(),
            new SearchParameterExpressionBase[] { typeParam });
        SearchOptions searchOptions = CreateLatestSearchOptions(maxItemCount: 10);
        var visibility = new GlobalTransactionVisibilitySnapshot(
            boundaryTransactionId: 1200L,
            abortedTransactionIds: new[] { 901L, 1050L });

        // Act
        (string sql, SqlParameter[] parameters) = GenerateSql(sqlExpression, searchOptions, visibility);

        // Assert
        Assert.Contains("SELECT TOP (", sql);
        Assert.Contains("ROW_NUMBER() OVER (PARTITION BY dedupSrc.ResourceTypeId, dedupSrc.ResourceId ORDER BY dedupSrc.ResourceSurrogateId DESC) AS RowNum", sql);
        Assert.Contains("(r.TransactionId IS NULL OR r.TransactionId <= ", sql);
        Assert.Contains("(r.TransactionId IS NULL OR r.TransactionId NOT IN (", sql);
        Assert.Contains("WHERE t.RowNum = 1", sql);
        Assert.Contains(parameters, p => p.Value is long v && v == 1200L);
        Assert.Contains(parameters, p => p.Value is long v && v == 901L);
        Assert.Contains(parameters, p => p.Value is long v && v == 1050L);
    }

    [Fact]
    public void GivenCountOnlySearchParamQuery_WhenRewriteIsOn_ThenJoinsResourceTableForVisibilityAndRowNumberDedup()
    {
        // Arrange
        SqlRootExpression sqlExpression = CreateStringSearchParamExpressionWithoutTop();
        SearchOptions searchOptions = CreateLatestSearchOptions(maxItemCount: 10, countOnly: true);
        var visibility = new GlobalTransactionVisibilitySnapshot(boundaryTransactionId: 777L, abortedTransactionIds: Array.Empty<long>());

        // Act
        (string sql, SqlParameter[] parameters) = GenerateSql(sqlExpression, searchOptions, visibility);

        // Assert
        Assert.Contains("SELECT count_big(*) FROM (", sql);
        Assert.Contains("ROW_NUMBER() OVER (PARTITION BY r.ResourceTypeId, r.ResourceId ORDER BY r.ResourceSurrogateId DESC) AS RowNum", sql);
        Assert.Contains("(r.TransactionId IS NULL OR r.TransactionId <= ", sql);
        Assert.Contains(") AS dedup WHERE dedup.RowNum = 1", sql);
        Assert.Contains(parameters, p => p.Value is long v && v == 777L);
    }

    [Fact]
    public void GivenHistorySearch_WhenRewriteIsOn_ThenDoesNotInjectVisibilityOrRowNumberDedup()
    {
        // Arrange
        var typeParam = new SearchParameterExpression(
            new SearchParameterInfo("_type", "_type"),
            new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false));
        var sqlExpression = new SqlRootExpression(
            Array.Empty<SearchParamTableExpression>(),
            new SearchParameterExpressionBase[] { typeParam });
        var searchOptions = new SearchOptions
        {
            Sort = [],
            MaxItemCount = 10,
            ResourceVersionTypes = ResourceVersionType.History,
        };
        var visibility = new GlobalTransactionVisibilitySnapshot(boundaryTransactionId: 777L, abortedTransactionIds: new[] { 55L });

        // Act
        (string sql, _) = GenerateSql(sqlExpression, searchOptions, visibility);

        // Assert
        Assert.Contains("IsHistory = 1", sql);
        Assert.DoesNotContain("TransactionId <=", sql);
        Assert.DoesNotContain("ROW_NUMBER() OVER", sql);
    }

    private SqlRootExpression CreateStringSearchParamWithTopExpression()
    {
        var familyParam = new SearchParameterInfo("family", "family", ValueSets.SearchParamType.String, new Uri("http://hl7.org/fhir/SearchParameter/Patient-family"));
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
        var familyParam = new SearchParameterInfo("family", "family", ValueSets.SearchParamType.String, new Uri("http://hl7.org/fhir/SearchParameter/Patient-family"));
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
        GlobalTransactionVisibilitySnapshot appLevelTxVisibility)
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
            appLevelTxVisibility: appLevelTxVisibility);

        generator.VisitSqlRoot(sqlExpression, searchOptions);

        return (sb.ToString(), command.Parameters.Cast<SqlParameter>().ToArray());
    }
}
