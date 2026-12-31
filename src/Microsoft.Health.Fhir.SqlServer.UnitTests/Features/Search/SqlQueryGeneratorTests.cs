// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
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
using Xunit.Sdk;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Collection(ModelInfoProviderSerialCollection.Name)]
public class SqlQueryGeneratorTests : IClassFixture<ModelInfoProviderFixture>
{
    private readonly ISqlServerFhirModel _fhirModel;
    private readonly SearchParamTableExpressionQueryGeneratorFactory _queryGeneratorFactory;
    private readonly SchemaInformation _schemaInformation = new(SchemaVersionConstants.Min, SchemaVersionConstants.Max);
    private readonly IndentedStringBuilder _strBuilder = new(new StringBuilder());
    private readonly SqlQueryGenerator _queryGenerator;

    public SqlQueryGeneratorTests(ModelInfoProviderFixture modelInfoProviderFixture)
    {
        _ = modelInfoProviderFixture;
        _fhirModel = Substitute.For<ISqlServerFhirModel>();

        // Create real instances instead of mocking since factory is internal
        var searchParameterToSearchValueTypeMap = new SearchParameterToSearchValueTypeMap();
        _queryGeneratorFactory = new SearchParamTableExpressionQueryGeneratorFactory(searchParameterToSearchValueTypeMap);

        _schemaInformation.Current = SchemaVersionConstants.Max;

        using Data.SqlClient.SqlCommand command = new();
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
    public void GivenASearchTypeLatestResources_WhenSqlGenerated_ThenSqlFiltersForLatestOnly()
    {
        Expression predicate = Expression.And([new SearchParameterExpression(new SearchParameterInfo("_type", "_type"), new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false))]);
        SqlRootExpression sqlExpression = new([new(null, predicate, SearchParamTableExpressionKind.All)], new List<SearchParameterExpressionBase>());
        SearchOptions searchOptions = new()
        {
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.Latest,
        };

        var output = _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        Assert.Contains("IsHistory = 0", _strBuilder.ToString());
        Assert.Contains("IsDeleted = 0", _strBuilder.ToString());
    }

    [Fact]
    public void GivenASearchTypeForSoftDeletedOnly_WhenSqlGenerated_ThenFilterForSoftDeletedInSql()
    {
        Expression predicate = Expression.And([new SearchParameterExpression(new SearchParameterInfo("_type", "_type"), new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false))]);
        SqlRootExpression sqlExpression = new([new(null, predicate, SearchParamTableExpressionKind.All)], new List<SearchParameterExpressionBase>());
        SearchOptions searchOptions = new()
        {
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.SoftDeleted,
        };

