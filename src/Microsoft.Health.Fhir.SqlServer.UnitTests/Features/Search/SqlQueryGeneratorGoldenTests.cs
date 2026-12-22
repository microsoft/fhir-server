// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using Expression = Microsoft.Health.Fhir.Core.Features.Search.Expressions.Expression;
using SortOrder = Microsoft.Health.Fhir.Core.Features.Search.SortOrder;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

/// <summary>
/// Pins the exact SQL SqlQueryGenerator emits for one representative search per distinct query shape.
/// Set UPDATE_GOLDEN_SQL=1 to rewrite the snapshots under GoldenSql after an intentional change.
/// </summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Collection(ModelInfoProviderSerialCollection.Name)]
public class SqlQueryGeneratorGoldenTests : IClassFixture<ModelInfoProviderFixture>
{
    private const string UpdateGoldenVariable = "UPDATE_GOLDEN_SQL";

    private static readonly SearchParameterInfo Status = Token("status", "Observation-status", "Observation");
    private static readonly SearchParameterInfo Tag = Token("_tag", "Resource-tag", "Resource");
    private static readonly SearchParameterInfo Identifier = Token("identifier", "Patient-identifier", "Patient");
    private static readonly SearchParameterInfo Gender = Token("gender", "individual-gender", "Patient");
    private static readonly SearchParameterInfo Code = Token("code", "clinical-code", "Observation");
    private static readonly SearchParameterInfo Category = Token("category", "Observation-category", "Observation");
    private static readonly SearchParameterInfo Method = Token("method", "Observation-method", "Observation");
    private static readonly SearchParameterInfo Name = new("name", "name", SearchParamType.String, Url("Patient-name"), null, "Patient.name", null, ["Patient"]);
    private static readonly SearchParameterInfo Date = new("date", "date", SearchParamType.Date, Url("clinical-date"), null, "Observation.effective", null, ["Observation"]);
    private static readonly SearchParameterInfo Subject = Reference("subject", "Observation-subject", "Observation", "Patient");
    private static readonly SearchParameterInfo ClinicalPatient = Reference("patient", "clinical-patient", "Observation", "Patient");
    private static readonly SearchParameterInfo Result = Reference("result", "DiagnosticReport-result", "DiagnosticReport", "Observation");
    private static readonly SearchParameterInfo GeneralPractitioner = Reference("general-practitioner", "Patient-general-practitioner", "Patient", "Practitioner");
    private static readonly SearchParameterInfo MembershipSubject = Reference("subject", "DiagnosticReport-subject", "DiagnosticReport", "Patient");
    private static readonly SearchParameterInfo ResourceType = new(SearchParameterNames.ResourceType, SearchParameterNames.ResourceType);
    private static readonly SearchParameterInfo Id = new(SearchParameterNames.Id, SearchParameterNames.Id);
    private static readonly SearchParameterInfo LastUpdated = new(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated);

    private static readonly Dictionary<Uri, short> SearchParamIdsByUrl = new[]
    {
        Status, Tag, Identifier, Gender, Code, Category, Method, Name, Date, Subject, ClinicalPatient, Result, GeneralPractitioner, MembershipSubject,
    }.Select((parameter, i) => (parameter.Url, Id: (short)(40 + i))).ToDictionary(p => p.Url, p => p.Id);

    private static readonly Dictionary<string, short> ResourceTypeIds = new(StringComparer.Ordinal)
    {
        ["Patient"] = 1,
        ["Practitioner"] = 2,
        ["Observation"] = 3,
        ["DiagnosticReport"] = 4,
    };

    private static readonly SmartCompartmentMembershipContext PatientCompartment = new(
        "Patient",
        "patient-a",
        ["Practitioner"],
        [new SmartCompartmentMembershipRule("DiagnosticReport", [MembershipSubject.Url])]);

    private static readonly SearchParamTableExpressionQueryGeneratorFactory QueryGeneratorFactory = new(new SearchParameterToSearchValueTypeMap());

