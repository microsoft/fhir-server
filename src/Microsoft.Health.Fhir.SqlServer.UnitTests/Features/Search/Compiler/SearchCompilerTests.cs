// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Lowering;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using TSql170Parser = Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser;
using TSqlScript = Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Compiler;

/// <summary>Compiles Core searches through the real SQL leaf generators and parses the resulting batch.</summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Collection(ModelInfoProviderSerialCollection.Name)]
public class SearchCompilerTests : IClassFixture<ModelInfoProviderFixture>
{
    private static readonly SearchParameterInfo Type = new("_type", "_type", SearchParamType.Token, SearchParameterNames.ResourceTypeUri);
    private static readonly SearchParameterInfo Code = Parameter("code", SearchParamType.Token);
    private static readonly SearchParameterInfo Other = Parameter("status", SearchParamType.Token);
    private static readonly SearchParameterInfo Date = Parameter("date", SearchParamType.Date);
    private static readonly SearchParameterInfo Subject = Parameter("subject", SearchParamType.Reference, "Patient");
    private static readonly SearchParameterInfo Organization = Parameter("organization", SearchParamType.Reference, "Organization");
    private static readonly SearchCompilationInput Default = new(
        ResourceVersionType.Latest,
        new OrderAndPage(new OrderSpec.TypeThenSurrogate(SortOrder.Ascending), SortPhase.None, null, 5, true),
        Projection.KeysAndResource,
        IncludeMode.None,
        8,
        null);

    private readonly ISqlServerFhirModel _model = Substitute.For<ISqlServerFhirModel>();
    private readonly SearchPlanner _planner;
    private readonly SearchSqlEmitter _emitter;