        var output = _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        Assert.Contains("IsDeleted = 1", _strBuilder.ToString());
    }

    [Fact]
    public void GivenASearchTypeForHistoryOnly_WhenSqlGenerated_ThenFilterForHistoryInSql()
    {
        Expression predicate = Expression.And([new SearchParameterExpression(new SearchParameterInfo("_type", "_type"), new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false))]);
        SqlRootExpression sqlExpression = new([new(null, predicate, SearchParamTableExpressionKind.All)], new List<SearchParameterExpressionBase>());
        SearchOptions searchOptions = new()
        {
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.History,
        };

        var output = _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        Assert.Contains("History = 1", _strBuilder.ToString());
    }

    [Fact]
    public void GivenASearchTypeForLatestHistorySoftDeleted_WhenSqlGenerated_ThenFiltersArentInSql()
    {
        Expression predicate = Expression.And([new SearchParameterExpression(new SearchParameterInfo("_type", "_type"), new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false))]);
        SqlRootExpression sqlExpression = new([new(null, predicate, SearchParamTableExpressionKind.All)], new List<SearchParameterExpressionBase>());
        SearchOptions searchOptions = new()
        {
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.Latest | ResourceVersionType.History | ResourceVersionType.SoftDeleted,
        };

        var output = _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        Assert.DoesNotContain("IsHistory =", _strBuilder.ToString());
        Assert.DoesNotContain("IsDeleted =", _strBuilder.ToString());
    }

    [Fact]
    public void GivenASearchTypeForHistorySoftDeleted_WhenSqlGenerated_ThenSqlFiltersOutLatest()
    {
        Expression predicate = Expression.And([new SearchParameterExpression(new SearchParameterInfo("_type", "_type"), new StringExpression(StringOperator.Equals, FieldName.String, null, "Patient", false))]);
        SqlRootExpression sqlExpression = new([new(null, predicate, SearchParamTableExpressionKind.All)], new List<SearchParameterExpressionBase>());
        SearchOptions searchOptions = new()
        {
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.History | ResourceVersionType.SoftDeleted,
        };

        var output = _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        Assert.Contains("IsHistory = 1", _strBuilder.ToString());
        Assert.Contains("IsDeleted = 1", _strBuilder.ToString());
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
    [InlineData(false, "refTarget")]
    [InlineData(true, "refSource")]
    public void GivenSmartCompartmentInclude_WhenSqlGenerated_ThenCandidateMembershipIsCheckedBeforeBranchLimit(
        bool reversed,
        string candidateAlias)
    {
        // Arrange
        var includeParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var membershipParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/DiagnosticReport-subject");
        var includeParameter = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            includeParameterUrl,
            null,
            "Observation.subject",
            ["Patient"]);
        var includeExpression = new IncludeExpression(
            ["Observation"],
            includeParameter,
            "Observation",
            "Patient",
            null,
            false,
            reversed,
            false);
        var membership = new SmartCompartmentMembershipContext(
            "Patient",
            "patient-a",
            ["Practitioner"],
            [new SmartCompartmentMembershipRule("DiagnosticReport", [membershipParameterUrl])]);
        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, includeExpression, SearchParamTableExpressionKind.Include),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeLimit),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeUnionAll),
            ],
            [],
            membership);
        SearchOptions searchOptions = new()
        {
            IncludeCount = 1,
            MaxItemCount = 10,
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.Latest,
        };

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(includeParameterUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(membershipParameterUrl).Returns((short)41);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        // Assert
        string generatedSql = _strBuilder.ToString();
        Assert.Contains("smartCompartmentMembership", generatedSql);
        Assert.Contains($"smartCompartmentMembership.ResourceTypeId = {candidateAlias}.ResourceTypeId", generatedSql);
        Assert.Contains($"smartCompartmentMembership.ResourceSurrogateId = {candidateAlias}.ResourceSurrogateId", generatedSql);
        Assert.Contains("smartCompartmentMembership.BaseUri IS NULL", generatedSql);
        Assert.DoesNotContain("OPTION (RECOMPILE)", generatedSql);
        _fhirModel.Received(1).GetSearchParamId(membershipParameterUrl);
    }

    [Theory]
    [InlineData(false, "refSource.ReferenceResourceTypeId = T1 AND refTarget.ResourceSurrogateId = Sid1")]
    [InlineData(true, "refSource.ResourceTypeId = T1 AND refSource.ResourceSurrogateId = Sid1")]
    public void GivenWildcardScopeWithSearchParameterUnionAndInclude_WhenSqlGenerated_ThenCandidateIsFilteredBySmartScopeUnionCte(
        bool reversed,
        string expectedScopeJoinClause)
    {
        // Arrange: a wildcard SMART scope with search parameters (e.g. patient/*.read?_tag=allowed) sets
        // AllowedResourceTypesByScope to ["all"] AND emits a SMART v2 union expression. The include CTE must
        // still join against _smartv2ScopeUnionCTE so "all" is not treated as unconstrained.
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
            allowedResourceTypesByScope: [KnownResourceTypes.All]);

        var individualAnd = Expression.And(Expression.SearchParameter(tagParameter, Expression.StringEquals(FieldName.TokenCode, null, "allowed", false)));
        individualAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var scopeAnd = Expression.And(individualAnd);
        scopeAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var smartUnion = Expression.Union(UnionOperator.All, [scopeAnd]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, includeExpression, SearchParamTableExpressionKind.Include),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeLimit),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeUnionAll),
            ],
            []);
        SearchOptions searchOptions = new()
        {
            IncludeCount = 10,
            MaxItemCount = 10,
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.Latest,
        };

        ConfigureResourceTypeIds();
        _fhirModel.GetResourceTypeId("Patient").Returns((short)1);
        _fhirModel.GetSearchParamId(includeParameterUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(tagParameterUrl).Returns((short)42);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        // Assert
        string generatedSql = _strBuilder.ToString();
        Assert.Contains("refSource.SearchParamId = 40", generatedSql, StringComparison.Ordinal);
        Assert.Contains("refSource.ReferenceResourceTypeId = 1", generatedSql, StringComparison.Ordinal);
        Assert.Contains($"EXISTS (SELECT * FROM cte1 WHERE {expectedScopeJoinClause})", generatedSql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivenIncludeWithoutSmartCompartmentMembership_WhenSqlGenerated_ThenNoCandidatePredicateIsEmitted(bool reversed)
    {
        // Arrange - same include shape as the SMART compartment test, but no membership attached
        // (non-SMART request). The candidate authorization predicate must not appear.
        var includeParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var includeParameter = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            includeParameterUrl,
            null,
            "Observation.subject",
            ["Patient"]);
        var includeExpression = new IncludeExpression(
            ["Observation"],
            includeParameter,
            "Observation",
            "Patient",
            null,
            false,
            reversed,
            false);
        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, includeExpression, SearchParamTableExpressionKind.Include),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeLimit),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeUnionAll),
            ],
            []);
        SearchOptions searchOptions = new()
        {
            IncludeCount = 1,
            MaxItemCount = 10,
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.Latest,
        };

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(includeParameterUrl).Returns((short)40);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        // Assert
        string generatedSql = _strBuilder.ToString();
        Assert.DoesNotContain("smartCompartmentMembership", generatedSql);
        Assert.DoesNotContain("smartCompartmentRoot", generatedSql);
    }

    [Theory]
    [InlineData(false, "refTarget", 1)]
    [InlineData(true, "refSource", 1)]
    [InlineData(false, "refTarget", 2)]
    [InlineData(true, "refSource", 2)]
    public void GivenSmartCompartmentChainOrHas_WhenSqlGenerated_ThenEveryChainLinkCandidateIsMembershipChecked(
        bool reversed,
        string candidateAlias,
        int chainDepth)
    {
        // Arrange - a patient-compartment token issuing a chained search (subject:Patient.x=...) or
        // _has (_has:Observation:subject:x=...). Each link pulls in a new resource (refTarget for a forward
        // chain, refSource for _has) that must be inside the caller's compartment. Depth 2 is a connected
        // chain: DiagnosticReport.result -> Observation.subject -> Patient.
        var referenceUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var resultUrl = new Uri("http://hl7.org/fhir/SearchParameter/DiagnosticReport-result");
        var membershipParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject-membership");
        var reference = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            referenceUrl,
            null,
            "Observation.subject",
            ["Patient"]);
        var result = new SearchParameterInfo(
            "result",
            "result",
            SearchParamType.Reference,
            resultUrl,
            null,
            "DiagnosticReport.result",
            ["Observation"]);
        var subjectLink = new SqlChainLinkExpression(["Observation"], reference, ["Patient"], reversed);
        var resultLink = new SqlChainLinkExpression(["DiagnosticReport"], result, ["Observation"], reversed);

        // Forward: DiagnosticReport?result:Observation.subject:Patient.x  (result hop, then subject hop).
        // Reverse: Patient?_has:Observation:subject:_has:DiagnosticReport:result:x  (subject hop, then result hop).
        SqlChainLinkExpression[] links = chainDepth == 1
            ? [subjectLink]
            : reversed ? [subjectLink, resultLink] : [resultLink, subjectLink];
        var membership = new SmartCompartmentMembershipContext(
            "Patient",
            "patient-a",
            ["Practitioner"],
            [new SmartCompartmentMembershipRule("Observation", [membershipParameterUrl])]);
        var tables = new List<SearchParamTableExpression>
        {
            new(null, null, SearchParamTableExpressionKind.All),
        };
        for (int level = 1; level <= links.Length; level++)
        {
            tables.Add(new SearchParamTableExpression(
                ChainLinkQueryGenerator.Instance,
                links[level - 1],
                SearchParamTableExpressionKind.Chain,
                chainLevel: level));
        }

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(referenceUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(resultUrl).Returns((short)42);
        _fhirModel.GetSearchParamId(membershipParameterUrl).Returns((short)41);

        // Act
        _queryGenerator.VisitSqlRoot(
            new SqlRootExpression(tables, [], membership),
            new SearchOptions { Sort = [], CountOnly = true, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert
        string generatedSql = _strBuilder.ToString();
        string membershipCheck = $"smartCompartmentMembership.ResourceSurrogateId = {candidateAlias}.ResourceSurrogateId";
        int occurrences = (generatedSql.Length - generatedSql.Replace(membershipCheck, string.Empty, StringComparison.Ordinal).Length) / membershipCheck.Length;
        Assert.Equal(chainDepth, occurrences);
        Assert.Contains($"smartCompartmentMembership.ResourceTypeId = {candidateAlias}.ResourceTypeId", generatedSql);
        Assert.Contains("smartCompartmentMembership.BaseUri IS NULL", generatedSql);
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
    public void GivenSmartScopeUnionWithQuantityFilter_WhenNumericRangeRewrittenAndSqlGenerated_ThenScopeUnionIsGeneratedOnceUsingRangeFields()
    {
        // Arrange - patient/Observation.rs?value-quantity=5.4 and patient/Observation.rs?status=final.
        var statusUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-status");
        var valueQuantityUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-value-quantity");
        var status = new SearchParameterInfo("status", "status", SearchParamType.Token, statusUrl, null, "Observation.status", ["Observation"]);
        var valueQuantity = new SearchParameterInfo("value-quantity", "value-quantity", SearchParamType.Quantity, valueQuantityUrl, null, "Observation.value", ["Observation"]);

        UnionExpression smartUnion = Expression.Union(
            UnionOperator.All,
            [
                CreateSmartScopeAnd(Expression.SearchParameter(
                    valueQuantity,
                    Expression.And(
                        Expression.GreaterThanOrEqual(FieldName.Quantity, null, 5.35m),
                        Expression.LessThanOrEqual(FieldName.Quantity, null, 5.45m)))),
                CreateSmartScopeAnd(Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false))),
            ]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        SqlRootExpression sqlExpression = new(
            [new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal)],
            []);

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(statusUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(valueQuantityUrl).Returns((short)44);

        // Act
        var rewritten = (SqlRootExpression)sqlExpression.AcceptVisitor(NumericRangeRewriter.Instance, null);
        _queryGenerator.VisitSqlRoot(rewritten, new SearchOptions { Sort = [], CountOnly = true, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert - one set of scope CTEs, matching on the range columns so single-value and range rows are both found.
        string generatedSql = _strBuilder.ToString();
        Assert.Single(Regex.Matches(generatedSql, @"FROM dbo\.QuantitySearchParam"));
        Assert.Single(Regex.Matches(generatedSql, @"FROM dbo\.TokenSearchParam"));
        Assert.Contains(VLatest.QuantitySearchParam.HighValue.Metadata.Name + " >= ", generatedSql);
        Assert.Contains(VLatest.QuantitySearchParam.LowValue.Metadata.Name + " <= ", generatedSql);
        Assert.DoesNotContain(VLatest.QuantitySearchParam.SingleValue.Metadata.Name, generatedSql);
    }

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(1, false, false)]
    [InlineData(2, false, true)]
    [InlineData(2, false, false)]
    [InlineData(2, true, true)]
    [InlineData(2, true, false)]
    public void GivenSmartScopeUnionWithQuantityFilterAndSearchWithMultipleFilters_WhenNumericRangeRewrittenAndSqlGenerated_ThenEveryFilterRestrictsTheResult(
        int scopeLegs,
        bool includeCategory,
        bool countOnly)
    {
        // Arrange - system/Observation.rs?value-quantity=gt5 (optionally plus system/Observation.rs?category=vital-signs)
        // with Observation?code=8867-4&status=final&value-quantity=gt10 (optionally &category=vital-signs, which crosses
        // the INNER JOIN threshold of more than five table expressions).
        var codeUrl = new Uri("http://hl7.org/fhir/SearchParameter/clinical-code");
        var statusUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-status");
        var categoryUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-category");
        var valueQuantityUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-value-quantity");
        var code = new SearchParameterInfo("code", "code", SearchParamType.Token, codeUrl, null, "Observation.code", ["Observation"]);
        var status = new SearchParameterInfo("status", "status", SearchParamType.Token, statusUrl, null, "Observation.status", ["Observation"]);
        var category = new SearchParameterInfo("category", "category", SearchParamType.Token, categoryUrl, null, "Observation.category", ["Observation"]);
        var valueQuantity = new SearchParameterInfo("value-quantity", "value-quantity", SearchParamType.Quantity, valueQuantityUrl, null, "Observation.value", ["Observation"]);

        List<Expression> scopes = [CreateSmartScopeAnd(Expression.SearchParameter(valueQuantity, Expression.GreaterThan(FieldName.Quantity, null, 5m)))];
        if (scopeLegs > 1)
        {
            scopes.Add(CreateSmartScopeAnd(Expression.SearchParameter(category, Expression.StringEquals(FieldName.TokenCode, null, "vital-signs", false))));
        }

        UnionExpression smartUnion = Expression.Union(UnionOperator.All, scopes);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        List<SearchParamTableExpression> tableExpressions =
        [
            new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
            new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.SearchParameter(code, Expression.StringEquals(FieldName.TokenCode, null, "8867-4", false)), SearchParamTableExpressionKind.Normal),
            new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false)), SearchParamTableExpressionKind.Normal),
        ];
        if (includeCategory)
        {
            tableExpressions.Add(new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.SearchParameter(category, Expression.StringEquals(FieldName.TokenCode, null, "vital-signs", false)), SearchParamTableExpressionKind.Normal));
        }

        tableExpressions.Add(new SearchParamTableExpression(QuantityQueryGenerator.Instance, Expression.SearchParameter(valueQuantity, Expression.GreaterThan(FieldName.Quantity, null, 10m)), SearchParamTableExpressionKind.Normal));

        SqlRootExpression sqlExpression = new(tableExpressions, []);

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(codeUrl).Returns((short)39);
        _fhirModel.GetSearchParamId(statusUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(categoryUrl).Returns((short)42);
        _fhirModel.GetSearchParamId(valueQuantityUrl).Returns((short)44);

        // Act
        var rewritten = (SqlRootExpression)sqlExpression.AcceptVisitor(NumericRangeRewriter.Instance, null);
        _queryGenerator.VisitSqlRoot(rewritten, new SearchOptions { Sort = [], CountOnly = countOnly, MaxItemCount = 10, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert - each CTE must feed a later CTE (or the final select); an unreferenced CTE is a filter that was silently dropped.
        string generatedSql = _strBuilder.ToString();
        AssertEveryCteIsReferenced(generatedSql);
        AssertEachFilterRestrictsThePreviousResult(generatedSql, expectInnerJoin: includeCategory);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void GivenSmartScopeUnionWithQuantityFilterAndInclude_WhenNumericRangeRewrittenAndSqlGenerated_ThenEveryFilterRestrictsTheFilteredData(int scopeLegs)
    {
        // Arrange - system/Observation.rs?value-quantity=gt5 (optionally plus system/Observation.rs?category=vital-signs)
        // with Observation?code=8867-4&status=final&value-quantity=gt10&_include=Observation:subject. The include replays the
        // SMART scope union in a second statement, which rewinds the CTE counter.
        var codeUrl = new Uri("http://hl7.org/fhir/SearchParameter/clinical-code");
        var statusUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-status");
        var categoryUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-category");
        var valueQuantityUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-value-quantity");
        var subjectUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var code = new SearchParameterInfo("code", "code", SearchParamType.Token, codeUrl, null, "Observation.code", ["Observation"]);
        var status = new SearchParameterInfo("status", "status", SearchParamType.Token, statusUrl, null, "Observation.status", ["Observation"]);
        var category = new SearchParameterInfo("category", "category", SearchParamType.Token, categoryUrl, null, "Observation.category", ["Observation"]);
        var valueQuantity = new SearchParameterInfo("value-quantity", "value-quantity", SearchParamType.Quantity, valueQuantityUrl, null, "Observation.value", ["Observation"]);
        var subject = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, subjectUrl, null, "Observation.subject", ["Patient"]);

        List<Expression> scopes = [CreateSmartScopeAnd(Expression.SearchParameter(valueQuantity, Expression.GreaterThan(FieldName.Quantity, null, 5m)))];
        if (scopeLegs > 1)
        {
            scopes.Add(CreateSmartScopeAnd(Expression.SearchParameter(category, Expression.StringEquals(FieldName.TokenCode, null, "vital-signs", false))));
        }

        UnionExpression smartUnion = Expression.Union(UnionOperator.All, scopes);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        var include = new IncludeExpression(["Observation"], subject, "Observation", "Patient", null, false, false, false, ["Observation", "Patient"]);
        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.SearchParameter(code, Expression.StringEquals(FieldName.TokenCode, null, "8867-4", false)), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false)), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(QuantityQueryGenerator.Instance, Expression.SearchParameter(valueQuantity, Expression.GreaterThan(FieldName.Quantity, null, 10m)), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, include, SearchParamTableExpressionKind.Include),
            ],
            []);

        ConfigureResourceTypeIds();
        _fhirModel.GetResourceTypeId("Patient").Returns((short)1);
        _fhirModel.GetSearchParamId(codeUrl).Returns((short)39);
        _fhirModel.GetSearchParamId(statusUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(categoryUrl).Returns((short)42);
        _fhirModel.GetSearchParamId(valueQuantityUrl).Returns((short)44);
        _fhirModel.GetSearchParamId(subjectUrl).Returns((short)45);

        // Act - same rewriter order as SqlServerSearchService: NumericRangeRewriter, TopRewriter, then IncludeRewriter.
        var searchOptions = new SearchOptions { Sort = [], IncludeCount = 10, MaxItemCount = 10, ResourceVersionTypes = ResourceVersionType.Latest };
        var rewritten = (SqlRootExpression)sqlExpression
            .AcceptVisitor(NumericRangeRewriter.Instance, null)
            .AcceptVisitor(IncludeMatchSeedRewriter.Instance, null)
            .AcceptVisitor(TopRewriter.Instance, searchOptions)
            .AcceptVisitor(IncludeRewriter.Instance, null);
        _queryGenerator.VisitSqlRoot(rewritten, searchOptions);

        // Assert - statement 1 fills @FilteredData and must use every filter.
        string generatedSql = _strBuilder.ToString();
        int insertIndex = generatedSql.IndexOf("INSERT INTO @FilteredData", StringComparison.Ordinal);
        Assert.True(insertIndex >= 0, generatedSql);
        int filterStatementEnd = generatedSql.IndexOf('\n', insertIndex);
        string filterStatement = generatedSql.Substring(0, filterStatementEnd);
        AssertEveryCteIsReferenced(filterStatement);
        AssertEachFilterRestrictsThePreviousResult(filterStatement, expectInnerJoin: true);

        // Assert - statement 2 starts a new ;WITH, so the include must use the scope union CTE that is re-defined there.
        string includeStatement = generatedSql.Substring(filterStatementEnd);
        int withIndex = includeStatement.IndexOf(";WITH", StringComparison.Ordinal);
        Assert.True(withIndex >= 0, generatedSql);
        Match includeScope = Regex.Match(includeStatement, @"EXISTS \(SELECT \* FROM (cte\d+) WHERE \w+\.ReferenceResourceTypeId = T1");
        Assert.True(includeScope.Success, $"The include does not check the SMART scope union:{Environment.NewLine}{generatedSql}");
        string scopeUnionCte = includeScope.Groups[1].Value;
        Match scopeUnionDefinition = Regex.Match(includeStatement, $@"\b{scopeUnionCte} AS\s*\(\s*SELECT \* FROM cte\d+");
        Assert.True(scopeUnionDefinition.Success && scopeUnionDefinition.Index > withIndex && scopeUnionDefinition.Index < includeScope.Index, $"{scopeUnionCte} is not re-defined in the include statement:{Environment.NewLine}{generatedSql}");
        Assert.Contains("SELECT * FROM @FilteredData", includeStatement, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(1, false, false)]
    [InlineData(2, false, true)]
    [InlineData(2, false, false)]
    [InlineData(2, true, true)]
    [InlineData(2, true, false)]
    public void GivenSmartScopeUnionAndSearchWithBoundedDateRange_WhenDateTimeBoundedRangeRewrittenAndSqlGenerated_ThenEveryFilterRestrictsTheResult(
        int scopeLegs,
        bool includeStatusAndCategory,
        bool countOnly)
    {
        // Arrange - system/Observation.rs?category=vital-signs (optionally plus system/Observation.rs?status=final) with
        // Observation?code=8867-4&date=ge2024-01-01&date=lt2024-02-01 (optionally &status=final&category=vital-signs, which
        // makes six table expressions and crosses the INNER JOIN threshold of more than five). No numeric filter is involved;
        // the date range is split into Normal + Concatenation.
        var codeUrl = new Uri("http://hl7.org/fhir/SearchParameter/clinical-code");
        var statusUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-status");
        var categoryUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-category");
        var dateUrl = new Uri("http://hl7.org/fhir/SearchParameter/clinical-date");
        var code = new SearchParameterInfo("code", "code", SearchParamType.Token, codeUrl, null, "Observation.code", ["Observation"]);
        var status = new SearchParameterInfo("status", "status", SearchParamType.Token, statusUrl, null, "Observation.status", ["Observation"]);
        var category = new SearchParameterInfo("category", "category", SearchParamType.Token, categoryUrl, null, "Observation.category", ["Observation"]);
        var date = new SearchParameterInfo("date", "date", SearchParamType.Date, dateUrl, null, "Observation.effective", ["Observation"]);

        List<Expression> scopes = [CreateSmartScopeAnd(Expression.SearchParameter(category, Expression.StringEquals(FieldName.TokenCode, null, "vital-signs", false)))];
        if (scopeLegs > 1)
        {
            scopes.Add(CreateSmartScopeAnd(Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false))));
        }

        UnionExpression smartUnion = Expression.Union(UnionOperator.All, scopes);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        List<SearchParamTableExpression> tableExpressions =
        [
            new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
            new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.SearchParameter(code, Expression.StringEquals(FieldName.TokenCode, null, "8867-4", false)), SearchParamTableExpressionKind.Normal),
        ];
        if (includeStatusAndCategory)
        {
            tableExpressions.Add(new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false)), SearchParamTableExpressionKind.Normal));
            tableExpressions.Add(new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.SearchParameter(category, Expression.StringEquals(FieldName.TokenCode, null, "vital-signs", false)), SearchParamTableExpressionKind.Normal));
        }

        tableExpressions.Add(new SearchParamTableExpression(
            DateTimeQueryGenerator.Instance,
            Expression.SearchParameter(
                date,
                Expression.And(
                    Expression.GreaterThanOrEqual(FieldName.DateTimeEnd, null, new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero)),
                    Expression.LessThan(FieldName.DateTimeStart, null, new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero)))),
            SearchParamTableExpressionKind.Normal));

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(codeUrl).Returns((short)39);
        _fhirModel.GetSearchParamId(statusUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(categoryUrl).Returns((short)42);
        _fhirModel.GetSearchParamId(dateUrl).Returns((short)45);

        // Act
        var rewritten = (SqlRootExpression)new SqlRootExpression(tableExpressions, []).AcceptVisitor(DateTimeBoundedRangeRewriter.Instance, null);
        _queryGenerator.VisitSqlRoot(rewritten, new SearchOptions { Sort = [], CountOnly = countOnly, MaxItemCount = 10, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert - the date range was split, and no filter was silently dropped.
        Assert.Contains(rewritten.SearchParamTableExpressions, t => t.Kind == SearchParamTableExpressionKind.Concatenation);
        string generatedSql = _strBuilder.ToString();
        AssertEveryCteIsReferenced(generatedSql);
        AssertEachFilterRestrictsThePreviousResult(generatedSql, expectInnerJoin: includeStatusAndCategory);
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

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public void GivenSmartScopeUnionFollowedByFilterAndSplitNumericPredicate_WhenSqlGenerated_ThenEveryFilterRestrictsTheResult(int scopeLegs, bool countOnly)
    {
        // Arrange - RiskAssessment?status=final&probability=0.5 after a SMART union; the probability predicate is split into Normal + Concatenation.
        var statusUrl = new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-status");
        var probabilityUrl = new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-probability");
        var status = new SearchParameterInfo("status", "status", SearchParamType.Token, statusUrl, null, "RiskAssessment.status", ["RiskAssessment"]);
        var probability = new SearchParameterInfo("probability", "probability", SearchParamType.Number, probabilityUrl, null, "RiskAssessment.prediction.probability", ["RiskAssessment"]);

        List<Expression> scopes = [CreateSmartScopeAnd(Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false)))];
        if (scopeLegs > 1)
        {
            scopes.Add(CreateSmartScopeAnd(Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "amended", false))));
        }

        UnionExpression smartUnion = Expression.Union(UnionOperator.All, scopes);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(TokenQueryGenerator.Instance, Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false)), SearchParamTableExpressionKind.Normal),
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
        _queryGenerator.VisitSqlRoot(sqlExpression, new SearchOptions { Sort = [], CountOnly = countOnly, MaxItemCount = 10, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert - both probability branches restrict the status CTE, and no filter is left unreferenced.
        string generatedSql = _strBuilder.ToString();
        AssertEveryCteIsReferenced(generatedSql);
        MatchCollection numberJoins = Regex.Matches(generatedSql, @"FROM dbo\.NumberSearchParam\s+WHERE EXISTS \(SELECT \* FROM (cte\d+) WHERE");
        Assert.Equal(2, numberJoins.Count);
        Assert.Equal(numberJoins[0].Groups[1].Value, numberJoins[1].Groups[1].Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GivenSmartScopeUnionAndIdTypeAndNumberFilters_WhenSqlGenerated_ThenIdFilterRestrictsTheTypeFilter(bool countOnly)
    {
        // Arrange - RiskAssessment?_id=abc&probability=0.5 with a SMART scope; _type is pushed down next to the union,
        // _id is applied on the Resource table, and probability is split into Normal + Concatenation.
        var statusUrl = new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-status");
        var probabilityUrl = new Uri("http://hl7.org/fhir/SearchParameter/RiskAssessment-probability");
        var status = new SearchParameterInfo("status", "status", SearchParamType.Token, statusUrl, null, "RiskAssessment.status", ["RiskAssessment"]);
        var probability = new SearchParameterInfo("probability", "probability", SearchParamType.Number, probabilityUrl, null, "RiskAssessment.prediction.probability", ["RiskAssessment"]);
        var resourceType = new SearchParameterInfo(SearchParameterNames.ResourceType, SearchParameterNames.ResourceType);
        var id = new SearchParameterInfo(SearchParameterNames.Id, SearchParameterNames.Id);

        UnionExpression smartUnion = Expression.Union(
            UnionOperator.All,
            [CreateSmartScopeAnd(Expression.SearchParameter(status, Expression.StringEquals(FieldName.TokenCode, null, "final", false)))]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        var sqlExpression = new SqlRootExpression(
            [
                new SearchParamTableExpression(TokenQueryGenerator.Instance, smartUnion, SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(
                    NumberQueryGenerator.Instance,
                    Expression.SearchParameter(probability, Expression.Equals(FieldName.Number, null, 0.5m)),
                    SearchParamTableExpressionKind.Normal),
                new SearchParamTableExpression(
                    NumberQueryGenerator.Instance,
                    Expression.SearchParameter(probability, Expression.LessThanOrEqual(SqlFieldName.NumberLow, null, 0.5m)),
                    SearchParamTableExpressionKind.Concatenation),
            ],
            [
                Expression.SearchParameter(resourceType, Expression.StringEquals(FieldName.String, null, "RiskAssessment", false)),
                Expression.SearchParameter(id, Expression.StringEquals(FieldName.String, null, "abc", false)),
            ]);

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(statusUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(probabilityUrl).Returns((short)43);

        // Act
        var rewritten = (SqlRootExpression)sqlExpression.AcceptVisitor(ResourceColumnPredicatePushdownRewriter.Instance, null);
        _queryGenerator.VisitSqlRoot(rewritten, new SearchOptions { Sort = [], CountOnly = countOnly, MaxItemCount = 10, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert - the _id CTE joins the CTE emitted just before it, so the _type filter is not skipped.
        string generatedSql = _strBuilder.ToString();
        AssertEveryCteIsReferenced(generatedSql);
        Match idCte = Regex.Match(generatedSql, @"\bcte(\d+) AS\s*\(\s*SELECT [^()]*?FROM dbo\.Resource\s+JOIN cte(\d+) ON ResourceTypeId = cte\d+\.T1");
        Assert.True(idCte.Success, generatedSql);
        Assert.Equal(int.Parse(idCte.Groups[1].Value) - 1, int.Parse(idCte.Groups[2].Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GivenCompartmentUnionAndSmartScopeUnionWithQuantityFilter_WhenNumericRangeRewrittenAndSqlGenerated_ThenEveryFilterRestrictsTheResult(bool countOnly)
    {
        // Arrange - fhirUser=Patient/123 with patient/Observation.rs?value-quantity=gt5, searching
        // Observation?category=vital-signs&code=8867-4&status=final&method=auto&combo-code=8867-4&data-absent-reason=unknown&value-quantity=gt10.
        var subjectUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var performerUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-performer");
        var valueQuantityUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-value-quantity");
        var subject = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, subjectUrl, null, "Observation.subject", ["Patient"]);
        var performer = new SearchParameterInfo("performer", "performer", SearchParamType.Reference, performerUrl, null, "Observation.performer", ["Patient"]);
        var valueQuantity = new SearchParameterInfo("value-quantity", "value-quantity", SearchParamType.Quantity, valueQuantityUrl, null, "Observation.value", ["Observation"]);

        UnionExpression compartmentUnion = Expression.Union(
            UnionOperator.All,
            [
                Expression.SearchParameter(subject, Expression.StringEquals(FieldName.ReferenceResourceId, null, "123", false)),
                Expression.SearchParameter(performer, Expression.StringEquals(FieldName.ReferenceResourceId, null, "123", false)),
            ]);
        UnionExpression smartUnion = Expression.Union(
            UnionOperator.All,
            [CreateSmartScopeAnd(Expression.SearchParameter(valueQuantity, Expression.GreaterThan(FieldName.Quantity, null, 5m)))]);
        smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters = true;

        List<SearchParamTableExpression> tableExpressions =
        [
            new SearchParamTableExpression(ReferenceQueryGenerator.Instance, Expression.And(compartmentUnion), SearchParamTableExpressionKind.Normal),
            new SearchParamTableExpression(QuantityQueryGenerator.Instance, Expression.And(smartUnion), SearchParamTableExpressionKind.Normal),
        ];

        short tokenParameterId = 50;
        foreach ((string name, string value) in new[] { ("category", "vital-signs"), ("code", "8867-4"), ("status", "final"), ("method", "auto"), ("combo-code", "8867-4"), ("data-absent-reason", "unknown") })
        {
            var url = new Uri($"http://hl7.org/fhir/SearchParameter/Observation-{name}");
            var parameter = new SearchParameterInfo(name, name, SearchParamType.Token, url, null, $"Observation.{name}", ["Observation"]);
            _fhirModel.GetSearchParamId(url).Returns(tokenParameterId++);
            tableExpressions.Add(new SearchParamTableExpression(
                TokenQueryGenerator.Instance,
                Expression.SearchParameter(parameter, Expression.StringEquals(FieldName.TokenCode, null, value, false)),
                SearchParamTableExpressionKind.Normal));
        }

        tableExpressions.Add(new SearchParamTableExpression(QuantityQueryGenerator.Instance, Expression.SearchParameter(valueQuantity, Expression.GreaterThan(FieldName.Quantity, null, 10m)), SearchParamTableExpressionKind.Normal));

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(subjectUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(performerUrl).Returns((short)41);
        _fhirModel.GetSearchParamId(valueQuantityUrl).Returns((short)44);

        // Act
        var rewritten = (SqlRootExpression)new SqlRootExpression(tableExpressions, []).AcceptVisitor(NumericRangeRewriter.Instance, null);
        _queryGenerator.VisitSqlRoot(rewritten, new SearchOptions { Sort = [], CountOnly = countOnly, MaxItemCount = 10, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert
        string generatedSql = _strBuilder.ToString();
        AssertEveryCteIsReferenced(generatedSql);
        AssertEachFilterRestrictsThePreviousResult(generatedSql, expectInnerJoin: true);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivenChainWithoutSmartCompartmentMembership_WhenSqlGenerated_ThenNoCandidatePredicateIsEmitted(bool reversed)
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
        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(reference.Url).Returns((short)40);

        // Act
        _queryGenerator.VisitSqlRoot(
            new SqlRootExpression(
                [
                    new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All),
                    new SearchParamTableExpression(
                        ChainLinkQueryGenerator.Instance,
                        new SqlChainLinkExpression(["Observation"], reference, ["Patient"], reversed),
                        SearchParamTableExpressionKind.Chain,
                        chainLevel: 1),
                ],
                []),
            new SearchOptions { Sort = [], CountOnly = true, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert
        string generatedSql = _strBuilder.ToString();
        Assert.DoesNotContain("smartCompartmentMembership", generatedSql);
        Assert.DoesNotContain("smartCompartmentRoot", generatedSql);
    }

    [Fact]
    public void GivenSmartCompartmentSearchWithChainButMembershipDropped_WhenSqlGenerated_ThenGenerationFailsClosed()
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
        var searchOptions = new SqlSearchOptions(new SearchOptions
        {
            Sort = [],
            SearchParameters = [],
            UnsupportedSearchParams = [],
            CountOnly = true,
            ResourceVersionTypes = ResourceVersionType.Latest,
        })
        {
            IsSmartCompartmentSearch = true,
        };
        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All),
                new SearchParamTableExpression(
                    ChainLinkQueryGenerator.Instance,
                    new SqlChainLinkExpression(["Observation"], reference, ["Patient"], reversed: true),
                    SearchParamTableExpressionKind.Chain,
                    chainLevel: 1),
            ],
            []);

        // Act & Assert
        Assert.Throws<InvalidOperationException>(() => _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions));
    }

    [Fact]
    public void GivenObservationCompartmentDefinition_WhenMembershipCreated_ThenFocusIsNotAMembershipParameter()
    {
        // Arrange
        var subject = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"),
            null,
            "Observation.subject",
            ["Patient"]);
        var focus = new SearchParameterInfo(
            "focus",
            "focus",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Observation-focus"),
            null,
            "Observation.focus",
            ["Patient"]);
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "Observation",
            ["subject"],
            new Dictionary<string, SearchParameterInfo>
            {
                ["subject"] = subject,
                ["focus"] = focus,
            });

        // Act
        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            Expression.SmartCompartmentSearch("Patient", "patient-a", "Observation"),
            rewriter,
            CreateSmartRewriter());

        // Assert
        SmartCompartmentMembershipRule rule = Assert.Single(membership.MembershipRules);
        Assert.Equal("Observation", rule.ResourceType);
        Assert.Equal(subject.Url, Assert.Single(rule.SearchParameterUrls));
        Assert.DoesNotContain(focus.Url, rule.SearchParameterUrls);
    }

    [Fact]
    public void GivenACompartmentParameterWithASiblingReferenceParameter_WhenMembershipCreated_ThenOnlyTheFormalParameterIsUsed()
    {
        // Arrange - Condition-subject is a supported reference parameter targeting Patient, but the Patient
        // CompartmentDefinition nominates only `patient` for Condition. Membership must follow the formal
        // definition and must not absorb sibling parameters, which would widen the compartment.
        var clinicalPatient = new SearchParameterInfo(
            "patient",
            "patient",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/clinical-patient"),
            null,
            "Condition.subject.where(resolve() is Patient)",
            ["Patient"]);
        var subject = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Condition-subject"),
            null,
            "Condition.subject",
            ["Patient"]);
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "Condition",
            ["patient"],
            new Dictionary<string, SearchParameterInfo>
            {
                ["patient"] = clinicalPatient,
                ["subject"] = subject,
            });

        // Act
        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            Expression.SmartCompartmentSearch("Patient", "patient-a", "Condition"),
            rewriter,
            CreateSmartRewriter());

        // Assert
        SmartCompartmentMembershipRule rule = Assert.Single(membership.MembershipRules);
        Assert.Equal(clinicalPatient.Url, Assert.Single(rule.SearchParameterUrls));
        Assert.DoesNotContain(subject.Url, rule.SearchParameterUrls);
    }

    [Fact]
    public void GivenClinicalPatientParameter_WhenMembershipCreated_ThenFormalParameterIsUsed()
    {
        // Arrange
        var clinicalPatient = new SearchParameterInfo(
            "patient",
            "patient",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/clinical-patient"),
            null,
            "AllergyIntolerance.patient",
            ["Patient"]);
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "AllergyIntolerance",
            ["patient"],
            new Dictionary<string, SearchParameterInfo>
            {
                ["patient"] = clinicalPatient,
            });

        // Act
        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            Expression.SmartCompartmentSearch("Patient", "patient-a", "AllergyIntolerance"),
            rewriter,
            CreateSmartRewriter());

        // Assert
        SmartCompartmentMembershipRule rule = Assert.Single(membership.MembershipRules);
        Assert.Equal(clinicalPatient.Url, Assert.Single(rule.SearchParameterUrls));
    }

    [Fact]
    public void GivenPractitionerCompartmentEncounter_WhenMembershipCreated_ThenOnlyTheFormalParameterIsUsed()
    {
        // Arrange - Encounter-participant is a supported reference parameter targeting Practitioner, but the
        // Practitioner CompartmentDefinition nominates only `practitioner` for Encounter. Membership must
        // follow the formal definition; absorbing `participant` would also admit RelatedPerson-keyed rows.
        var practitioner = new SearchParameterInfo(
            "practitioner",
            "practitioner",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Encounter-practitioner"),
            null,
            "Encounter.participant.individual.where(resolve() is Practitioner)",
            ["Practitioner"]);
        var participant = new SearchParameterInfo(
            "participant",
            "participant",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Encounter-participant"),
            null,
            "Encounter.participant.individual",
            ["Practitioner", "RelatedPerson"]);
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "Encounter",
            ["practitioner"],
            new Dictionary<string, SearchParameterInfo>
            {
                ["practitioner"] = practitioner,
                ["participant"] = participant,
            },
            CompartmentType.Practitioner);

        // Act
        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            Expression.SmartCompartmentSearch("Practitioner", "practitioner-a", "Encounter"),
            rewriter,
            CreateSmartRewriter());

        // Assert
        SmartCompartmentMembershipRule rule = Assert.Single(membership.MembershipRules);
        Assert.Equal("Encounter", rule.ResourceType);
        Assert.Equal(practitioner.Url, Assert.Single(rule.SearchParameterUrls));
        Assert.DoesNotContain(participant.Url, rule.SearchParameterUrls);
    }

    [Fact]
    public void GivenEpisodeOfCareCareManager_WhenPractitionerMembershipCreated_ThenFormalParameterIsUsed()
    {
        // Arrange - EpisodeOfCare-care-manager is the sole Practitioner compartment parameter for
        // EpisodeOfCare. It is resolve()-based, which the indexer evaluates via
        // LightweightReferenceToElementResolver, so it is materialized like any other reference parameter.
        var careManager = new SearchParameterInfo(
            "care-manager",
            "care-manager",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/EpisodeOfCare-care-manager"),
            null,
            "EpisodeOfCare.careManager.where(resolve() is Practitioner)",
            ["Practitioner"]);
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "EpisodeOfCare",
            ["care-manager"],
            new Dictionary<string, SearchParameterInfo>
            {
                ["care-manager"] = careManager,
            },
            CompartmentType.Practitioner);

        // Act
        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            Expression.SmartCompartmentSearch("Practitioner", "practitioner-a", "EpisodeOfCare"),
            rewriter,
            CreateSmartRewriter());

        // Assert
        SmartCompartmentMembershipRule rule = Assert.Single(membership.MembershipRules);
        Assert.Equal(careManager.Url, Assert.Single(rule.SearchParameterUrls));
    }

    [Fact]
    public void GivenSmartCompartmentExpressionInsideAndTree_WhenMembershipCreatedAndSqlGenerated_ThenIncludeCandidatePredicateIsEmitted()
    {
        // Canary for the SMART include enforcement chain. SqlServerSearchService derives the membership
        // context by locating the SmartCompartmentSearchExpression inside the core expression tree and
        // attaching the result to the SqlRootExpression; the query generator emits the candidate
        // authorization predicate only when that context is present. If any link breaks — the compartment
        // expression gets wrapped in a node the factory cannot traverse, a rewriter drops the attached
        // context, or the generator stops honoring it — include CTEs silently revert to the pre-fix
        // cross-compartment leak. This test exercises the factory -> attach -> generate chain end to end
        // with the same tree shape SearchOptionsFactory produces (smart node as a child of the top-level And).
        var includeParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var membershipParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/DiagnosticReport-subject");
        var membershipParameter = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            membershipParameterUrl,
            null,
            "DiagnosticReport.subject",
            ["Patient"]);
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "DiagnosticReport",
            ["subject"],
            new Dictionary<string, SearchParameterInfo>
            {
                ["subject"] = membershipParameter,
            });

        Expression coreExpression = Expression.And(
            new SearchParameterExpression(new SearchParameterInfo("_type", "_type"), new StringExpression(StringOperator.Equals, FieldName.String, null, "Observation", false)),
            Expression.SmartCompartmentSearch("Patient", "patient-a", "Observation"));

        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(coreExpression, rewriter, CreateSmartRewriter());

        Assert.NotNull(membership);
        Assert.Equal("Patient", membership.CompartmentResourceType);
        Assert.Equal("patient-a", membership.CompartmentResourceId);
        SmartCompartmentMembershipRule rule = Assert.Single(membership.MembershipRules);
        Assert.Equal("DiagnosticReport", rule.ResourceType);
        Assert.Equal(membershipParameterUrl, Assert.Single(rule.SearchParameterUrls));

        var includeParameter = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            includeParameterUrl,
            null,
            "Observation.subject",
            ["Patient"]);
        var includeExpression = new IncludeExpression(
            ["Observation"],
            includeParameter,
            "Observation",
            "Patient",
            null,
            false,
            false,
            false);
        SqlRootExpression sqlExpression = new SqlRootExpression(
            [
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, includeExpression, SearchParamTableExpressionKind.Include),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeLimit),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeUnionAll),
            ],
            []).WithSmartCompartmentMembership(membership);
        SearchOptions searchOptions = new()
        {
            IncludeCount = 1,
            MaxItemCount = 10,
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.Latest,
        };

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(includeParameterUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(membershipParameterUrl).Returns((short)41);

        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        string generatedSql = _strBuilder.ToString();
        Assert.Contains("smartCompartmentMembership.ResourceTypeId = refTarget.ResourceTypeId", generatedSql);
        Assert.Contains("smartCompartmentMembership.ResourceSurrogateId = refTarget.ResourceSurrogateId", generatedSql);
        Assert.Contains("smartCompartmentMembership.BaseUri IS NULL", generatedSql);
        _fhirModel.Received(1).GetSearchParamId(membershipParameterUrl);
    }

    [Fact]
    public void GivenTheDeviceRestrictionCannotBeEnforced_WhenMembershipCreated_ThenDeviceAuthorizesNothing()
    {
        // Fail-closed canary for the SQL include/revinclude path. When Device.patient is unavailable the
        // "unassigned device" leg cannot be trusted, so GetConditionalCompartmentRules emits a Never rule.
        // Never must be dropped from ConditionalRules (SqlQueryGenerator would otherwise treat any
        // non-HasNoReference visibility as EXISTS and authorize every Device with a patient index row)
        // while still being counted when subtracting conditionally visible types from the shared types.
        // Dropping the rule outright instead would put Device back in SharedResourceTypes — universally
        // visible, the opposite of fail closed.
        SqlCompartmentSearchRewriter compartmentRewriter = CreateCompartmentRewriter(
            "DiagnosticReport",
            ["subject"],
            new Dictionary<string, SearchParameterInfo>(StringComparer.Ordinal));

        Expression coreExpression = Expression.SmartCompartmentSearch("Patient", "patient-a", "DomainResource");

        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            coreExpression,
            compartmentRewriter,
            CreateDeviceRestrictedSmartRewriter(devicePatientParameterIsSearchable: false));

        Assert.NotNull(membership);
        Assert.Empty(membership.ConditionalRules);
        Assert.DoesNotContain("Device", membership.SharedResourceTypes, StringComparer.Ordinal);
    }

    [Fact]
    public void GivenTheDeviceRestrictionIsEnforceable_WhenMembershipCreated_ThenDeviceIsAuthorizedOnlyConditionally()
    {
        SqlCompartmentSearchRewriter compartmentRewriter = CreateCompartmentRewriter(
            "DiagnosticReport",
            ["subject"],
            new Dictionary<string, SearchParameterInfo>(StringComparer.Ordinal));

        Expression coreExpression = Expression.SmartCompartmentSearch("Patient", "patient-a", "DomainResource");

        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            coreExpression,
            compartmentRewriter,
            CreateDeviceRestrictedSmartRewriter(devicePatientParameterIsSearchable: true));

        Assert.NotNull(membership);
        Assert.DoesNotContain("Device", membership.SharedResourceTypes, StringComparer.Ordinal);
        Assert.All(membership.ConditionalRules, rule => Assert.Equal("Device", rule.ResourceType));
        Assert.Contains(membership.ConditionalRules, rule => rule.Visibility == SmartCompartmentConditionalVisibility.HasNoReference);
        Assert.Contains(membership.ConditionalRules, rule => rule.Visibility == SmartCompartmentConditionalVisibility.ReferencesCompartmentRoot);
    }

    private static void AssertEveryCteIsReferenced(string generatedSql)
    {
        foreach (string cte in Regex.Matches(generatedSql, @"\b(cte\d+) AS\s*\(").Select(definition => definition.Groups[1].Value))
        {
            int references = Regex.Matches(generatedSql, $@"\b{cte}\b").Count;
            Assert.True(references > 1, $"{cte} is never referenced:{Environment.NewLine}{generatedSql}");
        }
    }

    /// <summary>
    /// Checks that, after the last SMART scope union (or compartment intersection), each filter CTE restricts the CTE right
    /// before it. A Concatenation CTE re-reads the previous CTE and adds a second branch, which must restrict the same input
    /// as that previous CTE. Also checks that the filters use INNER JOIN or EXISTS as expected.
    /// </summary>
    private static void AssertEachFilterRestrictsThePreviousResult(string generatedSql, bool expectInnerJoin)
    {
        int hashIndex = generatedSql.IndexOf("/* HASH", StringComparison.Ordinal);
        string sql = hashIndex >= 0 ? generatedSql.Substring(0, hashIndex) : generatedSql;

        MatchCollection definitions = Regex.Matches(sql, @"\b(cte\d+) AS\s*\(");
        var names = new List<string>();
        var bodies = new List<string>();
        for (int i = 0; i < definitions.Count; i++)
        {
            int start = definitions[i].Index + definitions[i].Length;
            int end = i + 1 < definitions.Count ? definitions[i + 1].Index : sql.Length;
            names.Add(definitions[i].Groups[1].Value);
            bodies.Add(sql.Substring(start, end - start));
        }

        int startIndex = -1;
        for (int i = 0; i < bodies.Count; i++)
        {
            if (Regex.IsMatch(bodies[i], @"^\s*SELECT \* FROM cte\d+(\s*UNION ALL\s*SELECT \* FROM cte\d+)*\s*\)") ||
                Regex.IsMatch(bodies[i], @"^\s*SELECT cte\d+\.T1, cte\d+\.Sid1\s+FROM"))
            {
                startIndex = i;
            }
        }

        Assert.True(startIndex >= 0, $"No SMART scope union or compartment intersection CTE found:{Environment.NewLine}{generatedSql}");

        var predecessors = new Dictionary<int, string>();
        int filterCount = 0;
        for (int i = startIndex + 1; i < bodies.Count; i++)
        {
            bool isConcatenation = Regex.IsMatch(bodies[i], $@"^\s*SELECT \* FROM {names[i - 1]}\s+UNION ALL\s+SELECT ResourceTypeId AS T1");
            if (!isConcatenation && !Regex.IsMatch(bodies[i], @"^\s*SELECT ResourceTypeId AS T1"))
            {
                break; // Past the filters (for example the Top CTE).
            }

            string expected = isConcatenation ? predecessors[i - 1] : names[i - 1];
            predecessors[i] = expected;

            var joinReferences = Regex.Matches(bodies[i], @"JOIN (?:(cte\d+)|\(SELECT DISTINCT T1, Sid1 FROM (cte\d+)\) predecessor) ON ResourceTypeId")
                .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
                .ToList();
            var existsReferences = Regex.Matches(bodies[i], @"EXISTS \(SELECT \* FROM (cte\d+) WHERE ResourceTypeId")
                .Select(m => m.Groups[1].Value)
                .ToList();

            List<string> references = expectInnerJoin ? joinReferences : existsReferences;
            List<string> otherModeReferences = expectInnerJoin ? existsReferences : joinReferences;
            Assert.True(references.Count > 0, $"{names[i]} does not restrict {expected} with {(expectInnerJoin ? "JOIN" : "EXISTS")}:{Environment.NewLine}{generatedSql}");
            Assert.True(otherModeReferences.Count == 0, $"{names[i]} mixes JOIN and EXISTS:{Environment.NewLine}{generatedSql}");
            Assert.All(references, r => Assert.True(r == expected, $"{names[i]} restricts {r} instead of {expected}:{Environment.NewLine}{generatedSql}"));
            filterCount++;
        }

        Assert.True(filterCount > 0, $"No filter CTE follows {names[startIndex]}:{Environment.NewLine}{generatedSql}");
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
            ["RiskAssessment"] = 5,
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

    // Production always supplies a SmartCompartmentSearchRewriter to the factory, so the parameter is
    // required. The SMART Device conditional-visibility rules are exercised end to end in
    // SmartCompartmentSearchRewriterTests; these membership tests assert only formal compartment
    // membership parameters, so the Device restriction is disabled here to keep the conditional-rule
    // set empty (preserving each test's original configuration and expectations).
    private static SmartCompartmentSearchRewriter CreateSmartRewriter()
    {
        ISearchParameterDefinitionManager searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
        ICompartmentDefinitionManager compartmentDefinitionManager = Substitute.For<ICompartmentDefinitionManager>();

        var compartmentRewriter = new SqlCompartmentSearchRewriter(
            new Lazy<ICompartmentDefinitionManager>(() => compartmentDefinitionManager),
            new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager));

        return new SmartCompartmentSearchRewriter(
            compartmentRewriter,
            new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager),
            Options.Create(new CoreFeatureConfiguration { EnableSmartCompartmentDeviceRestriction = false }));
    }

    private static SmartCompartmentSearchRewriter CreateDeviceRestrictedSmartRewriter(bool devicePatientParameterIsSearchable)
    {
        var devicePatientParameter = new SearchParameterInfo(
            "patient",
            "patient",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Device-patient"),
            null,
            "Device.patient",
            ["Patient"])
        {
            IsSearchable = devicePatientParameterIsSearchable,
        };

        ISearchParameterDefinitionManager searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
        searchParameterDefinitionManager.TryGetSearchParameter("Device", "patient", out Arg.Any<SearchParameterInfo>())
            .Returns(call =>
            {
                call[2] = devicePatientParameter;
                return true;
            });

        ICompartmentDefinitionManager compartmentDefinitionManager = Substitute.For<ICompartmentDefinitionManager>();

        var compartmentRewriter = new SqlCompartmentSearchRewriter(
            new Lazy<ICompartmentDefinitionManager>(() => compartmentDefinitionManager),
            new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager));

        return new SmartCompartmentSearchRewriter(
            compartmentRewriter,
            new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager),
            Options.Create(new CoreFeatureConfiguration { EnableSmartCompartmentDeviceRestriction = true }));
    }
}