    private static readonly IReadOnlyDictionary<string, Func<GoldenCase>> Cases = new Dictionary<string, Func<GoldenCase>>(StringComparer.Ordinal)
    {
        ["ResourceOnlyEmpty"] = () => new GoldenCase([], Options()),
        ["ResourceOnlyTypeUsesIndexHint"] = () => new GoldenCase([], Options()) { ResourceTableExpressions = [TypeIs("Patient")] },
        ["ResourceOnlyTypeAndId"] = () => new GoldenCase([], Options()) { ResourceTableExpressions = [TypeIs("Patient"), IdIs("patient-a")] },
        ["AllLatest"] = () => new GoldenCase([All(TypeIs("Patient"))], Options()),
        ["AllHistory"] = () => new GoldenCase([All(TypeIs("Patient"))], Options(versions: ResourceVersionType.Latest | ResourceVersionType.History)),
        ["AllSoftDeleted"] = () => new GoldenCase([All(TypeIs("Patient"))], Options(versions: ResourceVersionType.SoftDeleted)),
        ["SingleTokenWithTop"] = () => new GoldenCase([Normal(TokenIs(Status, "final"))], Options()),
        ["TwoParametersUseExists"] = () => new GoldenCase([Normal(TokenIs(Status, "final")), Normal(TokenIs(Tag, "alpha"))], Options()),
        ["MoreThanFiveTablesUseInnerJoin"] = () => new GoldenCase(
            [
                Normal(TokenIs(Status, "final")),
                Normal(TokenIs(Tag, "alpha")),
                Normal(TokenIs(Code, "1234-5")),
                Normal(TokenIs(Category, "vital-signs")),
                Normal(TokenIs(Method, "auscultation")),
                Normal(Expression.SearchParameter(Date, Expression.GreaterThanOrEqual(FieldName.DateTimeStart, null, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)))),
            ],
            Options()),
        ["PreviousNoQueryPlanUsesInnerJoin"] = () => new GoldenCase([Normal(TokenIs(Status, "final")), Normal(TokenIs(Tag, "alpha"))], Options()) { PreviousQueryHadNoPlan = true },
        ["ConcatenationUsesUnionAll"] = () => new GoldenCase(
            [Normal(TokenIs(Status, "final")), Table(TokenIs(Status, "amended"), SearchParamTableExpressionKind.Concatenation)],
            Options()),
        ["UnionFollowedByFilter"] = () => new GoldenCase(
            [
                Table(TokenQueryGenerator.Instance, Expression.Union(UnionOperator.All, [TokenIs(Status, "final"), TokenIs(Tag, "alpha")])),
                Normal(TokenIs(Code, "1234-5")),
            ],
            Options()),
        ["SmartUnionOnly"] = () => new GoldenCase([Table(TokenQueryGenerator.Instance, SmartUnion(TokenIs(Tag, "alpha"), TokenIs(Tag, "beta")))], Options()),
        ["SmartUnionFollowedByFilter"] = () => new GoldenCase(
            [Table(TokenQueryGenerator.Instance, Expression.And(SmartUnion(TokenIs(Tag, "alpha")), TokenIs(Status, "final")))],
            Options()),
        ["LastUpdatedAscendingWithMultiTypeContinuation"] = () => new GoldenCase([], Options(sort: (LastUpdated, SortOrder.Ascending)))
        {
            ResourceTableExpressions =
            [
                Expression.SearchParameter(
                    SqlSearchParameters.PrimaryKeyParameter,
                    Expression.GreaterThan(SqlFieldName.PrimaryKey, null, new PrimaryKeyRange(new PrimaryKeyValue(3, 5000), new BitArray([false, false, false, false, true])))),
            ],
        },
        ["LastUpdatedDescendingWithFilter"] = () => new GoldenCase([Normal(TokenIs(Status, "final"))], Options(sort: (LastUpdated, SortOrder.Descending))),
        ["DateSortDescending"] = () => new GoldenCase([Normal(TokenIs(Status, "final"))], Options(sort: (Date, SortOrder.Descending))),
        ["DateSortAscendingFindsMissingValuesFirst"] = () => new GoldenCase([Normal(TokenIs(Status, "final"))], Options(sort: (Date, SortOrder.Ascending))),
        ["StringSortWithSortValueContinuation"] = () => new GoldenCase(
            [All(TypeIs("Patient"))],
            Options(sort: (Name, SortOrder.Ascending), continuationToken: new ContinuationToken(["smith", 5000L]).ToJson())),
        ["SortWithFilter"] = () => new GoldenCase(
            [Normal(Expression.SearchParameter(Date, Expression.GreaterThanOrEqual(FieldName.DateTimeStart, null, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero))))],
            Options(sort: (Date, SortOrder.Descending))),
        ["MissingTrue"] = () => new GoldenCase(
            [All(TypeIs("Patient")), Table(Expression.MissingSearchParameter(Name, isMissing: true), SearchParamTableExpressionKind.NotExists)],
            Options()),
        ["NotReferenced"] = () => new GoldenCase([All(TypeIs("Patient")), Normal(new NotReferencedExpression(null, null, wildCard: true))], Options()),
        ["ForwardInclude"] = () => new GoldenCase([Normal(TokenIs(Status, "final")), Include(Subject, "Observation", "Patient")], Options()),
        ["TypedReverseInclude"] = () => new GoldenCase([All(TypeIs("Patient")), Include(ClinicalPatient, "Observation", "Patient", reversed: true)], Options()),
        ["MultipleIncludesWithWildcardAndIterate"] = () => new GoldenCase(
            [
                Normal(TokenIs(Status, "final")),
                Include(Subject, "Observation", "Patient"),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, new IncludeExpression(["Observation"], null, "Observation", null, ["Patient", "Practitioner"], wildCard: true, reversed: false, iterate: false), SearchParamTableExpressionKind.Include),
                Include(GeneralPractitioner, "Patient", "Practitioner", iterate: true),
            ],
            Options()),
        ["IncludesOperationTypedReverseIncludeWithCursor"] = () => new GoldenCase(
            [All(TypeIs("Patient")), Include(ClinicalPatient, "Observation", "Patient", reversed: true)],
            Options(includesToken: "[1,100,300,3,250,false]")),
        ["IncludesOperationPageReplayWithCursor"] = () => new GoldenCase(
            [Normal(TokenIs(Status, "final")), Include(Subject, "Observation", "Patient")],
            Options(includesToken: "[3,100,300,1,250,true,null,null,3]")),
        ["IncludesOperationCountWithIterate"] = () => new GoldenCase(
            [Normal(TokenIs(Status, "final")), Include(Subject, "Observation", "Patient"), Include(GeneralPractitioner, "Patient", "Practitioner", iterate: true)],
            Options(countOnly: true, includesToken: "[3,100,300,null,null,false]")),
        ["CountOnlyWithTables"] = () => new GoldenCase([Normal(TokenIs(Status, "final"))], Options(countOnly: true)),
        ["CountOnlyResourceOnly"] = () => new GoldenCase([], Options(countOnly: true)) { ResourceTableExpressions = [TypeIs("Patient")] },
        ["ForwardChain"] = () => new GoldenCase(
            [Normal(TokenIs(Status, "final")), Chain(Subject, "Observation", "Patient", level: 1), Normal(TokenIs(Gender, "male"), chainLevel: 1)],
            Options()),
        ["ReverseChainHas"] = () => new GoldenCase(
            [All(TypeIs("Patient")), Chain(Subject, "Observation", "Patient", level: 1, reversed: true), Normal(TokenIs(Status, "final"), chainLevel: 1)],
            Options()),
        ["NestedChain"] = () => new GoldenCase(
            [All(TypeIs("DiagnosticReport")), Chain(Result, "DiagnosticReport", "Observation", level: 1), Chain(Subject, "Observation", "Patient", level: 2), Normal(TokenIs(Gender, "male"), chainLevel: 2)],
            Options()),
        ["SiblingChainsWithoutDeduplication"] = () => new GoldenCase(
            SiblingChains(),
            Options()),
        ["SiblingChainsWithDeduplication"] = () => new GoldenCase(
            SiblingChains(),
            Options()) { EnableChainSourceDeduplication = true },
        ["SmartCompartmentIncludes"] = () => new GoldenCase(
            [Normal(TokenIs(Status, "final")), Include(Subject, "Observation", "Patient"), Include(ClinicalPatient, "Observation", "Patient", reversed: true)],
            Options()) { Membership = PatientCompartment },
        ["SmartCompartmentChainAndHas"] = () => new GoldenCase(
            [
                All(TypeIs("Observation")),
                Chain(Subject, "Observation", "Patient", level: 1),
                Normal(TokenIs(Gender, "male"), chainLevel: 1),
                Chain(Result, "DiagnosticReport", "Observation", level: 1, reversed: true),
            ],
            Options(countOnly: true)) { Membership = PatientCompartment },
        ["SmartUnionWithInclude"] = () => new GoldenCase(
            [Table(TokenQueryGenerator.Instance, Expression.And(SmartUnion(TokenIs(Tag, "alpha")))), Include(Subject, "Observation", "Patient")],
            Options()),
        ["SmartUnionWithIncludeAndDateSortDescending"] = () => new GoldenCase(
            [Table(TokenQueryGenerator.Instance, Expression.And(SmartUnion(TokenIs(Tag, "alpha")))), Include(Subject, "Observation", "Patient")],
            Options(sort: (Date, SortOrder.Descending))),
        ["ReuseQueryPlans"] = () => new GoldenCase([Normal(TokenIs(Status, "final")), Normal(TokenIs(Tag, "alpha"))], Options()) { ReuseQueryPlans = true },
        ["IdentifierIncludeOptimizesForUnknown"] = () => new GoldenCase(
            [Normal(TokenIs(Identifier, "mrn-1")), Normal(TokenIs(Gender, "male")), Include(GeneralPractitioner, "Patient", "Practitioner")],
            Options()),
        ["NormalizedQueryShapeOnIncludeStatements"] = () => new GoldenCase(
            [Normal(TokenIs(Status, "final")), Include(Subject, "Observation", "Patient")],
            Options()) { NormalizedQueryShape = "Observation?status&_include=Observation:subject" },
    };

    private readonly ISqlServerFhirModel _model = Substitute.For<ISqlServerFhirModel>();
    private readonly SchemaInformation _schemaInformation = new(SchemaVersionConstants.Min, SchemaVersionConstants.Max) { Current = SchemaVersionConstants.Max };

    public SqlQueryGeneratorGoldenTests()
    {
        _model.GetSearchParamId(Arg.Any<Uri>()).Returns(call => SearchParamIdsByUrl[(Uri)call[0]]);
        _model.GetResourceTypeId(Arg.Any<string>()).Returns(call => ResourceTypeIds[(string)call[0]]);
        _model.TryGetResourceTypeId(Arg.Any<string>(), out Arg.Any<short>())
            .Returns(call =>
            {
                call[1] = ResourceTypeIds[(string)call[0]];
                return true;
            });
    }

    public static TheoryData<string> CaseNames => new(Cases.Keys);

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void GivenCanonicalSearch_WhenSqlGenerated_ThenSqlMatchesGoldenAndIsStructurallyValid(string caseName)
    {
        GoldenCase goldenCase = Cases[caseName]();

        using SqlCommand command = new();
        (string sql, SqlQueryGenerator generator, SearchOptions options) = Generate(goldenCase, command);

        SqlQueryStructuralValidator.Validate(sql, command.Parameters, requireSmartCompartmentOnIncludesOrChains: goldenCase.Membership != null);
        AssertMatchesGolden(caseName, Render(sql, command.Parameters, generator, options));
    }

    [Fact]
    public void GivenSmartUnionWithIdentifierAndInclude_WhenSqlGenerated_ThenInsertStatementCarriesTwoOptionClauses()
    {
        GoldenCase goldenCase = new(
            [
                Table(TokenQueryGenerator.Instance, Expression.And(SmartUnion(TokenIs(Tag, "alpha")))),
                Normal(TokenIs(Identifier, "mrn-1")),
                Normal(TokenIs(Gender, "male")),
                Include(GeneralPractitioner, "Patient", "Practitioner"),
            ],
            Options());

        using SqlCommand command = new();
        (string sql, _, _) = Generate(goldenCase, command);

        // Known defect on origin/main, pinned so that fixing it is a deliberate, visible change to this test.
        Assert.Contains("OPTION (OPTIMIZE FOR UNKNOWN)\nOPTION (RECOMPILE)", sql, StringComparison.Ordinal);
        Assert.Contains("parse error", Assert.Single(FindViolations(sql, command)), StringComparison.Ordinal);
    }

    [Fact]
    public void GivenTwoSmartScopesWithIncludeAndDateSort_WhenSqlGenerated_ThenReEmittedScopeUnionMixesColumnCounts()
    {
        GoldenCase goldenCase = new(
            [Table(TokenQueryGenerator.Instance, Expression.And(SmartUnion(TokenIs(Tag, "alpha"), TokenIs(Tag, "beta")))), Include(Subject, "Observation", "Patient")],
            Options(sort: (Date, SortOrder.Descending)));

        using SqlCommand command = new();
        (string sql, _, _) = Generate(goldenCase, command);

        // Known defect on origin/main: the re-emitted second scope joins the first and selects cte0.SortValue, which does not exist.
        Assert.Contains("SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1, cte0.SortValue", sql, StringComparison.Ordinal);
        Assert.Collection(
            FindViolations(sql, command),
            v => Assert.Contains("Union combines 2 column(s) with 3 column(s)", v, StringComparison.Ordinal),
            v => Assert.Contains("'cte0.SortValue' at line 53 is not a column that 'cte0' projects", v, StringComparison.Ordinal));
    }

    private static IReadOnlyList<string> FindViolations(string sql, SqlCommand command) =>
        SqlQueryStructuralValidator.FindViolations(sql, command.Parameters.Cast<SqlParameter>().Select(p => p.ParameterName));

    private (string Sql, SqlQueryGenerator Generator, SearchOptions Options) Generate(GoldenCase goldenCase, SqlCommand command)
    {
        var options = new SqlSearchOptions(goldenCase.Options);
        var root = new SqlRootExpression(goldenCase.Tables, goldenCase.ResourceTableExpressions);
        root = (SqlRootExpression)root.AcceptVisitor(new SortRewriter(QueryGeneratorFactory), options);
        root = (SqlRootExpression)root.AcceptVisitor(MissingSearchParamVisitor.Instance, null);
        root = (SqlRootExpression)root.AcceptVisitor(TopRewriter.Instance, options);
        root = (SqlRootExpression)root.AcceptVisitor(options.IsIncludesOperation ? IncludesOperationRewriter.Instance : IncludeRewriter.Instance, null);
        if (goldenCase.Membership != null)
        {
            root = root.WithSmartCompartmentMembership(goldenCase.Membership);
        }

        var builder = new IndentedStringBuilder(new StringBuilder());
        var generator = new SqlQueryGenerator(
            builder,
            new HashingSqlQueryParameterManager(new SqlQueryParameterManager(command.Parameters)),
            _model,
            _schemaInformation,
            QueryGeneratorFactory,
            goldenCase.ReuseQueryPlans,
            isAsyncOperation: false,
            goldenCase.PreviousQueryHadNoPlan ? SqlExceptionFactory.GetSqlException(SqlErrorCodes.QueryProcessorNoQueryPlan, "no plan") : null,
            goldenCase.EnableChainSourceDeduplication,
            NullLogger.Instance);

        generator.VisitSqlRoot(root, options);
        SqlCommandSimplifier.RemoveRedundantParameters(builder, command.Parameters, NullLogger.Instance);
        string sql = generator.CalculateHashThenAddNormalizedQueryShape(builder.ToString(), goldenCase.NormalizedQueryShape, new SqlQueryHashCalculator(), out _);

        return (sql.Replace("\r\n", "\n", StringComparison.Ordinal), generator, options);
    }

    private static string Render(string sql, SqlParameterCollection parameters, SqlQueryGenerator generator, SearchOptions options)
    {
        var snapshot = new StringBuilder();
        snapshot.Append("-- SearchParamIds: ").AppendJoin(", ", generator.SearchParamIds.Order()).Append('\n');
        snapshot.Append("-- IsSortValueNeeded: ").Append(generator.IsSortValueNeeded(options)).Append('\n');
        foreach (SqlParameter parameter in parameters)
        {
            snapshot.Append(CultureInfo.InvariantCulture, $"-- {parameter.ParameterName} {parameter.SqlDbType}({parameter.Size}) = {FormatValue(parameter.Value)}\n");
        }

        snapshot.Append('\n').Append(sql);
        return snapshot.ToString();
    }

    private static string FormatValue(object value) => value switch
    {
        null or DBNull => "NULL",
        DateTime dateTime => dateTime.ToString("o", CultureInfo.InvariantCulture),
        DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("o", CultureInfo.InvariantCulture),
        string text => $"'{text}'",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    private static void AssertMatchesGolden(string caseName, string actual)
    {
        string fileName = $"{caseName}.golden.txt";
        if (Environment.GetEnvironmentVariable(UpdateGoldenVariable) == "1")
        {
            File.WriteAllText(Path.Combine(FindSourceGoldenDirectory(), fileName), actual);
            return;
        }

        string goldenPath = Path.Combine(AppContext.BaseDirectory, "Features", "Search", "GoldenSql", fileName);
        Assert.True(File.Exists(goldenPath), $"Missing golden snapshot {goldenPath}. Run with {UpdateGoldenVariable}=1 to create it.");
        Assert.Equal(File.ReadAllText(goldenPath).Replace("\r\n", "\n", StringComparison.Ordinal), actual);
    }

    private static string FindSourceGoldenDirectory()
    {
        for (DirectoryInfo directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Microsoft.Health.Fhir.SqlServer.UnitTests.csproj")))
            {
                return Directory.CreateDirectory(Path.Combine(directory.FullName, "Features", "Search", "GoldenSql")).FullName;
            }
        }

        throw new DirectoryNotFoundException($"Could not find the test project directory above {AppContext.BaseDirectory}.");
    }

    private static SearchOptions Options(
        ResourceVersionType versions = ResourceVersionType.Latest,
        (SearchParameterInfo Parameter, SortOrder Order)? sort = null,
        bool countOnly = false,
        string continuationToken = null,
        string includesToken = null)
    {
        return new SearchOptions
        {
            MaxItemCount = 10,
            IncludeCount = 5,
            CountOnly = countOnly,
            ContinuationToken = continuationToken,
            IncludesContinuationToken = includesToken,
            Sort = [sort ?? (LastUpdated, SortOrder.Ascending)],
            SearchParameters = [],
            UnsupportedSearchParams = [],
            ResourceVersionTypes = versions,
        };
    }

    private static Uri Url(string name) => new($"http://hl7.org/fhir/SearchParameter/{name}");

    private static SearchParameterInfo Token(string code, string urlName, string baseType) =>
        new(code, code, SearchParamType.Token, Url(urlName), null, $"{baseType}.{code}", null, [baseType]);

    private static SearchParameterInfo Reference(string code, string urlName, string baseType, string targetType) =>
        new(code, code, SearchParamType.Reference, Url(urlName), null, $"{baseType}.{code}", [targetType], [baseType]);

    private static SearchParameterExpression TypeIs(string resourceType) =>
        Expression.SearchParameter(ResourceType, Expression.StringEquals(FieldName.TokenCode, null, resourceType, false));

    private static SearchParameterExpression IdIs(string id) =>
        Expression.SearchParameter(Id, Expression.StringEquals(FieldName.TokenCode, null, id, false));

    private static SearchParameterExpression TokenIs(SearchParameterInfo parameter, string code) =>
        Expression.SearchParameter(parameter, Expression.StringEquals(FieldName.TokenCode, null, code, false));

    private static UnionExpression SmartUnion(params Expression[] scopePredicates)
    {
        UnionExpression union = Expression.Union(UnionOperator.All, scopePredicates.Select(predicate =>
        {
            MultiaryExpression parameterAnd = Expression.And(predicate);
            parameterAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
            MultiaryExpression scopeAnd = Expression.And(parameterAnd);
            scopeAnd.IsSmartV2UnionExpressionForScopesSearchParameters = true;
            return (Expression)scopeAnd;
        }).ToList());
        union.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        return union;
    }

    private static SearchParamTableExpression[] SiblingChains() =>
    [
        All(TypeIs("Observation")),
        Chain(Subject, "Observation", "Patient", level: 1),
        Normal(TokenIs(Gender, "male"), chainLevel: 1),
        Chain(ClinicalPatient, "Observation", "Patient", level: 1),
        Normal(TokenIs(Gender, "female"), chainLevel: 1),
        Normal(TokenIs(Status, "final")),
    ];

    private static SearchParamTableExpression All(Expression predicate) => new(null, predicate, SearchParamTableExpressionKind.All);

    private static SearchParamTableExpression Normal(Expression predicate, int chainLevel = 0) =>
        Table(predicate, SearchParamTableExpressionKind.Normal, chainLevel);

    private static SearchParamTableExpression Table(Expression predicate, SearchParamTableExpressionKind kind, int chainLevel = 0) =>
        new(predicate.AcceptVisitor(QueryGeneratorFactory, null), predicate, kind, chainLevel);

    private static SearchParamTableExpression Table(SearchParamTableExpressionQueryGenerator generator, Expression predicate) =>
        new(generator, predicate, SearchParamTableExpressionKind.Normal);

    private static SearchParamTableExpression Include(SearchParameterInfo reference, string sourceType, string targetType, bool reversed = false, bool iterate = false) =>
        new(
            IncludeQueryGenerator.Instance,
            new IncludeExpression([reversed ? targetType : sourceType], reference, sourceType, targetType, null, wildCard: false, reversed, iterate),
            SearchParamTableExpressionKind.Include);

    private static SearchParamTableExpression Chain(SearchParameterInfo reference, string sourceType, string targetType, int level, bool reversed = false) =>
        new(
            ChainLinkQueryGenerator.Instance,
            new SqlChainLinkExpression([sourceType], reference, [targetType], reversed),
            SearchParamTableExpressionKind.Chain,
            level);

    private sealed record GoldenCase(IReadOnlyList<SearchParamTableExpression> Tables, SearchOptions Options)
    {
        public IReadOnlyList<SearchParameterExpressionBase> ResourceTableExpressions { get; init; } = [];

        public SmartCompartmentMembershipContext Membership { get; init; }

        public bool ReuseQueryPlans { get; init; }

        public bool PreviousQueryHadNoPlan { get; init; }

        public bool EnableChainSourceDeduplication { get; init; }

        public string NormalizedQueryShape { get; init; }
    }
}
