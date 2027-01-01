// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using SqlParameter = Microsoft.Data.SqlClient.SqlParameter;
using SqlParameterCollection = Microsoft.Data.SqlClient.SqlParameterCollection;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

/// <summary>
/// Shared fixture, helpers, and coordinator tests for <see cref="SqlQueryGenerator"/>: query-shape annotation and hashing, reference predicates, chain links, and chained sort.
/// </summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Collection(ModelInfoProviderSerialCollection.Name)]
public partial class SqlQueryGeneratorTests : IClassFixture<ModelInfoProviderFixture>
{
    private readonly ISqlServerFhirModel _fhirModel;
    private readonly SearchParamTableExpressionQueryGeneratorFactory _queryGeneratorFactory;
    private readonly SchemaInformation _schemaInformation = new(SchemaVersionConstants.Min, SchemaVersionConstants.Max);
    private readonly IndentedStringBuilder _strBuilder = new(new StringBuilder());
    private readonly SqlQueryGenerator _queryGenerator;
    private readonly SqlParameterCollection _sqlParameters;

    public SqlQueryGeneratorTests(ModelInfoProviderFixture modelInfoProviderFixture)
    {
        _ = modelInfoProviderFixture;
        _fhirModel = Substitute.For<ISqlServerFhirModel>();

        // Create real instances instead of mocking since factory is internal
        var searchParameterToSearchValueTypeMap = new SearchParameterToSearchValueTypeMap();
        _queryGeneratorFactory = new SearchParamTableExpressionQueryGeneratorFactory(searchParameterToSearchValueTypeMap);

        _schemaInformation.Current = SchemaVersionConstants.Max;

        using Data.SqlClient.SqlCommand command = new();
        _sqlParameters = command.Parameters;
        HashingSqlQueryParameterManager parameters = new(new SqlQueryParameterManager(command.Parameters));

        _queryGenerator = new(
            _strBuilder,
            parameters,
            _fhirModel,
            _schemaInformation,
            _queryGeneratorFactory,
            false,
            false);
    }

    [Fact]
    public void GivenGeneratedSql_WhenNormalizedQueryShapeAdded_ThenHashCommentContainsSafeQueryShapeWithoutChangingHash()
    {
        // Arrange
        const string rawValue = "Alice-Recognizable-Value";
        const string normalizedQuery = "Patient?birthdate&name";
        var (generator, sqlWithoutAnnotation) = GenerateSqlWithHashedParameter(rawValue);
        var queryHashCalculator = new SqlQueryHashCalculator();

        // Act
        string sqlWithAnnotation = generator.CalculateHashThenAddNormalizedQueryShape(
            sqlWithoutAnnotation,
            normalizedQuery,
            queryHashCalculator,
            out string queryHash);

        // Assert
        Assert.Contains($" fhir={normalizedQuery} */", sqlWithAnnotation, StringComparison.Ordinal);
        Assert.DoesNotContain(rawValue, sqlWithAnnotation, StringComparison.Ordinal);
        Assert.Equal(
            SqlServerSearchService.ExtractParameterHash(sqlWithoutAnnotation),
            SqlServerSearchService.ExtractParameterHash(sqlWithAnnotation));
        Assert.Equal(queryHashCalculator.CalculateHash(sqlWithoutAnnotation), queryHash);
    }

