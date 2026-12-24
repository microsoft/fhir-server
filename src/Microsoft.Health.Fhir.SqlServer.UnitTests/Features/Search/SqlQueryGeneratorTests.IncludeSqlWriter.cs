// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Text.RegularExpressions;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer.Features.Storage;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

/// <summary>
/// Include, revinclude, iterate, and $includes match-page SQL emitted through <see cref="SqlQueryGenerator"/> and <see cref="IncludeSqlWriter"/>.
/// </summary>
public partial class SqlQueryGeneratorTests
{
    [Theory]
    [InlineData(null, 11)]
    [InlineData("[10,100,300,null,null,false]", 11)]
    [InlineData("[10,100,300,null,null,false,null,null,3]", 3)]
    public void GivenMatchPageScope_WhenSqlGenerated_ThenOnlyReplayedIncludesOmitTheLookaheadRow(string includesToken, int expectedLimit)
    {
        // Arrange
        using Data.SqlClient.SqlCommand command = new();
        var generator = new SqlQueryGenerator(
            _strBuilder,
            new HashingSqlQueryParameterManager(new SqlQueryParameterManager(command.Parameters)),
            _fhirModel,
            _schemaInformation,
            _queryGeneratorFactory,
            false,
            false);
        SqlRootExpression expression = new(
            [
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.Top),
            ],
            []);
        SearchOptions options = new()
        {
            MaxItemCount = 10,
            IncludesContinuationToken = includesToken,
            Sort = [(new SearchParameterInfo(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated), SortOrder.Ascending)],
            ResourceVersionTypes = ResourceVersionType.Latest,
        };

        // Act
        generator.VisitSqlRoot(expression, options);