    /// <summary>Initializes stable database ids for parameter and resource types.</summary>
    public SearchCompilerTests(ModelInfoProviderFixture fixture)
    {
        _ = fixture;
        var types = new Dictionary<string, short>
        {
            ["Patient"] = 1,
            ["Observation"] = 2,
            ["Organization"] = 3,
            ["Device"] = 4,
            ["Encounter"] = 5,
            ["Location"] = 6,
            ["Practitioner"] = 7,
            ["Medication"] = 8,
        };
        _model.ResourceTypeIdRange.Returns(((short)1, (short)8));
        _model.GetResourceTypeId(Arg.Any<string>()).Returns(call => types[call.Arg<string>()]);
        _model.TryGetResourceTypeId(Arg.Any<string>(), out Arg.Any<short>()).Returns(call =>
        {
            bool found = types.TryGetValue((string)call[0], out var id);
            call[1] = id;
            return found;
        });
        _model.GetSearchParamId(Arg.Any<Uri>()).Returns((short)15);
        _model.GetSearchParamId(Code.Url).Returns((short)11);
        _model.GetSearchParamId(Other.Url).Returns((short)12);
        _model.GetSearchParamId(Subject.Url).Returns((short)13);
        _model.GetSearchParamId(Date.Url).Returns((short)14);
        var schema = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max) { Current = SchemaVersionConstants.Max };
        var definitions = new Lazy<ISearchParameterDefinitionManager>(() => Substitute.For<ISearchParameterDefinitionManager>());
        definitions.Value.GetSearchParameter("Resource", "_type").Returns(Type);
        definitions.Value.GetSearchParameter("Patient", "_id").Returns(new SearchParameterInfo("_id", "_id", SearchParamType.Token, SearchParameterNames.IdUri));
        definitions.Value.TryGetSearchParameter("Observation", "subject", out Arg.Any<SearchParameterInfo>()).Returns(call =>
        {
            call[2] = Subject;
            return true;
        });
        var compartmentDefinitions = new Lazy<ICompartmentDefinitionManager>(() => Substitute.For<ICompartmentDefinitionManager>());
        compartmentDefinitions.Value.TryGetResourceTypes(CompartmentType.Patient, out Arg.Any<HashSet<string>>()).Returns(call =>
        {
            call[1] = new HashSet<string> { "Observation" };
            return true;
        });
        compartmentDefinitions.Value.TryGetSearchParams("Observation", CompartmentType.Patient, out Arg.Any<HashSet<string>>()).Returns(call =>
        {
            call[2] = new HashSet<string> { "subject" };
            return true;
        });
        var compartments = new SqlCompartmentSearchRewriter(compartmentDefinitions, definitions);
        var smart = new SmartCompartmentSearchRewriter(compartments, definitions, Options.Create(new CoreFeatureConfiguration()));
        _planner = new SearchPlanner(_model, new SearchParamTableExpressionQueryGeneratorFactory(new SearchParameterToSearchValueTypeMap()), compartments, smart);
        _emitter = new SearchSqlEmitter(_model, schema);
    }

    private enum ClinicalResourceType
    {
        Patient,
        Observation,
    }

    /// <summary>Clinical scope enums and caller type names constrain the same set of resources.</summary>
    [Fact]
    public void GivenClinicalScopeTypeList_WhenIntersectedWithSearchTypes_ThenOnlyAuthorizedTypesRemain()
    {
        var granted = Expression.SearchParameter(Type, Expression.In(FieldName.TokenCode, null, new[] { ClinicalResourceType.Patient, ClinicalResourceType.Observation }));
        var requested = Expression.SearchParameter(Type, Expression.In(FieldName.TokenCode, null, new[] { "Patient", "Organization" }));
        var statement = Compile(Expression.And(granted, requested));

        Assert.Contains("r.ResourceTypeId = 1", statement.Text);
        Assert.DoesNotContain(" IN (", statement.Text);
    }

    /// <summary>Resource keys need no deduplication or payload for id-only requests.</summary>
    [Fact]
    public void GivenResourceOnly_WhenKeysRequested_ThenNoWideDistinctOrPayload()
    {
        var sql = Compile(EqualsValue(Type, "Patient"), Default with { Projection = Projection.KeysOnly }).Text;

        Assert.Contains("r.ResourceTypeId = 1", sql);
        Assert.Contains("CAST(NULL AS varbinary(max)) AS RawResource", sql);
        Assert.DoesNotContain("DISTINCT", sql);
        Assert.DoesNotContain("r.RawResource", sql);
        Assert.Contains("r.IsHistory = 0", sql);
        Assert.Contains("r.IsDeleted = 0", sql);
    }

    /// <summary>Both bounds survive simplification, even with a redundant third one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivenLastUpdatedRange_WhenCompiled_ThenBothTightBoundsPrecedePaging(bool redundant)
    {
        var lower = LastUpdated(BinaryOperator.GreaterThanOrEqual, 5);
        var upper = LastUpdated(BinaryOperator.LessThan, 9);
        var filter = redundant ? Expression.And(lower, upper, LastUpdated(BinaryOperator.GreaterThanOrEqual, 2)) : Expression.And(lower, upper);
        var plan = _planner.Plan(Default, filter);
        var statement = Parse(_emitter.Emit(plan));

        Assert.NotNull(plan.Scope.SurrogateIds.Min);
        Assert.NotNull(plan.Scope.SurrogateIds.Max);
        Assert.Equal(_planner.Plan(Default, lower).Scope.SurrogateIds.Min, plan.Scope.SurrogateIds.Min);
        Assert.Contains("r.ResourceSurrogateId >=", statement.Text);
        Assert.Contains("r.ResourceSurrogateId <=", statement.Text);
        Assert.DoesNotContain("DISTINCT", statement.Text);
        Assert.IsType<MatchFilter.Empty>(_planner.Plan(Default, Expression.And(lower, LastUpdated(BinaryOperator.LessThan, 5))).Filter);
    }

    /// <summary>History and deletion scans discard invisible rows before limiting the result.</summary>
    [Theory]
    [InlineData(ResourceVersionType.History)]
    [InlineData(ResourceVersionType.SoftDeleted)]
    public void GivenNonCurrentVersions_WhenPaged_ThenVisibilityIsCheckedBeforeTop(ResourceVersionType versions)
    {
        var sql = Compile(null, Default with { Versions = versions }).Text;

        Assert.Contains("r.RawResource <> 0xF", sql);
        Assert.True(sql.IndexOf("r.RawResource <> 0xF", StringComparison.Ordinal) < sql.IndexOf("TOP (", StringComparison.Ordinal));
    }

    /// <summary>A resource without any token rows must still be eligible for a leading negation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivenLeadingNot_WhenCompiled_ThenResourceDrivesAntiJoin(bool typed)
    {
        Expression negated = Expression.SearchParameter(Code, Expression.Not(Value("excluded")));
        var sql = Compile(typed ? Expression.And(negated, EqualsValue(Type, "Observation")) : negated).Text;

        Assert.Matches(@"FROM dbo\.Resource r\s+WHERE", sql);
        Assert.Contains("NOT EXISTS (SELECT 1 FROM dbo.TokenSearchParam", sql);
        Assert.DoesNotContain("excluded", sql);
        Assert.DoesNotContain("DISTINCT", sql);
    }

    /// <summary>Negative and absent target values are scoped to the referenced resource.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void GivenChainedNegative_WhenCompiled_ThenAntiJoinCorrelatesToTarget(bool missing, bool valued)
    {
        Expression target = missing ? Expression.MissingSearchParameter(Code, true) : Expression.Not(EqualsValue(Code, "excluded"));
        var page = valued ? new OrderAndPage(new OrderSpec.SearchValue(Date, SortOrder.Descending), SortPhase.Valued, null, 5, true) : Default.Page;
        var sql = Compile(Chain(target), Default with { Page = page }).Text;

        Assert.Matches(@"NOT EXISTS \(SELECT 1 FROM dbo\.TokenSearchParam p WHERE p.ResourceTypeId = refTarget\d+\.ResourceTypeId", sql);
        Assert.DoesNotContain("ROW_NUMBER", sql);
        Assert.Equal(valued, sql.Contains("k.SortValue", StringComparison.Ordinal));
        if (valued)
        {
            Assert.Single(Regex.Matches(sql, "ORDER BY SortValue DESC, Sid1 ASC, T1 ASC"));
            Assert.Contains("ORDER BY k.SortValue DESC, k.Sid1 ASC, k.T1 ASC", sql);
            Assert.Contains("s.IsMax = 1", sql);
        }
    }

    /// <summary>The retry shape joins narrow keys instead of relying on a second correlated semi-join.</summary>
    [Fact]
    public void GivenMultiplePositiveProbes_WhenRetried_ThenKeyJoinReplacesSemiJoin()
    {
        var plan = _planner.Plan(Default, Expression.And(EqualsValue(Code, "a"), EqualsValue(Other, "b")));
        var first = Parse(_emitter.Emit(plan));
        var retry = Parse(_emitter.Emit(plan, PhysicalShape.KeyJoin));

        Assert.Contains("EXISTS (SELECT 1 FROM dbo.TokenSearchParam", first.Text);
        Assert.Contains("JOIN (SELECT DISTINCT p.ResourceTypeId AS T1, p.ResourceSurrogateId AS Sid1", retry.Text);
        Assert.DoesNotContain("EXISTS", retry.Text);
        Assert.NotEqual(first.ShapeHash, retry.ShapeHash);
        Assert.Equal(first.Parameters.Select(p => p.Value), retry.Parameters.Select(p => p.Value));
        Assert.DoesNotMatch(@"DISTINCT[^\n]*RawResource", retry.Text);
    }

    /// <summary>Each grant has its own conjunction, and SQL hints are mutually exclusive.</summary>
    [Fact]
    public void GivenGranularScopes_WhenCompiled_ThenGrantsAreUnionedAndEachGrantIsConjunctive()
    {
        var grants = Expression.Union(UnionOperator.All, [
            Expression.And(EqualsValue(Type, "Patient"), EqualsValue(Code, "a"), EqualsValue(Other, "b")),
            Expression.And(EqualsValue(Type, "Observation"), EqualsValue(Code, "c"))]);
        grants.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var plan = _planner.Plan(Default, grants);
        var sql = Parse(_emitter.Emit(plan, reusePlans: true, recompile: true)).Text;

        Assert.Single(Regex.Matches(sql, "UNION ALL"));
        Assert.Contains("EXISTS (SELECT 1 FROM dbo.TokenSearchParam", sql);
        Assert.Single(Regex.Matches(sql, @"OPTION \("));
        Assert.Contains("OPTION (RECOMPILE)", sql);
        Assert.DoesNotContain("OPTIMIZE FOR UNKNOWN", sql);
        Assert.Matches(@"/\* plan=[0-9A-F]{64} stmt=page \*/", sql);
    }

    /// <summary>Only visible matches seed includes. Iteration reads the explicit predecessor.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivenIterate_WhenPaged_ThenLookaheadAndCursorCannotRestrictProducers(bool operation)
    {
        var input = Default with
        {
            IncludeMode = operation ? IncludeMode.Operation : IncludeMode.Inline,
            IncludeCursor = operation ? new IncludeCursor(319, 999999999L) : null,
        };
        var statement = Compile(Expression.And(Iterate(), Forward()), input);
        var sql = statement.Text;

        Assert.Contains("INSERT INTO @FilteredData", sql);
        Assert.Contains("stmt=match", sql);
        Assert.Contains("stmt=includes", sql);
        Assert.Contains("ROW_NUMBER() OVER (ORDER BY T1 ASC, Sid1 ASC) AS [Row]", sql);
        Assert.Contains("FROM Fetched WHERE [Row] <=", sql);
        Assert.Contains("SELECT T1, Sid1 FROM PageMatches) AS seed", sql);
        Assert.Contains("SELECT T1, Sid1 FROM edge0\nUNION ALL\nSELECT T1, Sid1 FROM PageMatches) AS seed", sql);
        Assert.DoesNotContain("FROM edge1) AS seed", sql);
        Assert.Equal(2, Regex.Matches(sql, @"NOT EXISTS \(SELECT 1 FROM PageMatches").Count);
        Assert.Contains("edge0 AS (SELECT T1, Sid1", sql);
        Assert.Contains("MAX(IsPartial)", sql);
        Assert.Contains("GROUP BY T1, Sid1", sql);
        if (operation)
        {
            Assert.DoesNotContain("999999999", sql);
            Assert.DoesNotMatch(@"\b319\b", sql);
            Assert.Contains(statement.Parameters, p => Equals(p.Value, (short)319));
            Assert.Contains(statement.Parameters, p => Equals(p.Value, 999999999L));
        }
    }

    /// <summary>Counting includes uses no limit, temporary table or sort.</summary>
    [Fact]
    public void GivenIncludesCount_WhenCompiled_ThenOneUnboundedStatementCountsUniqueKeys()
    {
        var input = Default with
        {
            IncludeMode = IncludeMode.OperationCount,
            Projection = Projection.Count,
            IncludeCursor = new(2, 12345),
            ReplayRange = new(100, 300),
            Page = new(new OrderSpec.SearchValue(Date, SortOrder.Ascending), SortPhase.Missing, new(123, 2, null), 3, true),
        };
        var statement = Compile(Expression.And(Forward(), Iterate()), input);
        var sql = statement.Text;

        Assert.Contains("COUNT_BIG(*) FROM Included", sql);
        Assert.DoesNotContain("DateTimeSearchParam", sql);
        Assert.Empty(statement.Parameters);
        Assert.DoesNotContain("TOP (", sql);
        Assert.DoesNotContain("ORDER BY", sql);
        Assert.DoesNotContain("@FilteredData", sql);
        Assert.DoesNotContain("RawResource", sql);
        Assert.Single(Regex.Matches(sql, ";"));
    }

    /// <summary>Membership and Device conditions constrain the candidate, not the seed.</summary>
    [Theory]
    [InlineData(false, "refTarget")]
    [InlineData(true, "refSource")]
    public void GivenCompartmentTraversal_WhenCompiled_ThenCandidateIsAuthorized(bool reversed, string candidate)
    {
        var input = Default with { IncludeMode = IncludeMode.Inline, CompartmentResourceType = "Patient" };
        var edge = new IncludeExpression(["Patient"], Subject, "Observation", "Patient", ["Patient"], false, reversed, false, ["Patient", "Observation"]);
        var membership = new SmartCompartmentMembershipContext(
            "Patient",
            "root-id",
            ["Organization"],
            [new("Observation", [Other.Url])],
            [
                new("Device", Organization.Url.AbsoluteUri, SmartCompartmentConditionalVisibility.HasNoReference),
                new("Device", Organization.Url.AbsoluteUri, SmartCompartmentConditionalVisibility.ReferencesCompartmentRoot),
            ]);
        var includes = new IncludeLowering(_model).Lower(input, [edge], membership, MatchFilterFactory.All);
        var plan = _planner.Plan(Default, null) with { Includes = includes };
        var statement = Parse(_emitter.Emit(plan));
        var sql = statement.Text;
        Assert.Equal([12, 13, 15], statement.SearchParamIds);
        Assert.Contains($"m.ResourceTypeId = {candidate}.ResourceTypeId", sql);
        Assert.Contains($"m.ResourceSurrogateId = {candidate}.ResourceSurrogateId", sql);
        Assert.Contains($"{candidate}.ResourceTypeId IN (1, 2)", sql);
        Assert.Contains("m.BaseUri IS NULL", sql);
        Assert.Contains("NOT EXISTS (SELECT 1 FROM dbo.ReferenceSearchParam m", sql);
        Assert.DoesNotContain("root-id", sql);
        Assert.Throws<UnauthorizedFhirActionException>(() => _planner.Plan(input, edge));
        Assert.Throws<UnauthorizedFhirActionException>(() => _planner.Plan(input, Chain(EqualsValue(Code, "a"))));
    }

    /// <summary>Cycles with no first producer cannot be compiled as finite iteration.</summary>
    [Fact]
    public void GivenCyclicIncludes_WhenLowered_ThenCycleIsRejected()
    {
        var first = new IncludeExpression(["Patient"], Subject, "Observation", "Patient", ["Patient"], false, false, true);
        var second = new IncludeExpression(["Patient"], Subject, "Observation", "Patient", ["Patient"], false, true, true);

        Assert.Throws<SearchOperationNotSupportedException>(() => _planner.Plan(Default with { IncludeMode = IncludeMode.Inline }, Expression.And(first, second)));
    }

    /// <summary>Non-resource lists use their owning generator. Date and number alternatives stay inside their probe.</summary>
    [Fact]
    public void GivenValueAlternatives_WhenLowered_ThenLeafSemanticsSurvive()
    {
        var date = Expression.SearchParameter(Date, Expression.And(
            Expression.GreaterThan(FieldName.DateTimeEnd, null, DateTimeOffset.UnixEpoch),
            Expression.LessThan(FieldName.DateTimeStart, null, DateTimeOffset.UnixEpoch.AddDays(2))));
        var number = Expression.SearchParameter(Parameter("number", SearchParamType.Number), Expression.GreaterThan(FieldName.Number, null, 4m));
        var list = Expression.SearchParameter(Code, Expression.In(FieldName.TokenCode, null, new[] { "red", "blue" }));
        var text = Expression.SearchParameter(Parameter("name", SearchParamType.String), new StringExpression(StringOperator.Contains, FieldName.String, null, "Smith", true));
        var sql = Compile(Expression.And(date, number, list, text)).Text;

        Assert.Contains("IsLongerThanADay", sql);
        Assert.Contains("StartDateTime", sql);
        Assert.Contains("EndDateTime", sql);
        Assert.Contains("HighValue", sql);
        Assert.Contains("TextOverflow", sql);
        Assert.Contains("dbo.TokenSearchParam", sql);
        Assert.DoesNotContain("'red'", sql);
    }

    /// <summary>The next sort phase starts at its first row, even on a resumed request.</summary>
    [Theory]
    [InlineData(SortOrder.Ascending)]
    [InlineData(SortOrder.Descending)]
    public void GivenResumedFirstPhase_WhenCrossingIntoSecondPhase_ThenCursorDoesNotCarryOver(SortOrder direction)
    {
        var order = new OrderSpec.SearchValue(Date, direction);
        var token = direction == SortOrder.Ascending
            ? new ContinuationToken([9123456789L])
            : new ContinuationToken(["2024-12-16T08:00:00.0000000", 9123456789L]);
        var phases = SortPhasePlanner.Remaining(order, token);
        var first = SearchCompilationInput.CreatePage(order, token, phases[0], 3, true);
        var second = SearchCompilationInput.CreatePage(order, token, phases[1], 3, true);

        Assert.Equal(9123456789L, first.Cursor.SurrogateId);
        Assert.Null(second.Cursor);
    }

    /// <summary>Sort cursors must match the column domain.</summary>
    [Fact]
    public void GivenInvalidDateCursor_WhenPlanning_ThenBadRequestIsReturned()
    {
        var order = new OrderSpec.SearchValue(Date, SortOrder.Ascending);
        Assert.Throws<BadRequestException>(() => SearchCompilationInput.CreatePage(order, new ContinuationToken(["invalid", 9L]), SortPhase.Valued, 10, true));
    }

    /// <summary>Materialized references keep type, id and locality on the same row.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivenCoreCompartment_WhenRewritten_ThenOnlyLocalReferencesMatch(bool smart)
    {
        var compartment = smart
            ? Expression.SmartCompartmentSearch("Patient", "root-id", "Observation")
            : Expression.CompartmentSearch("Patient", "root-id", "Observation");
        var input = Default with { CompartmentResourceType = smart ? "Patient" : null, IncludeMode = IncludeMode.Inline };
        var statement = Compile(Expression.And(compartment, Forward()), input);

        Assert.Contains("FROM dbo.ReferenceSearchParam p", statement.Text);
        Assert.Contains("BaseUri IS NULL", statement.Text);
        Assert.Contains("ReferenceResourceTypeId", statement.Text);
        Assert.Contains("ReferenceResourceId", statement.Text);
        Assert.Contains(statement.Parameters, p => Equals(p.Value, "root-id"));
        Assert.Equal(smart, statement.Text.Contains("m.ResourceTypeId = refTarget.ResourceTypeId", StringComparison.Ordinal));
    }

    /// <summary>Both compartment membership and scoped search predicates apply to the far side of each link.</summary>
    [Theory]
    [InlineData(false, "refTarget")]
    [InlineData(true, "refSource")]
    public void GivenSmartChain_WhenCompiled_ThenBothGuardsConstrainTheCandidate(bool reversed, string candidate)
    {
        var compartment = Expression.SmartCompartmentSearch("Patient", "root-id", "Observation");
        var target = Expression.And(EqualsValue(Code, "requested"), EqualsValue(Other, "granted"));
        var chain = new ChainedExpression(["Observation"], Subject, ["Patient"], reversed, target);
        var sql = Compile(Expression.And(compartment, chain), Default with { CompartmentResourceType = "Patient" }).Text;

        Assert.Matches($@"m\.ResourceSurrogateId = {candidate}\d+\.ResourceSurrogateId", sql);
        Assert.Equal(2, Regex.Matches(sql, $@"p\.ResourceSurrogateId = {candidate}\d+\.ResourceSurrogateId").Count);
        Assert.Contains("m.BaseUri IS NULL", sql);
    }

    /// <summary>Overlapping date bounds are paired only within one parameter binding.</summary>
    [Fact]
    public void GivenPeriodBounds_WhenCombined_ThenStartAndEndAreNotIntersectedAsAScalar()
    {
        var lower = Expression.SearchParameter(Date, Expression.GreaterThan(FieldName.DateTimeEnd, null, DateTimeOffset.UnixEpoch.AddDays(9)));
        var upper = Expression.SearchParameter(Date, Expression.LessThan(FieldName.DateTimeStart, null, DateTimeOffset.UnixEpoch));
        var plan = _planner.Plan(Default, Expression.And(lower, upper));

        var probe = Assert.IsType<MatchFilter.TableExists>(plan.Filter);
        Assert.Equal(2, probe.Probe.Arms.Count);
        var sql = Parse(_emitter.Emit(plan)).Text;
        Assert.Contains("IsLongerThanADay", sql);
        Assert.Contains("EndDateTime", sql);
        Assert.Contains("StartDateTime", sql);
        Assert.IsType<MatchFilter.And>(_planner.Plan(Default, Expression.And(lower, upper, lower)).Filter);
    }

    /// <summary>Each chain has its own target alias, including a nested reverse hop.</summary>
    [Fact]
    public void GivenNestedAndSiblingLinks_WhenCompiled_ThenEveryTargetHasItsOwnCorrelation()
    {
        var reverse = new ChainedExpression(["Observation"], Subject, ["Patient"], true, Expression.MissingSearchParameter(Other, false));
        var sql = Compile(Expression.And(Chain(reverse), Chain(EqualsValue(Code, "a")))).Text;

        Assert.Contains("refTarget1", sql);
        Assert.Contains("refSource2", sql);
        Assert.Contains("refTarget3", sql);
        Assert.Contains("link2.ReferenceResourceId = refTarget1.ResourceId", sql);
        Assert.Contains("p.ResourceSurrogateId = refSource2.ResourceSurrogateId", sql);
    }

    /// <summary>Multiple producers and a circular include each contribute at most one traversal.</summary>
    [Fact]
    public void GivenTwoProducersAndACircularReference_WhenCompiled_ThenNoCteReadsItself()
    {
        var second = new IncludeExpression(["Observation"], Subject, "Observation", "Patient", ["Patient"], false, false, false);
        var self = new IncludeExpression(["Observation"], Subject, "Patient", "Patient", ["Patient"], false, false, true);
        var plan = _planner.Plan(Default with { IncludeMode = IncludeMode.Inline }, Expression.And(Forward(), second, self));
        var sql = Parse(_emitter.Emit(plan)).Text;

        Assert.Equal(2, plan.Includes.Edges[2].Producers.OfType<ProducerRef.Edge>().Count());
        Assert.Contains("SELECT T1, Sid1 FROM edge0\nUNION ALL\nSELECT T1, Sid1 FROM edge1", sql);
        Assert.DoesNotContain("FROM edge2) AS seed", sql);
    }

    /// <summary>Missing and valued phases cannot contradict a matching parameter constraint.</summary>
    [Fact]
    public void GivenValuedFilter_WhenPlanningMissingPhase_ThenNoRowsArePossible()
    {
        var exists = Expression.MissingSearchParameter(Date, false);
        var page = new OrderAndPage(new OrderSpec.SearchValue(Date, SortOrder.Ascending), SortPhase.Missing, null, 5, true);
        Assert.IsType<MatchFilter.Empty>(_planner.Plan(Default with { Page = page }, exists).Filter);
    }

    /// <summary>A sort parameter that only some alternatives filter on leaves resources without a value.</summary>
    [Fact]
    public void GivenSortParameterOnlyInAlternatives_WhenPlanningMissingPhase_ThenRowsRemainPossible()
    {
        var dated = Expression.SearchParameter(Date, Expression.GreaterThan(FieldName.DateTimeStart, null, DateTimeOffset.UnixEpoch));
        var page = new OrderAndPage(new OrderSpec.SearchValue(Date, SortOrder.Ascending), SortPhase.Missing, null, 5, true);
        var plan = _planner.Plan(Default with { Page = page }, Expression.Or(dated, EqualsValue(Code, "a")));

        Assert.IsNotType<MatchFilter.Empty>(plan.Filter);
        Assert.Contains("NOT EXISTS", Parse(_emitter.Emit(plan)).Text);
    }

    /// <summary>The FHIR query shape labels every statement and leaves the plan hash alone.</summary>
    [Fact]
    public void GivenQueryShape_WhenEmitted_ThenEveryStatementIsLabelledAndTheHashIsUnchanged()
    {
        var plan = _planner.Plan(Default with { IncludeMode = IncludeMode.Inline }, Expression.And(EqualsValue(Code, "raw-value"), Forward()));
        var plain = Parse(_emitter.Emit(plan));
        var labelled = Parse(_emitter.Emit(plan, queryShape: "Observation?_include&code"));

        Assert.Equal(plain.ShapeHash, labelled.ShapeHash);
        Assert.DoesNotContain("fhir=", plain.Text);
        Assert.DoesNotContain("raw-value", labelled.Text);
        Assert.Equal(2, Regex.Matches(labelled.Text, @"/\* fhir=Observation\?_include&code plan=[0-9A-F]{64} stmt=(match|includes) \*/").Count);
        Assert.Equal(plain.Text, labelled.Text.Replace("fhir=Observation?_include&code ", string.Empty, StringComparison.Ordinal));
    }

    /// <summary>An include reads only includes that come before it, however the request lists them.</summary>
    [Fact]
    public void GivenIncludesInAnyOrder_WhenLowered_ThenEveryEdgeReadsOnlyEarlierEdges()
    {
        Expression[][] orders =
        [
            [Forward(), Iterate(), EqualsValue(Code, "a")],
            [Iterate(), Forward(), EqualsValue(Code, "a")],
            [EqualsValue(Code, "a"), Iterate(), Forward()],
        ];
        foreach (var order in orders)
        {
            var edges = _planner.Plan(Default with { IncludeMode = IncludeMode.Inline }, Expression.And(order)).Includes.Edges;

            Assert.Equal(2, edges.Count);
            Assert.Equal([new ProducerRef.Matches()], edges[0].Producers);
            Assert.Equal([3], edges[1].ProducedTypes.Ids);
            Assert.Contains(new ProducerRef.Edge(edges[0].Id), edges[1].Producers);
            Assert.All(edges, edge => Assert.All(edge.Producers.OfType<ProducerRef.Edge>(), producer => Assert.True(producer.Id < edge.Id)));
        }
    }

    /// <summary>A lower bound on the end and an upper bound on the start describe one period, so they bind to one row.</summary>
    [Theory]
    [InlineData(BinaryOperator.GreaterThanOrEqual, BinaryOperator.LessThanOrEqual)]
    [InlineData(BinaryOperator.GreaterThan, BinaryOperator.LessThan)]
    [InlineData(BinaryOperator.GreaterThanOrEqual, BinaryOperator.LessThan)]
    [InlineData(BinaryOperator.GreaterThan, BinaryOperator.LessThanOrEqual)]
    public void GivenOverlapBounds_WhenCombined_ThenTheyShareOneRow(BinaryOperator lower, BinaryOperator upper)
    {
        var start = Bound(Date, upper, FieldName.DateTimeStart);
        var end = Bound(Date, lower, FieldName.DateTimeEnd);
        var other = EqualsValue(Code, "a");
        List<Expression> terms = [start, other, end];

        SameRowDateCombiner.Combine(terms);

        Assert.Equal(2, terms.Count);
        Assert.Same(other, terms[0]);
        var combined = Assert.IsType<MultiaryExpression>(Assert.IsType<SearchParameterExpression>(terms[1]).Expression);
        Assert.Equal(MultiaryOperator.And, combined.MultiaryOperation);
        Assert.Equal([end.Expression, start.Expression], combined.Expressions);
    }

    /// <summary>Bounds that do not describe one overlapping period stay independent.</summary>
    [Fact]
    public void GivenBoundsThatCannotShareARow_WhenCombined_ThenTheyStaySeparate()
    {
        var start = Bound(Date, BinaryOperator.LessThan, FieldName.DateTimeStart);
        var end = Bound(Date, BinaryOperator.GreaterThan, FieldName.DateTimeEnd);
        var other = new SearchParameterInfo("issued", "issued", SearchParamType.Date, new Uri("http://hl7.org/fhir/SearchParameter/issued"));
        Expression[][] separate =
        [
            [start, end, start],
            [end, end],
            [start, start],
            [Bound(Date, BinaryOperator.GreaterThan, FieldName.DateTimeStart), Bound(Date, BinaryOperator.LessThan, FieldName.DateTimeEnd)],
            [start, Bound(Date, BinaryOperator.GreaterThan, FieldName.DateTimeEnd, 1)],
            [start, Bound(other, BinaryOperator.GreaterThan, FieldName.DateTimeEnd)],
            [Bound(Code, BinaryOperator.LessThan, FieldName.DateTimeStart), Bound(Code, BinaryOperator.GreaterThan, FieldName.DateTimeEnd)],
            [start],
        ];
        foreach (var expressions in separate)
        {
            List<Expression> terms = [.. expressions];
            SameRowDateCombiner.Combine(terms);
            Assert.Equal(expressions, terms);
        }
    }

    /// <summary>A resource predicate and an index predicate on a chain target both constrain that target, and the match type narrows the index probe.</summary>
    [Fact]
    public void GivenChainTargetWithResourceAndIndexPredicates_WhenCompiled_ThenBothConstrainTheTarget()
    {
        var target = Expression.And(EqualsValue(Type, "Patient"), EqualsValue(Code, "a"));
        var sql = Compile(Expression.And(EqualsValue(Type, "Observation"), EqualsValue(Other, "final"), Chain(target))).Text;

        Assert.Contains("p.ResourceTypeId = 2 AND", sql);
        Assert.DoesNotContain("scalarRow", sql);
        Assert.Matches(@"refTarget\d+\.ResourceTypeId = 1", sql);
        Assert.Matches(@"p\.ResourceTypeId = refTarget\d+\.ResourceTypeId AND p\.ResourceSurrogateId = refTarget\d+\.ResourceSurrogateId", sql);
    }

    /// <summary>Only current, non-deleted resources can be unassigned, because historical versions have no reference index rows.</summary>
    [Fact]
    public void GivenNotReferencingExpression_WhenCompiled_ThenOnlyCurrentResourcesWithoutTheReferenceMatch()
    {
        var sql = Compile(Expression.NotReferencing("Device", Subject)).Text;

        Assert.Contains("r.IsHistory = 0 AND r.IsDeleted = 0 AND r.ResourceTypeId = 4", sql);
        Assert.Contains("NOT EXISTS (SELECT 1 FROM dbo.ReferenceSearchParam a", sql);
        Assert.Contains("a.ResourceTypeId = r.ResourceTypeId AND a.ResourceSurrogateId = r.ResourceSurrogateId AND a.SearchParamId = 13", sql);
    }

    /// <summary>Both anti-reference directions and plain counts stay key-only.</summary>
    [Fact]
    public void GivenAntiReferences_WhenCounting_ThenNoResourceBodyIsProjected()
    {
        var filter = Expression.And(new NotReferencedExpression(Subject, "Observation", false), Expression.NotReferencing("Device", Subject));
        var sql = Compile(filter, Default with { Projection = Projection.Count }).Text;

        Assert.Equal(2, Regex.Matches(sql, @"NOT EXISTS \(").Count);
        Assert.Contains("COUNT_BIG(*) FROM Matched", sql);
        Assert.DoesNotContain("RawResource", sql);
        Assert.DoesNotContain("TOP (", sql);
    }

    /// <summary>Wildcard reverse includes restrict seeds to the match types, not their outgoing reference types.</summary>
    [Fact]
    public void GivenReverseWildcard_WhenCompiled_ThenWildcardIsNotResolvedAsAType()
    {
        var edge = new IncludeExpression(["Patient"], null, "*", null, ["Organization"], true, true, false);
        var sql = Compile(edge, Default with { IncludeMode = IncludeMode.Inline }).Text;

        Assert.Contains("seed.T1 = 1", sql);
        Assert.DoesNotContain("link.SearchParamId =", sql);
        Assert.Contains("JOIN dbo.Resource refSource", sql);
    }

    /// <summary>Both string and date sort values are bound, then ordered consistently across includes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivenSortedContinuation_WhenPagingWithIncludes_ThenAllCursorComponentsAreBound(bool text)
    {
        var order = new OrderSpec.SearchValue(text ? Parameter("name", SearchParamType.String) : Date, SortOrder.Descending);
        var value = text ? "Smith" : "2024-12-16T08:00:00.0000000";
        var page = SearchCompilationInput.CreatePage(order, new ContinuationToken([value, (short)77, 9876543210L]), SortPhase.Valued, 5, true);
        var input = Default with { Page = page, IncludeMode = IncludeMode.Inline };
        var statement = Parse(_emitter.Emit(_planner.Plan(input, Forward()), reusePlans: true, recompile: true));

        Assert.Contains(statement.Parameters, p => Equals((short)77, p.Value));
        Assert.Contains(statement.Parameters, p => Equals(9876543210L, p.Value));
        Assert.DoesNotContain(value, statement.Text);
        Assert.DoesNotContain("9876543210", statement.Text);
        Assert.Contains("SortValue <", statement.Text);
        Assert.Contains("Sid1 >", statement.Text);
        Assert.Contains("T1 >", statement.Text);
        Assert.Contains("k.SortValue DESC, k.Sid1 ASC, k.T1 ASC", statement.Text);
        Assert.Equal(2, Regex.Matches(statement.Text, @"OPTION \(RECOMPILE\)").Count);
        Assert.DoesNotContain("OPTIMIZE FOR UNKNOWN", statement.Text);
    }

    /// <summary>Target filters from granular grants apply to each included candidate.</summary>
    [Fact]
    public void GivenGranularInclude_WhenCompiled_ThenPrimaryGrantsAreNotReplacedByTypeChecks()
    {
        var grants = Expression.Union(UnionOperator.All, [
            Expression.And(EqualsValue(Type, "Patient"), EqualsValue(Code, "a")),
            Expression.And(EqualsValue(Type, "Observation"), EqualsValue(Other, "b"))]);
        grants.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var sql = Compile(Expression.And(grants, Forward()), Default with { IncludeMode = IncludeMode.Inline }).Text;

        Assert.Contains("p.ResourceTypeId = refTarget.ResourceTypeId", sql);
        Assert.Contains("p.ResourceSurrogateId = refTarget.ResourceSurrogateId", sql);
        Assert.Contains("/* HASH ", sql);
        Assert.DoesNotContain("'a'", sql);
    }

    /// <summary>Excluded targets disappear without turning an empty target set into an unrestricted traversal.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GivenUnsupportedImplicitTargets_WhenIncluding_ThenOnlyResolvedTypesCanMatch(bool supported)
    {
        string[] targets = supported ? ["Citation", "Patient"] : ["Citation"];
        var subject = Parameter("subject", SearchParamType.Reference, targets);
        var edge = new IncludeExpression(["Observation"], subject, "Observation", null, targets, false, false, false);
        var plan = _planner.Plan(Default with { IncludeMode = IncludeMode.Inline }, edge);
        var resolved = Assert.Single(plan.Includes.Edges).ProducedTypes;
        Assert.True(resolved.IsRestricted);
        Assert.Equal(supported ? new short[] { 1 } : [], resolved.Ids);
        Assert.Contains(supported ? "refTarget.ResourceTypeId = 1" : "AND 1 = 0", Parse(_emitter.Emit(plan)).Text);
    }

    /// <summary>Unknown or mutually exclusive _type constraints lower to an empty match rather than throwing.</summary>
    [Fact]
    public void GivenUnknownOrConflictingTypes_WhenPlanned_ThenScopeIsEmptyWithoutThrowing()
    {
        var unknown = _planner.Plan(Default, EqualsValue(Type, "Patient1"));
        Assert.True(unknown.Scope.Types.IsRestricted);
        Assert.Empty(unknown.Scope.Types.Ids);
        Assert.IsType<MatchFilter.Empty>(unknown.Filter);

        var mixed = _planner.Plan(Default, Expression.SearchParameter(Type, Expression.Or(
            Expression.StringEquals(FieldName.TokenCode, null, "Patient", false),
            Expression.StringEquals(FieldName.TokenCode, null, "Patient1", false))));
        Assert.Equal([1], mixed.Scope.Types.Ids);
        Assert.IsNotType<MatchFilter.Empty>(mixed.Filter);

        var conflicting = _planner.Plan(Default, Expression.And(EqualsValue(Type, "Patient"), EqualsValue(Type, "Observation")));
        Assert.IsType<MatchFilter.Empty>(conflicting.Filter);
    }

    /// <summary>Equal fingerprints imply the same SQL, including LIKE escape clauses but excluding the value hash.</summary>
    [Fact]
    public void GivenEscapedLikeValues_WhenHashing_ThenOnlyIdenticalSqlSharesAShape()
    {
        var name = Parameter("name", SearchParamType.String);
        SearchStatement StartsWith(string value) => Compile(Expression.SearchParameter(name, Expression.StartsWith(FieldName.String, null, value, true)));
        Assert.NotEqual(StartsWith("al").ShapeHash, StartsWith("a_l").ShapeHash);
        string[] values = ["al", "bo", "a_l", "b%o", "a!l", "[al", "al]", "!", "[]", "%_"];
        var corpus = values.SelectMany(value => new[]
        {
            StartsWith(value),
            Compile(Expression.SearchParameter(name, Expression.StringEquals(FieldName.String, null, value, true))),
        });
        foreach (var group in corpus.GroupBy(s => s.ShapeHash))
        {
            Assert.Single(group.Select(s => Regex.Replace(s.Text, @"/\* HASH .*?\*/", string.Empty)).Distinct());
        }
    }

    /// <summary>The sort join enforces existence once without dropping statistics or contradictory missing checks.</summary>
    [Fact]
    public void GivenValuedSort_WhenCompiled_ThenOnlySortedReadsTheSortTable()
    {
        var page = new OrderAndPage(new OrderSpec.SearchValue(Date, SortOrder.Descending), SortPhase.Valued, null, 5, true);
        var input = Default with { Page = page };
        var plan = _planner.Plan(input, EqualsValue(Type, "Observation"));
        var statement = Parse(_emitter.Emit(plan));
        Assert.Single(Regex.Matches(statement.Text, "dbo.DateTimeSearchParam"));
        Assert.Equal([14], statement.SearchParamIds);
        Assert.Contains(new SearchStatisticKey("dbo.DateTimeSearchParam", "StartDateTime", 2, 14, null), new SearchStatisticsCollector(_model).Collect(plan));
        Assert.IsType<MatchFilter.Empty>(_planner.Plan(input, Expression.MissingSearchParameter(Date, true)).Filter);
    }

    /// <summary>Every reference operator contributes its parameter to Query.SearchParamIds.</summary>
    [Fact]
    public void GivenReferencePredicates_WhenEmitted_ThenTelemetryIncludesBothDirections()
    {
        Assert.Equal([11, 13], Compile(Chain(EqualsValue(Code, "a"))).SearchParamIds);
        Assert.Equal([13], Compile(new NotReferencedExpression(Subject, "Observation", false)).SearchParamIds);
        Assert.Equal([13], Compile(Expression.NotReferencing("Device", Subject)).SearchParamIds);
    }

    /// <summary>Statistics preserve reference target ids and bounded missing probes.</summary>
    [Fact]
    public void GivenReferenceAndBoundedMissing_WhenCollectingStats_ThenSpecificKeysAreReturned()
    {
        var plan = _planner.Plan(Default, Expression.And(
            EqualsValue(Type, "Observation"),
            Expression.SearchParameter(Subject, Expression.StringEquals(FieldName.ReferenceResourceType, null, "Patient", false)),
            Expression.MissingSearchParameter(Code, true),
            LastUpdated(BinaryOperator.GreaterThan, 5)));
        var stats = new SearchStatisticsCollector(_model).Collect(plan);

        Assert.Contains(new SearchStatisticKey("dbo.ReferenceSearchParam", "ReferenceResourceId", 2, 13, 1), stats);
        Assert.Contains(new SearchStatisticKey("dbo.TokenSearchParam", "ResourceSurrogateId", 2, 11, null), stats);
    }

    private static SearchParameterInfo Parameter(string code, SearchParamType type, params string[] targets) =>
        new(code, code, type, new Uri($"http://example.org/{code}"), targetResourceTypes: targets);

    private static Expression Value(string value) => Expression.StringEquals(FieldName.TokenCode, null, value, false);

    private static Expression EqualsValue(SearchParameterInfo parameter, string value) => Expression.SearchParameter(parameter, Value(value));

    private static Expression LastUpdated(BinaryOperator op, int days) => Expression.SearchParameter(
        new SearchParameterInfo("_lastUpdated", "_lastUpdated", SearchParamType.Date, SearchParameterNames.LastUpdatedUri),
        new BinaryExpression(op, FieldName.DateTimeStart, null, DateTimeOffset.UnixEpoch.AddDays(days)));

    private static SearchParameterExpression Bound(SearchParameterInfo parameter, BinaryOperator op, FieldName field, int? component = null) =>
        Expression.SearchParameter(parameter, new BinaryExpression(op, field, component, DateTimeOffset.UnixEpoch));

    private static ChainedExpression Chain(Expression target) => new(["Observation"], Subject, ["Patient"], false, target);

    private static IncludeExpression Forward() => new(["Observation"], Subject, "Observation", "Patient", ["Patient"], false, false, false);

    private static IncludeExpression Iterate() => new(["Observation"], Organization, "Patient", "Organization", ["Organization"], false, false, true);

    private static SearchStatement Parse(SearchStatement statement)
    {
        using var input = new StringReader(statement.Text);
        var script = (TSqlScript)new TSql170Parser(true).Parse(input, out var errors);
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(error => $"{error.Line}:{error.Column} {error.Message}")) + "\n" + statement.Text);
        var statements = Assert.Single(script.Batches).Statements;
        Assert.Equal(statement.Text.Contains("INSERT INTO @FilteredData", StringComparison.Ordinal) ? 3 : 1, statements.Count);
        foreach (var parsed in statements)
        {
            var sql = statement.Text.Substring(parsed.StartOffset, parsed.FragmentLength);
            Assert.True(Regex.Matches(sql, @"OPTION \(").Count <= 1, sql);
        }

        return statement;
    }

    private SearchStatement Compile(Expression expression, SearchCompilationInput input = null) =>
        Parse(_emitter.Emit(_planner.Plan(input ?? Default, expression)));
}
