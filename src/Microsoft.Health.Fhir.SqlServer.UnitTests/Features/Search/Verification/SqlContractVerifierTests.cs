// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;
using static Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification.SearchFields;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification;

/// <summary>Checks command shape and the service's no-command contract.</summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Collection(ModelInfoProviderSerialCollection.Name)]
public class SqlContractVerifierTests : IClassFixture<ModelInfoProviderFixture>
{
    /// <summary>The bounded evaluator must reject SQL it cannot interpret rather than report a false match.</summary>
    [Theory]
    [InlineData("SELECT Code1 FROM dbo.T WHERE Code1 IN (SELECT Code1 FROM dbo.T)")]
    [InlineData("SELECT Code1 FROM dbo.T GROUP BY Code1 HAVING COUNT_BIG(*) > 1")]
    [InlineData("SELECT Code1 FROM dbo.T ORDER BY Code1 OFFSET 1 ROWS")]
    [InlineData("SELECT 1 + 2 FROM dbo.T")]
    [InlineData("SELECT Code1 FROM dbo.T a JOIN dbo.T b ON a.Code1 = b.Code1")]
    [InlineData("SELECT Code1 FROM dbo.T WHERE Code1 LIKE '[a-z]'")]
    public void GivenUnmodeledSql_WhenEvaluating_ThenTheOracleStops(string sql)
    {
        var script = SqlContractVerifier.Parse(sql);
        Assert.Throws<NotSupportedException>(() => Evaluator().Run(script));
    }

    /// <summary>Composite and overflow token columns preserve case. Escaped brackets remain literal.</summary>
    [Fact]
    public void GivenTokenColumns_WhenEvaluating_ThenCaseAndEscapesArePreserved()
    {
        var evaluator = Evaluator();
        Assert.Empty(evaluator.Run(SqlContractVerifier.Parse("SELECT Code1 FROM dbo.T WHERE Code1 = 'a' OR Code2 IN ('a') OR CodeOverflow = 'a'")));
        Assert.Single(evaluator.Run(SqlContractVerifier.Parse("SELECT Code1 FROM dbo.T WHERE '[A]' LIKE '![A!]' ESCAPE '!'")));
    }

    private static ScriptDomSqlEvaluator Evaluator() =>
        new(new Dictionary<string, List<Row>> { ["T"] = [new Row { ["Code1"] = "A", ["Code2"] = "A", ["CodeOverflow"] = "A" }] }, new Row());

    /// <summary>Values are not shapes. Each change to a structural dimension changes the fingerprint.</summary>
    [Fact]
    public void GivenShapeVariations_WhenFingerprinting_ThenOnlyParameterValuesAreIgnored()
    {
        var test = new SearchVerification();
        var plan = test.Plan(Request(Token(Code, "red")));
        var differentValue = test.Plan(Request(Token(Code, "tan")));
        var include = test.Plan(Request(Expression.And(Token(Code, "red"), Include())));
        var alternatives = new[]
        {
            plan,
            plan with { Filter = MatchFilterFactory.All },
            plan with { Scope = plan.Scope with { Types = new ResourceTypeSet([2]) } },
            plan with { Page = plan.Page with { Order = new OrderSpec.Surrogate(SortOrder.Descending) } },
            include,
            plan with { Projection = Projection.KeysOnly },
        };
        Assert.Equal(PlanShapeWriter.Fingerprint(plan, "v1", []), PlanShapeWriter.Fingerprint(differentValue, "v1", []));
        Assert.Equal(test.Emitter.Emit(plan).ShapeHash, test.Emitter.Emit(differentValue).ShapeHash);
        Assert.Distinct(alternatives.SelectMany(p => Enum.GetValues<PhysicalShape>().Select(shape => test.Emitter.Emit(p, shape).ShapeHash)));
    }

    /// <summary>A contradictory range returns zero matches, zero total and no statements for either projection.</summary>
    [Fact]
    public async Task GivenImpossibleBounds_WhenSearchingAndCounting_ThenNoSqlIsExecuted()
    {
        var test = new SearchVerification();
        var options = Request(Expression.And(Updated(BinaryOperator.GreaterThan, 8), Updated(BinaryOperator.LessThan, 4)));
        Assert.IsType<MatchFilter.Empty>(test.Plan(options).Filter);
        Assert.Empty(await test.VerifyAsync(options, PhysicalShape.SemiJoin));
        Assert.Empty(test.Executor.Statements);
    }

    /// <summary>Preview and execution share the same contracts for key joins and the default semi join.</summary>
    [Fact]
    public async Task GivenIndexIntersection_WhenExecutingBothShapes_ThenBothMatchTheResourceGraph()
    {
        var test = new SearchVerification();
        var query = Request(Expression.And(OfType("Observation"), Token(Code, "red"), Expression.MissingSearchParameter(Date, false)), 1);
        var expected = await test.VerifyAsync(query, PhysicalShape.SemiJoin);
        Assert.NotEmpty(expected);
        Assert.Equal(expected, await test.VerifyAsync(query, PhysicalShape.KeyJoin));
    }

    /// <summary>A valued cursor compares the sort value first and then seeks past the last resource with that value.</summary>
    [Fact]
    public void GivenValuedCursors_WhenContinuing_ThenSeekParametersAreBoundToTheFetchedRelation()
    {
        var test = new SearchVerification();
        foreach (var field in new[] { Name, Date })
        {
            var request = Request(OfType(field == Name ? "Patient" : "Observation"), 1);
            request.Sort = [(field, SortOrder.Descending)];
            var ordered = test.Oracle.Matches(request);
            var first = ordered[0];
            var cursor = field == Name
                ? new PageCursor(first.Sid, null, null, first.Name)
                : new PageCursor(first.Sid, null, FhirFixture.At(first.Dates.Max(d => d.Start)).DateTime);
            var plan = test.Plan(request, SortPhase.Valued, cursor);
            var statement = test.Emitter.Emit(plan, queryShape: request.NormalizedQueryShape);
            Assert.Contains($"/* fhir=fixture plan={statement.ShapeHash} stmt=page */", statement.Text);
            var remaining = test.Executor.Evaluate(statement);
            Assert.Equal(ordered.Skip(1).Take(2).Select(r => r.Sid), remaining.Select(row => (long)row["ResourceSurrogateId"]));
        }
    }
}