    [Theory]
    [InlineData("")]
    [InlineData("SET STATISTICS IO ON;\r\nSET STATISTICS TIME ON;\r\nDECLARE @preamble int = 1;\r\n")]
    public void GivenQueryPlanReuse_WhenNormalizedQueryShapesDiffer_ThenShapesAreInsideStatementsWithoutChangingHash(string preamble)
    {
        // Arrange
        const string rawValue = "Alice-Recognizable-Value";
        var (generator, sqlWithoutHashComment) = GenerateSqlWithHashedParameter(rawValue, reuseQueryPlans: true, preamble: preamble);
        var queryHashCalculator = new SqlQueryHashCalculator();

        // Act
        string patientSql = generator.CalculateHashThenAddNormalizedQueryShape(
            sqlWithoutHashComment,
            "Patient?name",
            queryHashCalculator,
            out string patientQueryHash);
        string observationSql = generator.CalculateHashThenAddNormalizedQueryShape(
            sqlWithoutHashComment,
            "Observation?code",
            queryHashCalculator,
            out string observationQueryHash);

        // Assert
        Assert.DoesNotContain(SqlQueryGenerator.ParametersHashStart, sqlWithoutHashComment, StringComparison.Ordinal);
        Assert.Contains("/* fhir=Patient?name */", patientSql, StringComparison.Ordinal);
        Assert.Contains("/* fhir=Observation?code */", observationSql, StringComparison.Ordinal);
        Assert.True(patientSql.IndexOf("/* fhir=", StringComparison.Ordinal) > patientSql.IndexOf(";WITH", StringComparison.Ordinal));
        Assert.True(patientSql.IndexOf("/* fhir=", StringComparison.Ordinal) < patientSql.IndexOf("SELECT * FROM (", StringComparison.Ordinal));
        Assert.Equal(sqlWithoutHashComment, patientSql.Replace("/* fhir=Patient?name */ ", string.Empty, StringComparison.Ordinal));
        Assert.Equal(sqlWithoutHashComment, observationSql.Replace("/* fhir=Observation?code */ ", string.Empty, StringComparison.Ordinal));
        Assert.Equal(queryHashCalculator.CalculateHash(sqlWithoutHashComment), patientQueryHash);
        Assert.Equal(patientQueryHash, observationQueryHash);
        Assert.DoesNotContain(rawValue, patientSql, StringComparison.Ordinal);
        Assert.DoesNotContain(rawValue, observationSql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void GivenNoParametersToHash_WhenShapeAdded_ThenSelectAndCountShapesAreInsideStatements(bool withCtes, bool countOnly)
    {
        // Arrange
        var (generator, queryText) = GenerateSqlWithHashedParameter(null, withCtes: withCtes, countOnly: countOnly);
        var calculator = Substitute.For<ISqlQueryHashCalculator>();
        calculator.CalculateHash(queryText).Returns("original-hash");

        // Act
        string annotated = generator.CalculateHashThenAddNormalizedQueryShape(queryText, "Patient", calculator, out string hash);

        // Assert
        calculator.Received(1).CalculateHash(queryText);
        Assert.Equal("original-hash", hash);
        Assert.DoesNotContain(SqlQueryGenerator.ParametersHashStart, annotated, StringComparison.Ordinal);
        Assert.Contains("/* fhir=Patient */", annotated, StringComparison.Ordinal);
        Assert.Equal(queryText, annotated.Replace("/* fhir=Patient */ ", string.Empty, StringComparison.Ordinal));
        if (withCtes)
        {
            Assert.True(annotated.IndexOf("/* fhir=", StringComparison.Ordinal) > annotated.IndexOf(";WITH", StringComparison.Ordinal));
        }
        else
        {
            Assert.StartsWith("SELECT /* fhir=Patient */ ", annotated.TrimStart(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "")]
    [InlineData(true, null)]
    [InlineData(true, "")]
    public void GivenEmptyShape_WhenSqlGenerated_ThenSqlAndHashAreUnchanged(bool reuseQueryPlans, string shape)
    {
        // Arrange
        var (generator, queryText) = GenerateSqlWithHashedParameter("value", reuseQueryPlans);
        var calculator = new SqlQueryHashCalculator();

        // Act
        string annotated = generator.CalculateHashThenAddNormalizedQueryShape(queryText, shape, calculator, out string hash);

        // Assert
        Assert.Equal(queryText, annotated);
        Assert.Equal(calculator.CalculateHash(queryText), hash);
    }

    [Fact]
    public void GivenSameShapeWithDifferentValuesAndNameOrder_WhenPlansReused_ThenSqlAndHashAreIdentical()
    {
        // Arrange
        var (firstGenerator, firstSql) = GenerateSqlWithHashedParameter("Alice", reuseQueryPlans: true);
        var (secondGenerator, secondSql) = GenerateSqlWithHashedParameter("Bob", reuseQueryPlans: true);
        string firstShape = FhirQueryNormalizer.Normalize("Patient", ["name", "birthdate"]);
        string secondShape = FhirQueryNormalizer.Normalize("Patient", ["birthdate", "name"]);
        var calculator = new SqlQueryHashCalculator();

        // Act
        string first = firstGenerator.CalculateHashThenAddNormalizedQueryShape(firstSql, firstShape, calculator, out string firstHash);
        string second = secondGenerator.CalculateHashThenAddNormalizedQueryShape(secondSql, secondShape, calculator, out string secondHash);

        // Assert
        Assert.Contains("/* fhir=Patient?birthdate&name */", first, StringComparison.Ordinal);
        Assert.Equal(first, second);
        Assert.Equal(firstHash, secondHash);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void GivenIncludesAndUnions_WhenShapeAdded_ThenBothStatementsAreAnnotated(
        bool reuseQueryPlans,
        bool withUnion,
        bool smartScopes)
    {
        // Arrange
        const string shape = "Observation?_include&subject";
        var referenceParameter = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"),
            null,
            "Observation.subject",
            ["Patient"]);
        var include = new IncludeExpression(["Observation"], referenceParameter, "Observation", "Patient", null, false, false, false);
        var tables = new List<SearchParamTableExpression>();
        if (withUnion)
        {
            var union = Expression.Union(
                UnionOperator.All,
                [
                    Expression.SearchParameter(referenceParameter, Expression.StringEquals(FieldName.ReferenceResourceId, null, "patient-a", false)),
                    Expression.SearchParameter(referenceParameter, Expression.StringEquals(FieldName.ReferenceResourceId, null, "patient-b", false)),
                ]);
            union.IsSmartV2UnionExpressionForScopesSearchParameters = smartScopes;
            tables.Add(new SearchParamTableExpression(ReferenceQueryGenerator.Instance, Expression.And(union), SearchParamTableExpressionKind.Normal));
        }
        else
        {
            tables.Add(new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All));
        }

        tables.Add(new SearchParamTableExpression(IncludeQueryGenerator.Instance, include, SearchParamTableExpressionKind.Include));
        tables.Add(new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeLimit));
        tables.Add(new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeUnionAll));
        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(referenceParameter.Url).Returns((short)40);
        using Data.SqlClient.SqlCommand command = new();
        var parameters = new HashingSqlQueryParameterManager(new SqlQueryParameterManager(command.Parameters));
        parameters.AddParameter("filter-value", includeInHash: true);
        var generator = new SqlQueryGenerator(_strBuilder, parameters, _fhirModel, _schemaInformation, _queryGeneratorFactory, reuseQueryPlans, false);
        generator.VisitSqlRoot(new SqlRootExpression(tables, []), new SearchOptions { Sort = [], ResourceVersionTypes = ResourceVersionType.Latest });
        SqlCommandSimplifier.RemoveRedundantParameters(_strBuilder, command.Parameters, NullLogger.Instance);
        string queryText = _strBuilder.ToString();
        var calculator = new SqlQueryHashCalculator();

        // Act
        string annotated = generator.CalculateHashThenAddNormalizedQueryShape(queryText, shape, calculator, out string hash);

        // Assert
        var fragments = SqlServerSearchService.SplitIntoSearchFragments(annotated);
        Assert.Equal(2, fragments.Count);
        Assert.All(fragments, fragment => Assert.Contains($"fhir={shape}", fragment, StringComparison.Ordinal));
        Assert.Equal(reuseQueryPlans ? 0 : smartScopes ? 2 : 1, annotated.Split(SqlQueryGenerator.ParametersHashStart).Length - 1);
        Assert.Equal(
            queryText,
            annotated.Replace($"/* fhir={shape} */ ", string.Empty, StringComparison.Ordinal).Replace($" fhir={shape}", string.Empty, StringComparison.Ordinal));
        Assert.Equal(calculator.CalculateHash(queryText), hash);
    }

    [Fact]
    public void GivenReferenceSearchParameterWithMultipleTargetTypes_WhenSqlGenerated_ThenSqlIncludesOrClauseForReferenceResourceTypeId()
    {
        // Setup mock to return resource type IDs
        _fhirModel.TryGetResourceTypeId("Patient", out Arg.Any<short>())
            .Returns(x =>
            {
                x[1] = (short)1;
                return true;
            });
        _fhirModel.TryGetResourceTypeId("Practitioner", out Arg.Any<short>())
            .Returns(x =>
            {
                x[1] = (short)2;
                return true;
            });
        _fhirModel.GetSearchParamId(Arg.Any<Uri>()).Returns((short)100);

        // Create a reference search parameter with multiple target types (like Observation.patient)
        var referenceParam = new SearchParameterInfo(
            "patient",
            "patient",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Observation-patient"),
            null,
            "Observation.subject",
            new[] { "Patient", "Practitioner" });

        // Create expression with OR of multiple target types + IS NULL (simulating UntypedReferenceRewriter output)
        Expression predicate = Expression.SearchParameter(
            referenceParam,
            Expression.And(
                Expression.StringEquals(FieldName.ReferenceResourceId, null, "test-id", false),
                Expression.Or(
                    Expression.StringEquals(FieldName.ReferenceResourceType, null, "Patient", false),
                    Expression.StringEquals(FieldName.ReferenceResourceType, null, "Practitioner", false),
                    Expression.Missing(FieldName.ReferenceResourceType, null))));

        var queryGenerator = predicate.AcceptVisitor(_queryGeneratorFactory, null);
        SqlRootExpression sqlExpression = new([new(queryGenerator, predicate, SearchParamTableExpressionKind.Normal)], new List<SearchParameterExpressionBase>());
        SearchOptions searchOptions = new()
        {
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.Latest,
        };

        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        string generatedSql = _strBuilder.ToString();

        // Verify the SQL contains ReferenceResourceTypeId with OR clause and IS NULL
        // This confirms that the VisitMultiary method in SearchParameterQueryGenerator
        // correctly handles the OR expression generated by UntypedReferenceRewriter
        Assert.Contains("ReferenceResourceTypeId", generatedSql);
        Assert.Contains(" OR ", generatedSql);
        Assert.Contains("IS NULL", generatedSql);

        // Verify both target resource type IDs appear as separate equality checks
        // Patient=1 and Practitioner=2, each generating "ReferenceResourceTypeId = @pN"
        int typeIdOccurrences = generatedSql.Split("ReferenceResourceTypeId").Length - 1;
        Assert.True(typeIdOccurrences >= 3, $"Expected ReferenceResourceTypeId to appear at least 3 times (2 type equality checks + 1 IS NULL), but found {typeIdOccurrences} in: {generatedSql}");

        // Verify both type IDs were passed as parameters by checking the mock was called
        _fhirModel.Received(1).TryGetResourceTypeId("Patient", out Arg.Any<short>());
        _fhirModel.Received(1).TryGetResourceTypeId("Practitioner", out Arg.Any<short>());
    }

    [Fact]
    public void GivenCompartmentMembership_WhenSqlGenerated_ThenReferenceIdentityUsesTheSameLocalIndexRow()
    {
        var subject = new SearchParameterInfo(
            "subject", "subject", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"));
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "Observation",
            new HashSet<string> { "subject" },
            new Dictionary<string, SearchParameterInfo> { ["subject"] = subject });
        _fhirModel.TryGetResourceTypeId(Arg.Any<string>(), out Arg.Any<short>())
            .Returns(call =>
            {
                call[1] = (short)1;
                return true;
            });
        _fhirModel.GetSearchParamId(subject.Url).Returns((short)100);
        Expression predicate = Assert.Single(rewriter.BuildCompartmentSearchExpressionsGroup(
            Expression.CompartmentSearch("Patient", "patient-a", new[] { "Observation" })));
        var generator = predicate.AcceptVisitor(_queryGeneratorFactory);
        SqlRootExpression root = new([new(generator, predicate, SearchParamTableExpressionKind.Normal)], []);

        _queryGenerator.VisitSqlRoot(root, new SearchOptions { Sort = [], ResourceVersionTypes = ResourceVersionType.Latest });

        string sql = _strBuilder.ToString();
        Match referenceRow = Regex.Match(sql, @"FROM dbo\.ReferenceSearchParam\r?\n(?<predicate>[\s\S]*?)\r?\n\)");
        Assert.True(referenceRow.Success, sql);
        string predicateSql = referenceRow.Groups["predicate"].Value;
        Assert.Contains("AND BaseUri IS NULL", predicateSql);
        Assert.Contains("AND ReferenceResourceTypeId = ", predicateSql);
        Assert.Contains("AND ReferenceResourceId = ", predicateSql);
        Assert.Contains("SearchParamId = ", predicateSql);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void GivenChainSourceDeduplicationConfiguration_WhenBound_ThenDefaultAndExplicitSettingsAreSupported(string value, bool expected)
    {
        // Arrange
        var settings = new Dictionary<string, string>();
        if (value != null)
        {
            settings["FhirSqlServer:EnableChainSourceDeduplication"] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var options = new FhirSqlServerConfiguration();

        // Act
        configuration.GetSection("FhirSqlServer").Bind(options);

        // Assert
        Assert.Equal(expected, options.EnableChainSourceDeduplication);
    }

    [Fact]
    public void GivenChainedSort_WhenSqlGenerated_ThenItIsRejected()
    {
        // Arrange
        (SqlRootExpression expression, SearchOptions options) = CreateChainedSortQuery(SearchParamTableExpressionKind.Sort);

        // Act / Assert
        var error = Assert.Throws<InvalidOperationException>(() => _queryGenerator.VisitSqlRoot(expression, options));
        Assert.Equal("Multiple chain level is not possible.", error.Message);
    }

    [Fact]
    public void GivenChainedSortWithFilter_WhenSqlGenerated_ThenTheChainTargetIsBound()
    {
        // Arrange
        (SqlRootExpression expression, SearchOptions options) = CreateChainedSortQuery(SearchParamTableExpressionKind.SortWithFilter);

        // Act
        _queryGenerator.VisitSqlRoot(expression, options);

        // Assert
        string sql = _strBuilder.ToString();
        Assert.Contains("Text AS SortValue", sql);
        Assert.Contains("IsMax = 1", sql);
        Assert.Contains("EXISTS (SELECT * FROM cte0 WHERE ResourceTypeId = T2 AND ResourceSurrogateId = Sid2)", sql);
        Assert.Equal(new object[] { "smith", "stone", 42L }, _sqlParameters.Cast<SqlParameter>().Select(p => p.Value));
        string boundary = _sqlParameters[1].ParameterName;
        string tieBreaker = _sqlParameters[2].ParameterName;
        Assert.Contains($"((Text = {boundary} AND ResourceSurrogateId > {tieBreaker}) OR Text < {boundary})", sql);
    }

    private static (SqlRootExpression Expression, SearchOptions Options) CreateChainedSortQuery(SearchParamTableExpressionKind sortKind)
    {
        var reference = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"));
        var name = new SearchParameterInfo("name", "name", SearchParamType.String, new Uri("http://hl7.org/fhir/SearchParameter/Patient-name"));
        var chain = new SqlChainLinkExpression(["Observation"], reference, ["Patient"], reversed: false);
        var filter = Expression.SearchParameter(name, Expression.StringEquals(FieldName.String, null, "smith", false));
        SqlRootExpression expression = new(
            [
                new(ChainLinkQueryGenerator.Instance, chain, SearchParamTableExpressionKind.Chain, chainLevel: 1),
                new(StringQueryGenerator.Instance, filter, sortKind, chainLevel: 1),
            ],
            []);
        return (expression, new SearchOptions { Sort = [(name, SortOrder.Descending)], ContinuationToken = "[\"stone\",42]" });
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(5, false)]
    [InlineData(5, true)]
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(5, false, false)]
    [InlineData(5, true, false)]
    [InlineData(5, false, null)]
    [InlineData(5, true, null)]
    public void GivenIndependentChains_WhenSqlGenerated_ThenPredecessorOnlyEstablishesSourceExistence(int chainCount, bool reversed, bool? enabled = true)
    {
        // Arrange
        var reference = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"),
            null,
            "Observation.subject",
            ["Patient"]);
        _fhirModel.GetResourceTypeId("Observation").Returns((short)10);
        _fhirModel.GetResourceTypeId("Patient").Returns((short)11);
        _fhirModel.GetSearchParamId(reference.Url).Returns((short)20);
        var tables = new List<SearchParamTableExpression>
        {
            new(null, null, SearchParamTableExpressionKind.All),
        };
        for (int i = 0; i < chainCount; i++)
        {
            tables.Add(new SearchParamTableExpression(
                ChainLinkQueryGenerator.Instance,
                new SqlChainLinkExpression(["Observation"], reference, ["Patient"], reversed),
                SearchParamTableExpressionKind.Chain,
                chainLevel: 1));
        }

        // Act
        using Data.SqlClient.SqlCommand command = new();
        var parameters = new HashingSqlQueryParameterManager(new SqlQueryParameterManager(command.Parameters));
        var generator = enabled.HasValue
            ? new SqlQueryGenerator(_strBuilder, parameters, _fhirModel, _schemaInformation, _queryGeneratorFactory, false, false, enableChainSourceDeduplication: enabled.Value)
            : new SqlQueryGenerator(_strBuilder, parameters, _fhirModel, _schemaInformation, _queryGeneratorFactory, false, false);
        generator.VisitSqlRoot(new SqlRootExpression(tables, []), new SearchOptions
        {
            Sort = [],
            CountOnly = true,
            ResourceVersionTypes = ResourceVersionType.Latest,
        });

        // Assert
        string sql = _strBuilder.ToString();
        string alias = reversed ? "refTarget" : "refSource";
        if (chainCount == 1)
        {
            Assert.Contains($"EXISTS (SELECT * FROM cte0 WHERE {alias}.ResourceTypeId = T1 AND {alias}.ResourceSurrogateId = Sid1)", sql);
        }
        else
        {
            for (int i = 0; i < chainCount; i++)
            {
                if (enabled == true)
                {
                    Assert.Contains($"JOIN (SELECT DISTINCT T1, Sid1 FROM cte{i}) predecessor ON {alias}.ResourceTypeId = T1 AND {alias}.ResourceSurrogateId = Sid1", sql);
                    Assert.DoesNotContain($"JOIN cte{i} ON {alias}.ResourceTypeId = T1", sql);
                }
                else
                {
                    Assert.Contains($"JOIN cte{i} ON {alias}.ResourceTypeId = T1 AND {alias}.ResourceSurrogateId = Sid1", sql);
                    Assert.DoesNotContain(") predecessor", sql);
                }
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void GivenNestedChain_WhenSqlGenerated_ThenTargetBindingIsPreserved(bool reversed, bool enabled)
    {
        // Arrange
        var reference = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"),
            null,
            "Observation.subject",
            ["Patient"]);
        var tables = new List<SearchParamTableExpression> { new(null, null, SearchParamTableExpressionKind.All) };
        for (int level = 1; level <= 5; level++)
        {
            tables.Add(new SearchParamTableExpression(
                ChainLinkQueryGenerator.Instance,
                new SqlChainLinkExpression(["Observation"], reference, ["Patient"], reversed),
                SearchParamTableExpressionKind.Chain,
                level));
        }

        // Act
        using Data.SqlClient.SqlCommand command = new();
        var generator = new SqlQueryGenerator(
            _strBuilder,
            new HashingSqlQueryParameterManager(new SqlQueryParameterManager(command.Parameters)),
            _fhirModel,
            _schemaInformation,
            _queryGeneratorFactory,
            false,
            false,
            enableChainSourceDeduplication: enabled);
        generator.VisitSqlRoot(new SqlRootExpression(tables, []), new SearchOptions
        {
            Sort = [],
            CountOnly = true,
            ResourceVersionTypes = ResourceVersionType.Latest,
        });

        // Assert
        string sql = _strBuilder.ToString();
        Assert.Contains(enabled ? "JOIN (SELECT DISTINCT T1, Sid1 FROM cte0) predecessor" : "JOIN cte0 ON", sql);
        string alias = reversed ? "refTarget" : "refSource";
        for (int i = 1; i < 5; i++)
        {
            Assert.Contains($"JOIN cte{i} ON {alias}.ResourceTypeId = T2 AND {alias}.ResourceSurrogateId = Sid2", sql);
        }
    }

    [Fact]
    public void GivenSmartScopeUnionAsTheOnlyPredicate_WhenSqlGenerated_ThenEachScopeIsAUnionAllBranch()
    {
        // Arrange - a system-level search with no _type and two filtered wildcard scopes: the union is the sole predicate.
        var tagUrl = new Uri("http://hl7.org/fhir/SearchParameter/Resource-tag");
        var tag = new SearchParameterInfo("_tag", "_tag", SearchParamType.Token, tagUrl, null, "Resource.meta.tag", ["Resource"]);

        Expression CreateLeg(string value)
        {
            var parameterAnd = Expression.And(Expression.SearchParameter(tag, Expression.StringEquals(FieldName.TokenCode, null, value, false)));
            parameterAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
            var scopeAnd = Expression.And(parameterAnd);
            scopeAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
            return scopeAnd;
        }

        var smartUnion = Expression.Union(UnionOperator.All, [CreateLeg("alpha"), CreateLeg("beta")]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        SqlRootExpression sqlExpression = new(
            [new SearchParamTableExpression(TokenQueryGenerator.Instance, smartUnion, SearchParamTableExpressionKind.Normal)],
            []);

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(tagUrl).Returns((short)42);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, new SearchOptions { Sort = [], CountOnly = true, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert - each scope is its own CTE, and the CTEs are combined with UNION ALL.
        string generatedSql = _strBuilder.ToString();
        Assert.Matches(@"cte2 AS\s*\(\s*SELECT [^)]*FROM cte0\s+UNION ALL\s+SELECT [^)]*FROM cte1", generatedSql);
    }

    [Theory]
    [InlineData(SortOrder.Ascending)]
    [InlineData(SortOrder.Descending)]
    public void GivenSmartScopeUnionFilteringOnTheSortParameter_WhenSortRewritten_ThenTheUnionIsUnchangedAndMissingValuesAreStillSearched(SortOrder sortOrder)
    {
        SearchParamTableExpressionKind expectedAddedKind = sortOrder == SortOrder.Ascending ? SearchParamTableExpressionKind.NotExists : SearchParamTableExpressionKind.Sort;

        // Arrange - Observation?_sort=date with scopes system/*.rs?date=2025 and system/*.rs?date=2026.
        var dateUrl = new Uri("http://hl7.org/fhir/SearchParameter/clinical-date");
        var date = new SearchParameterInfo("date", "date", SearchParamType.Date, dateUrl, null, "Observation.effective", ["Observation"]);

        Expression CreateLeg(int year)
        {
            var parameterAnd = Expression.And(Expression.SearchParameter(date, Expression.GreaterThanOrEqual(FieldName.DateTimeStart, null, new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero))));
            parameterAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
            var scopeAnd = Expression.And(parameterAnd);
            scopeAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
            return scopeAnd;
        }

        var smartUnion = Expression.Union(UnionOperator.All, [CreateLeg(2025), CreateLeg(2026)]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        SqlRootExpression sqlExpression = new(
            [new SearchParamTableExpression(DateTimeQueryGenerator.Instance, smartUnion, SearchParamTableExpressionKind.Normal)],
            []);
        var searchOptions = new SqlSearchOptions(new SearchOptions
        {
            MaxItemCount = 10,
            Sort = [(date, sortOrder)],
            SearchParameters = [],
            UnsupportedSearchParams = [],
            ResourceVersionTypes = ResourceVersionType.Latest,
        });

        // Act
        var rewritten = (SqlRootExpression)new SortRewriter(_queryGeneratorFactory).VisitSqlRoot(sqlExpression, searchOptions);

        // Assert - one scope filtering on the sort parameter does not mean every result has a value for it.
        Assert.Equal(2, rewritten.SearchParamTableExpressions.Count);
        Assert.Same(smartUnion, rewritten.SearchParamTableExpressions[0].Predicate);
        Assert.Equal(expectedAddedKind, rewritten.SearchParamTableExpressions[1].Kind);
        Assert.False(searchOptions.IsSortWithFilter);
    }

    [Fact]
    public void GivenSmartScopeUnionFollowedByChain_WhenChainTargetPredicateGenerated_ThenItJoinsOnChainTarget()
    {
        // Arrange - Observation?subject:Patient.gender=male where the Observation scope adds a SMART union.
        var statusUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-status");
        var subjectUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var genderUrl = new Uri("http://hl7.org/fhir/SearchParameter/individual-gender");
        var status = new SearchParameterInfo("status", "status", SearchParamType.Token, statusUrl, null, "Observation.status", ["Observation"]);
        var subject = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, subjectUrl, null, "Observation.subject", ["Patient"]);
        var gender = new SearchParameterInfo("gender", "gender", SearchParamType.Token, genderUrl, null, "Patient.gender", ["Patient"]);

        var individualAnd = Expression.And(Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false)));
        individualAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var scopeAnd = Expression.And(individualAnd);
        scopeAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var smartUnion = Expression.Union(UnionOperator.All, [scopeAnd]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(
                    ChainLinkQueryGenerator.Instance,
                    new SqlChainLinkExpression(["Observation"], subject, ["Patient"], false),
                    SearchParamTableExpressionKind.Chain,
                    chainLevel: 1),
                new SearchParamTableExpression(
                    TokenQueryGenerator.Instance,
                    Expression.SearchParameter(gender, Expression.StringEquals(FieldName.TokenCode, null, "male", false)),
                    SearchParamTableExpressionKind.Normal,
                    chainLevel: 1),
            ],
            []);

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(statusUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(subjectUrl).Returns((short)41);
        _fhirModel.GetSearchParamId(genderUrl).Returns((short)42);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, new SearchOptions { Sort = [], CountOnly = true, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert - the chain CTE projects the Observation as T1/Sid1 and the Patient as T2/Sid2;
        // the chain-target predicate must bind to the Patient.
        string generatedSql = _strBuilder.ToString();
        string tokenCte = generatedSql.Substring(generatedSql.LastIndexOf("FROM dbo.TokenSearchParam", StringComparison.Ordinal));
        Assert.Matches(@"^FROM dbo\.TokenSearchParam\s+JOIN cte\d+ ON ResourceTypeId = T2 AND ResourceSurrogateId = Sid2", tokenCte);
    }

    [Fact]
    public void GivenSmartScopeUnionFollowedByChain_WhenChainTargetNumericPredicateIsSplit_ThenBothBranchesJoinTheChain()
    {
        // Arrange - a numeric chain-target predicate is split into Normal + Concatenation branches.
        var statusUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-status");
        var subjectUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var probabilityUrl = new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-probability");
        var status = new SearchParameterInfo("status", "status", SearchParamType.Token, statusUrl, null, "Observation.status", ["Observation"]);
        var subject = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, subjectUrl, null, "Observation.subject", ["RiskAssessment"]);
        var probability = new SearchParameterInfo("probability", "probability", SearchParamType.Number, probabilityUrl, null, "RiskAssessment.prediction.probability", ["RiskAssessment"]);

        var individualAnd = Expression.And(Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false)));
        individualAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var scopeAnd = Expression.And(individualAnd);
        scopeAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var smartUnion = Expression.Union(UnionOperator.All, [scopeAnd]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(
                    ChainLinkQueryGenerator.Instance,
                    new SqlChainLinkExpression(["Observation"], subject, ["RiskAssessment"], false),
                    SearchParamTableExpressionKind.Chain,
                    chainLevel: 1),
                new SearchParamTableExpression(
                    NumberQueryGenerator.Instance,
                    Expression.SearchParameter(probability, Expression.Equals(FieldName.Number, null, 0.5m)),
                    SearchParamTableExpressionKind.Normal,
                    chainLevel: 1),
                new SearchParamTableExpression(
                    NumberQueryGenerator.Instance,
                    Expression.SearchParameter(probability, Expression.LessThanOrEqual(SqlFieldName.NumberLow, null, 0.5m)),
                    SearchParamTableExpressionKind.Concatenation,
                    chainLevel: 1),
            ],
            []);

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(statusUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(subjectUrl).Returns((short)41);
        _fhirModel.GetSearchParamId(probabilityUrl).Returns((short)43);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, new SearchOptions { Sort = [], CountOnly = true, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert - both numeric branches must restrict on the chain CTE's target (T2/Sid2), not on each other.
        string generatedSql = _strBuilder.ToString();
        string chainCte = Regex.Match(generatedSql, @"(cte\d+) AS\s*\(\s*SELECT[^()]*?FROM dbo\.ReferenceSearchParam", RegexOptions.Singleline).Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(chainCte), generatedSql);

        MatchCollection numberJoins = Regex.Matches(generatedSql, @"FROM dbo\.NumberSearchParam\s+JOIN (cte\d+) ON ResourceTypeId = (\w+) AND ResourceSurrogateId = (\w+)");
        Assert.Equal(2, numberJoins.Count);
        Assert.All(numberJoins, m =>
        {
            Assert.Equal(chainCte, m.Groups[1].Value);
            Assert.Equal("T2", m.Groups[2].Value);
            Assert.Equal("Sid2", m.Groups[3].Value);
        });
    }