        // Assert
        var top = Regex.Match(_strBuilder.ToString(), @"SELECT DISTINCT TOP \((@\w+)\)");
        Assert.True(top.Success);
        Assert.Equal(expectedLimit, command.Parameters[top.Groups[1].Value].Value);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("[11,100,300,null,null,false]", false)]
    [InlineData("[11,100,300,10,250,false]", true)]
    [InlineData("[11,100,300,12,250,false]", true)]
    public void GivenTypedReverseInclude_WhenSqlGenerated_ThenSourceTypeIsRestrictedRegardlessOfContinuationToken(string includesToken, bool hasCursor)
    {
        // Arrange
        var parameter = new SearchParameterInfo(
            "patient",
            "patient",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/clinical-patient"),
            null,
            null,
            ["Patient"]);
        var include = new IncludeExpression(["Patient"], parameter, "Observation", "Patient", null, false, true, false);
        SqlRootExpression expression = new(
            [
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.Top),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, include, SearchParamTableExpressionKind.Include),
            ],
            []);
        expression = (SqlRootExpression)expression.AcceptVisitor(
            includesToken == null ? IncludeRewriter.Instance : IncludesOperationRewriter.Instance,
            null);

        var options = new SearchOptions
        {
            IncludesContinuationToken = includesToken,
            IncludeCount = 1,
            MaxItemCount = 1,
            Sort = [(new SearchParameterInfo(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated), SortOrder.Ascending)],
            ResourceVersionTypes = ResourceVersionType.Latest,
        };
        _fhirModel.GetResourceTypeId("Observation").Returns((short)10);
        _fhirModel.GetResourceTypeId("Patient").Returns((short)11);
        _fhirModel.GetSearchParamId(parameter.Url).Returns((short)40);
        using Data.SqlClient.SqlCommand command = new();
        var generator = new SqlQueryGenerator(
            _strBuilder,
            new HashingSqlQueryParameterManager(new SqlQueryParameterManager(command.Parameters)),
            _fhirModel,
            _schemaInformation,
            _queryGeneratorFactory,
            false,
            false);

        // Act
        generator.VisitSqlRoot(expression, options);

        // Assert
        string sql = _strBuilder.ToString();
        Assert.Contains("AND refSource.ResourceTypeId = 10", sql);
        if (hasCursor)
        {
            var token = IncludesContinuationToken.FromString(includesToken);
            Assert.Contains(
                $"AND (refSource.ResourceTypeId > {token.IncludeResourceTypeId} OR (refSource.ResourceTypeId = {token.IncludeResourceTypeId} AND refSource.ResourceSurrogateId > {token.IncludeResourceSurrogateId}))",
                sql);
        }
        else
        {
            Assert.DoesNotContain("refSource.ResourceSurrogateId >", sql);
        }
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, false, null)]
    [InlineData(true, true, null)]
    [InlineData(false, false, "Patient")]
    [InlineData(false, true, "Patient")]
    public void GivenIncludeWithAllowedTypes_WhenSqlGenerated_ThenAnExplicitTargetTakesPrecedenceOverTheCandidateTypeFilter(
        bool wildcard,
        bool reversed,
        string target)
    {
        // Arrange
        var reference = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"));
        var include = new IncludeExpression(
            [reversed ? "Patient" : "Observation"],
            wildcard ? null : reference,
            "Observation",
            target,
            null,
            wildCard: wildcard,
            reversed: reversed,
            iterate: false,
            allowedResourceTypesByScope: ["Patient", "Practitioner"]);
        _fhirModel.GetResourceTypeId("Patient").Returns((short)11);
        _fhirModel.GetResourceTypeId("Practitioner").Returns((short)12);
        SqlRootExpression root = new(
            [
                new(null, null, SearchParamTableExpressionKind.All),
                new(null, null, SearchParamTableExpressionKind.Top),
                new(IncludeQueryGenerator.Instance, include, SearchParamTableExpressionKind.Include),
            ],
            []);

        // Act
        root = (SqlRootExpression)root.AcceptVisitor(IncludeRewriter.Instance);
        _queryGenerator.VisitSqlRoot(root, new SearchOptions { Sort = [] });

        // Assert
        string sql = _strBuilder.ToString();
        if (target == null)
        {
            string column = reversed ? "ResourceTypeId" : "ReferenceResourceTypeId";
            Assert.Contains($"refSource.{column} IN (11, 12)", sql);
        }
        else
        {
            Assert.Contains("refSource.ReferenceResourceTypeId = 11", sql);
            Assert.DoesNotContain(" IN (11, 12)", sql);
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void GivenSmartScopeWithSearchParameterUnionAndIterate_WhenSqlGenerated_ThenBothIncludeCandidatesUseTheReplayedScopeCte(bool reversed, bool allTypes)
    {
        // A SMART v2 search-parameter restriction applies whether or not the scope names specific types.
        string[] allowedTypes = allTypes ? [KnownResourceTypes.All] : ["Observation", "Patient"];
        var includeParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var tagParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/Resource-tag");
        var includeParameter = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            includeParameterUrl,
            null,
            "Observation.subject",
            ["Patient"]);
        var tagParameter = new SearchParameterInfo(
            "_tag",
            "_tag",
            SearchParamType.Token,
            tagParameterUrl,
            null,
            "Resource.meta.tag",
            ["Resource"]);
        var includeExpression = new IncludeExpression(
            [reversed ? "Patient" : "Observation"],
            includeParameter,
            "Observation",
            "Patient",
            null,
            false,
            reversed,
            false,
            allowedResourceTypesByScope: allowedTypes);

        // Walk the same reference in the opposite direction from the first include's results.
        // With a named-type scope, omit the explicit target: only the scope CTE can suppress the allowed-types IN.
        var iteration = new IncludeExpression(
            [reversed ? "Observation" : "Patient"],
            includeParameter,
            "Observation",
            allTypes ? "Patient" : null,
            null,
            wildCard: false,
            reversed: !reversed,
            iterate: true,
            allowedResourceTypesByScope: allowedTypes);

        var individualAnd = Expression.And(Expression.SearchParameter(tagParameter, Expression.StringEquals(FieldName.TokenCode, null, "allowed", false)));
        individualAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var scopeAnd = Expression.And(individualAnd);
        scopeAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var smartUnion = Expression.Union(UnionOperator.All, [scopeAnd]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.Top),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, includeExpression, SearchParamTableExpressionKind.Include),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, iteration, SearchParamTableExpressionKind.Include),
            ],
            []);
        SearchOptions searchOptions = new()
        {
            IncludeCount = 10,
            MaxItemCount = 10,
            Sort = [(new SearchParameterInfo(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated), SortOrder.Ascending)],
            ResourceVersionTypes = ResourceVersionType.Latest,
        };

        ConfigureResourceTypeIds();
        _fhirModel.GetResourceTypeId("Observation").Returns((short)3);
        _fhirModel.GetResourceTypeId("Patient").Returns((short)1);
        _fhirModel.GetSearchParamId(includeParameterUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(tagParameterUrl).Returns((short)42);

        // Act
        sqlExpression = (SqlRootExpression)sqlExpression.AcceptVisitor(IncludeRewriter.Instance);
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        // Assert
        string generatedSql = _strBuilder.ToString();
        string includeStatement = Regex.Replace(generatedSql[generatedSql.LastIndexOf(";WITH", StringComparison.Ordinal)..], @"\s+", " ");
        Assert.Contains("cte1 AS ( SELECT * FROM cte0 )", includeStatement, StringComparison.Ordinal);
        Assert.Contains("cte2 AS (SELECT * FROM @FilteredData)", includeStatement, StringComparison.Ordinal);
        string[] branches = includeStatement.Split(",cte", StringSplitOptions.None);
        string firstBranch = Assert.Single(branches, b => b.StartsWith("3 AS ", StringComparison.Ordinal));
        Assert.Contains("refSource.SearchParamId = 40", firstBranch, StringComparison.Ordinal);
        Assert.Contains("refSource.ReferenceResourceTypeId = 1", firstBranch, StringComparison.Ordinal);
        Assert.Contains(ScopePredicate(reversed), firstBranch, StringComparison.Ordinal);

        // The iteration must use the first include's limit for its source, but the replayed scope for its candidate.
        string iterateBranch = Assert.Single(branches, b => b.StartsWith("5 AS ", StringComparison.Ordinal));
        string source = reversed ? "refSource" : "refTarget";
        Assert.Contains($"EXISTS (SELECT * FROM cte4 WHERE {source}.ResourceTypeId = T1 AND {source}.ResourceSurrogateId = Sid1)", iterateBranch, StringComparison.Ordinal);
        Assert.Contains(ScopePredicate(!reversed), iterateBranch, StringComparison.Ordinal);
        if (!allTypes)
        {
            // A forward iteration still filters its Observation source, not its candidate by the static type list.
            Assert.Contains("refSource.ResourceTypeId IN (3)", iterateBranch, StringComparison.Ordinal);
            Assert.DoesNotContain("refSource.ReferenceResourceTypeId IN (", iterateBranch, StringComparison.Ordinal);
        }

        static string ScopePredicate(bool isReverse) => isReverse
            ? "EXISTS (SELECT * FROM cte1 WHERE refSource.ResourceTypeId = T1 AND refSource.ResourceSurrogateId = Sid1)"
            : "EXISTS (SELECT * FROM cte1 WHERE refSource.ReferenceResourceTypeId = T1 AND refTarget.ResourceSurrogateId = Sid1)";
    }
}