    [Fact]
    public void GivenSmartScopeUnion_WhenDirectNumericPredicateIsSplit_ThenBothBranchesJoinTheSameInput()
    {
        // Arrange - RiskAssessment?probability=0.5 after a union of two filtered scopes; the predicate is split into Normal + Concatenation.
        var statusUrl = new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-status");
        var probabilityUrl = new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-probability");
        var status = new SearchParameterInfo("status", "status", SearchParamType.Token, statusUrl, null, "RiskAssessment.status", ["RiskAssessment"]);
        var probability = new SearchParameterInfo("probability", "probability", SearchParamType.Number, probabilityUrl, null, "RiskAssessment.prediction.probability", ["RiskAssessment"]);

        UnionExpression smartUnion = Expression.Union(
            UnionOperator.All,
            [
                CreateSmartScopeAnd(Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false))),
                CreateSmartScopeAnd(Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "amended", false))),
            ]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(
                    NumberQueryGenerator.Instance,
                    Expression.SearchParameter(probability, Expression.Equals(FieldName.Number, null, 0.5m)),
                    SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(
                    NumberQueryGenerator.Instance,
                    Expression.SearchParameter(probability, Expression.LessThanOrEqual(SqlFieldName.NumberLow, null, 0.5m)),
                    SearchParamTableExpressionKind.Concatenation),
            ],
            []);

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(statusUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(probabilityUrl).Returns((short)43);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, new SearchOptions { Sort = [], CountOnly = true, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert - the range branch must restrict the same input as the single-value branch, not the single-value branch itself.
        string generatedSql = _strBuilder.ToString();
        MatchCollection numberJoins = Regex.Matches(generatedSql, @"FROM dbo\.NumberSearchParam\s+WHERE EXISTS \(SELECT \* FROM (cte\d+) WHERE");
        Assert.Equal(2, numberJoins.Count);
        Assert.Equal(numberJoins[0].Groups[1].Value, numberJoins[1].Groups[1].Value);
    }

    [Fact]
    public void GivenSmartScopeUnionFollowedByNestedChain_WhenInnermostNumericPredicateIsSplit_ThenBothBranchesJoinTheInnermostChain()
    {
        // Arrange - Observation?subject:Patient._has:RiskAssessment:subject:probability=0.5 after a SMART union.
        var statusUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-status");
        var subjectUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var riskSubjectUrl = new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-subject");
        var probabilityUrl = new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-probability");
        var status = new SearchParameterInfo("status", "status", SearchParamType.Token, statusUrl, null, "Observation.status", ["Observation"]);
        var subject = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, subjectUrl, null, "Observation.subject", ["Patient"]);
        var riskSubject = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, riskSubjectUrl, null, "RiskAssessment.subject", ["Patient"]);
        var probability = new SearchParameterInfo("probability", "probability", SearchParamType.Number, probabilityUrl, null, "RiskAssessment.prediction.probability", ["RiskAssessment"]);

        var individualAnd = Expression.And(Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false)));
        individualAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var scopeAnd = Expression.And(individualAnd);
        scopeAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var smartUnion = Expression.Union(UnionOperator.All, [scopeAnd]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(
                    ChainLinkQueryGenerator.Instance,
                    new SqlChainLinkExpression(["Observation"], subject, ["Patient"], false),
                    SearchParamTableExpressionKind.Chain,
                    chainLevel: 1),
                new SearchParamTableExpression(
                    ChainLinkQueryGenerator.Instance,
                    new SqlChainLinkExpression(["RiskAssessment"], riskSubject, ["Patient"], true),
                    SearchParamTableExpressionKind.Chain,
                    chainLevel: 2),
                new SearchParamTableExpression(
                    NumberQueryGenerator.Instance,
                    Expression.SearchParameter(probability, Expression.Equals(FieldName.Number, null, 0.5m)),
                    SearchParamTableExpressionKind.Normal,
                    chainLevel: 2),
                new SearchParamTableExpression(
                    NumberQueryGenerator.Instance,
                    Expression.SearchParameter(probability, Expression.LessThanOrEqual(SqlFieldName.NumberLow, null, 0.5m)),
                    SearchParamTableExpressionKind.Concatenation,
                    chainLevel: 2),
            ],
            []);

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(statusUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(subjectUrl).Returns((short)41);
        _fhirModel.GetSearchParamId(riskSubjectUrl).Returns((short)44);
        _fhirModel.GetSearchParamId(probabilityUrl).Returns((short)43);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, new SearchOptions { Sort = [], CountOnly = true, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert - both numeric branches must restrict the innermost chain CTE's target, not each other.
        string generatedSql = _strBuilder.ToString();
        MatchCollection chainCtes = Regex.Matches(generatedSql, @"(cte\d+) AS\s*\(\s*SELECT[^()]*?FROM dbo\.ReferenceSearchParam", RegexOptions.Singleline);
        Assert.Equal(2, chainCtes.Count);
        string innermostChainCte = chainCtes[1].Groups[1].Value;

        MatchCollection numberJoins = Regex.Matches(generatedSql, @"FROM dbo\.NumberSearchParam\s+JOIN (cte\d+) ON ResourceTypeId = (\w+) AND ResourceSurrogateId = (\w+)");
        Assert.Equal(2, numberJoins.Count);
        Assert.All(numberJoins, m =>
        {
            Assert.Equal(innermostChainCte, m.Groups[1].Value);
            Assert.Equal("T2", m.Groups[2].Value);
            Assert.Equal("Sid2", m.Groups[3].Value);
        });
    }

    private (SqlQueryGenerator Generator, string Sql) GenerateSqlWithHashedParameter(
        string parameterValue,
        bool reuseQueryPlans = false,
        string preamble = "",
        bool withCtes = true,
        bool countOnly = false)
    {
        var stringBuilder = new IndentedStringBuilder(new StringBuilder(preamble));
        using Data.SqlClient.SqlCommand command = new();
        var parameters = new HashingSqlQueryParameterManager(new SqlQueryParameterManager(command.Parameters));
        if (parameterValue != null)
        {
            parameters.AddParameter(parameterValue, includeInHash: true);
        }

        var queryGenerator = new SqlQueryGenerator(
            stringBuilder,
            parameters,
            _fhirModel,
            _schemaInformation,
            _queryGeneratorFactory,
            reuseQueryPlans,
            isAsyncOperation: false);
        var sqlExpression = new SqlRootExpression(
            withCtes ? [new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All)] : [],
            new List<SearchParameterExpressionBase>());
        var searchOptions = new SearchOptions
        {
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.Latest,
            CountOnly = countOnly,
        };

        queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);
        SqlCommandSimplifier.RemoveRedundantParameters(stringBuilder, command.Parameters, NullLogger.Instance);

        return (queryGenerator, stringBuilder.ToString());
    }

    private static MultiaryExpression CreateSmartScopeAnd(Expression predicate)
    {
        MultiaryExpression individualAnd = Expression.And(predicate);
        individualAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        MultiaryExpression scopeAnd = Expression.And(individualAnd);
        scopeAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        return scopeAnd;
    }

    private void ConfigureResourceTypeIds()
    {
        var resourceTypeIds = new Dictionary<string, short>(StringComparer.Ordinal)
        {
            ["Patient"] = 1,
            ["Practitioner"] = 2,
            ["Observation"] = 3,
            ["DiagnosticReport"] = 4,
        };

        _fhirModel.TryGetResourceTypeId(Arg.Any<string>(), out Arg.Any<short>())
            .Returns(call =>
            {
                call[1] = resourceTypeIds[(string)call[0]];
                return true;
            });
    }

    private static SqlCompartmentSearchRewriter CreateCompartmentRewriter(
        string resourceType,
        HashSet<string> compartmentParameterCodes,
        IReadOnlyDictionary<string, SearchParameterInfo> searchParameters,
        CompartmentType compartmentType = CompartmentType.Patient)
    {
        ICompartmentDefinitionManager compartmentDefinitionManager = Substitute.For<ICompartmentDefinitionManager>();
        compartmentDefinitionManager.TryGetResourceTypes(compartmentType, out Arg.Any<HashSet<string>>())
            .Returns(call =>
            {
                call[1] = new HashSet<string>(StringComparer.Ordinal) { resourceType };
                return true;
            });
        compartmentDefinitionManager.TryGetSearchParams(resourceType, compartmentType, out Arg.Any<HashSet<string>>())
            .Returns(call =>
            {
                call[2] = compartmentParameterCodes;
                return true;
            });

        ISearchParameterDefinitionManager searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
        searchParameterDefinitionManager.GetSearchParameter(KnownResourceTypes.Resource, SearchParameterNames.ResourceType)
            .Returns(new SearchParameterInfo(SearchParameterNames.ResourceType, SearchParameterNames.ResourceType, SearchParamType.Token, new Uri("http://hl7.org/fhir/SearchParameter/Resource-type")));
        searchParameterDefinitionManager.TryGetSearchParameter(resourceType, Arg.Any<string>(), out Arg.Any<SearchParameterInfo>())
            .Returns(call =>
            {
                bool found = searchParameters.TryGetValue((string)call[1], out SearchParameterInfo parameter);
                call[2] = parameter;
                return found;
            });

        return new SqlCompartmentSearchRewriter(
            new Lazy<ICompartmentDefinitionManager>(() => compartmentDefinitionManager),
            new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager));
    }
}
