// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;
using Xunit.Sdk;
using static Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification.SearchFields;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification;

/// <summary>Only a failed contract or a differing result counts as a kill. Syntax and evaluation failures escape.</summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Collection(ModelInfoProviderSerialCollection.Name)]
public class SearchCompilerMutationTests(ITestOutputHelper output) : IClassFixture<ModelInfoProviderFixture>
{
    /// <summary>Unchanged statements and real pages must survive each layer of the differential checks.</summary>
    [Fact]
    public async Task IdentitySurvives()
    {
        var test = new SearchVerification();
        var request = Request(Expression.And(OfType("Observation"), Expression.Not(Token(Code, "blue")), Include()), 2);
        request.OnlyIds = true;
        foreach (var shape in Enum.GetValues<PhysicalShape>())
        {
            Assert.NotEmpty(await test.VerifyAsync(request, shape));
        }

        output.WriteLine("identity survived");
    }

    /// <summary>A synthetic negative grant filters traversal targets independently of the user-supplied chain.</summary>
    [Fact]
    public void GivenNegatedGrant_WhenTraversing_ThenOnlyReferencesToAuthorizedPatientsMatch()
    {
        var test = new SearchVerification();
        var plan = Input(test, "plan.drop-granular-not");
        var allowed = test.Records.Where(r => r.Type == "Patient" && r.Gender != null && r.Gender != "male").Select(r => r.Id).ToHashSet();
        var expected = test.Records.Where(r => r.Type == "Observation" && r.ExternalBase == null && allowed.Contains(r.Subject)).Select(r => r.Sid).Order().ToArray();
        Assert.NotEmpty(expected);
        foreach (var shape in Enum.GetValues<PhysicalShape>())
        {
            test.Executor.Shape = shape;
            var rows = test.Executor.Evaluate(test.Emitter.Emit(plan, shape), plan);
            Assert.Equal(expected, rows.Select(r => (long)r["ResourceSurrogateId"]));
        }
    }

    /// <summary>Compiles altered plans with the real emitter, then checks the original contract and resource identities.</summary>
    [Theory]
    [InlineData("plan.drop-types")]
    [InlineData("plan.flip-invisible")]
    [InlineData("plan.drop-max")]
    [InlineData("plan.drop-chain-auth")]
    [InlineData("plan.drop-include-auth")]
    [InlineData("plan.reverse-order")]
    [InlineData("plan.drop-missing")]
    [InlineData("plan.invert-probe")]
    [InlineData("plan.raise-edge-limit")]
    [InlineData("plan.drop-granular-not")]
    public void PlanMutantIsKilled(string id)
    {
        var test = new SearchVerification();
        var original = Input(test, id);
        var changed = id switch
        {
            "plan.drop-types" => original with { Scope = original.Scope with { Types = ResourceTypeSet.All } },
            "plan.flip-invisible" => original with { Scope = original.Scope with { Versions = original.Scope.Versions with { ExcludeInvisible = false } } },
            "plan.drop-max" => original with { Scope = original.Scope with { SurrogateIds = default } },
            "plan.drop-chain-auth" or "plan.drop-granular-not" => AuthorizeChain(original, TraversalAuth.Unrestricted),
            "plan.drop-include-auth" => AuthorizeEdge(original, TraversalAuth.Unrestricted),
            "plan.reverse-order" => original with { Page = original.Page with { Order = new OrderSpec.TypeThenSurrogate(SortOrder.Descending) } },
            "plan.drop-missing" => original with { Page = original.Page with { Phase = SortPhase.Valued }, Filter = MatchFilterFactory.All },
            "plan.invert-probe" => original with { Filter = new MatchFilter.TableNotExists(((MatchFilter.TableExists)original.Filter).Probe) },
            "plan.raise-edge-limit" => original with { Includes = original.Includes with { PerEdgeLimit = original.Includes.PerEdgeLimit + 1 } },
            _ => throw new ArgumentOutOfRangeException(nameof(id)),
        };
        CheckMutation(test, id, original, test.Emitter.Emit(changed));
    }

    /// <summary>Each rewrite must change the emitted batch and still parse under the same SQL Server grammar.</summary>
    [Theory]
    [InlineData("sql.drop-marker", @"r\.RawResource <> 0xF", "1 = 1")]
    [InlineData("sql.invert-anti-join", "NOT EXISTS", "EXISTS")]
    [InlineData("sql.drop-seek", @"FROM Matched WHERE .*? ORDER BY", "FROM Matched ORDER BY")]
    [InlineData("sql.include-history", @"r\.IsHistory = 0", "1 = 1")]
    [InlineData("sql.include-deleted", @"r\.IsDeleted = 0", "1 = 1")]
    [InlineData("sql.external-reference", @"link\.BaseUri IS NULL", "1 = 1")]
    [InlineData("sql.top-one", @"TOP \(@p\d+\)", "TOP (1)")]
    [InlineData("sql.unordered-includes", @"k\.IsMatch DESC, ", "")]
    [InlineData("sql.include-lookahead", @" WHERE \[Row\] <= @p\d+", "")]
    [InlineData("sql.fetch-raw", @"CAST\(NULL AS varbinary\(max\)\) AS RawResource", "r.RawResource")]
    [InlineData("sql.repeat-cursor", "Sid1 > ", "Sid1 >= ")]
    [InlineData("sql.duplicate-union", "SELECT DISTINCT T1, Sid1 FROM", "SELECT T1, Sid1 FROM")]
    [InlineData("sql.duplicate-probe", @"SELECT DISTINCT p\.ResourceTypeId", "SELECT p.ResourceTypeId")]
    [InlineData("sql.drop-compartment", @"EXISTS \(SELECT 1 FROM dbo\.CompartmentAssignment ca .*?\)\)", "1 = 1")]
    [InlineData("sql.not-in", @"r\.ResourceTypeId = 2", "r.ResourceTypeId NOT IN (1, 3, 4)")]
    [InlineData("sql.tautology", @"r\.ResourceTypeId = 2", "1 = 1 AND 1 = 1 AND r.ResourceTypeId = 2")]
    public void SqlMutantIsKilled(string id, string pattern, string replacement)
    {
        var test = new SearchVerification();
        var plan = Input(test, id);
        var statement = test.Emitter.Emit(plan);
        var sql = new Regex(pattern, RegexOptions.Singleline, TimeSpan.FromSeconds(1)).Replace(statement.Text, replacement, 1);
        CheckMutation(test, id, plan, statement with { Text = sql });
    }

    /// <summary>Changes to row delivery, projection, truncation and the no-command path are visible at the service boundary.</summary>
    [Theory]
    [InlineData("service.force-empty-sql")]
    [InlineData("service.skip-missing")]
    [InlineData("service.drop-partial")]
    [InlineData("service.only-ids-raw")]
    public async Task ServiceMutantIsKilled(string id)
    {
        var test = new SearchVerification();
        var request = Request(OfType("Patient"), 10);
        switch (id)
        {
            case "service.force-empty-sql":
                request.Expression = Expression.And(OfType("Patient"), OfType("Observation"));
                break;
            case "service.skip-missing":
                request.Sort = [(Name, SortOrder.Descending)];
                break;
            case "service.drop-partial":
                request.Expression = Expression.And(OfType("Patient"), Include(true));
                request.IncludeCount = 1;
                request.IncludesOperationSupported = true;
                break;
            case "service.only-ids-raw":
                request.OnlyIds = true;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(id));
        }

        bool partial = false;
        test.Executor.ChangeRows = (_, rows) => partial |= rows.Any(row => row.GetValueOrDefault("IsPartial") is true);
        await test.VerifyAsync(request, PhysicalShape.SemiJoin);
        if (id == "service.drop-partial")
        {
            Assert.True(partial);
        }

        partial = false;
        bool applied = false;
        test.Executor.ChangeRows = (statement, rows) =>
        {
            if (id == "service.skip-missing" && !statement.Result.HasSortValue && statement.Result.Projection != Projection.Count)
            {
                applied = rows.Count != 0;
                rows.Clear();
            }

            if (id == "service.drop-partial")
            {
                foreach (var row in rows.Where(r => r.GetValueOrDefault("IsPartial") is true))
                {
                    applied = true;
                    row["IsPartial"] = false;
                }

                partial |= rows.Any(row => row.GetValueOrDefault("IsPartial") is true);
            }
        };
        test.Issues.Clear();
        var failure = await Record.ExceptionAsync(async () =>
        {
            await test.VerifyAsync(request, PhysicalShape.SemiJoin, async result =>
            {
                if (id == "service.only-ids-raw")
                {
                    applied = true;
                    result.Results.First().Resource.RawResource = new("{}", FhirResourceFormat.Json, false);
                }

                if (id == "service.force-empty-sql")
                {
                    applied = true;
                    var plan = test.Plan(request);
                    await test.Executor.ExecuteAsync(shape => test.Emitter.Emit(plan, shape), (reader, _, ct) => reader.ReadAsync(ct), TimeSpan.FromSeconds(1), CancellationToken.None);
                }

                if (id == "service.drop-partial")
                {
                    Assert.True(partial, "Truncated edge rows must carry IsPartial even when replay also detects overflow.");
                }
            });
        });
        Assert.True(applied, id);
        Assert.IsAssignableFrom<XunitException>(failure);
        output.WriteLine($"{id} killed");
    }

    private static SqlSearchPlan Input(SearchVerification test, string id)
    {
        var all = Request(OfType("Observation"), 40);
        var include = Request(Expression.And(OfType("Observation"), Include()), 40);
        var chain = Request(Expression.And(OfType("Observation"), Chain(Expression.MissingSearchParameter(Gender, false))), 40);
        var compartment = TraversalAuth.Create("Patient", new SmartCompartmentMembershipContext("Patient", "p1", [], []), MatchFilterFactory.All, ResourceTypeSet.All);
        switch (id)
        {
            case "plan.flip-invisible":
            case "sql.drop-marker":
                all.ResourceVersionTypes |= ResourceVersionType.History | ResourceVersionType.SoftDeleted;
                break;
            case "plan.drop-max":
                all.Expression = Expression.And(all.Expression, Updated(BinaryOperator.LessThan, 12));
                break;
            case "plan.drop-chain-auth":
                return AuthorizeChain(test.Plan(chain), compartment);
            case "plan.drop-granular-not":
                var notMale = test.Plan(Request(Expression.Not(Token(Gender, "male")))).Filter;
                return AuthorizeChain(test.Plan(chain), TraversalAuth.Create(null, null, notMale, ResourceTypeSet.All));
            case "plan.drop-include-auth":
                return AuthorizeEdge(test.Plan(include), compartment);
            case "plan.drop-missing":
                all.Sort = [(Date, SortOrder.Descending)];
                return test.Plan(all, SortPhase.Missing);
            case "plan.invert-probe":
                all.Expression = Token(Code, "red");
                break;
            case "plan.raise-edge-limit":
                include.IncludeCount = 1;
                return test.Plan(include);
            case "sql.drop-seek":
            case "sql.repeat-cursor":
                return test.Plan(all, cursor: new PageCursor(test.Records.Single(r => r.Id == "o2").Sid, 2, null));
            case "sql.unordered-includes":
            case "sql.external-reference":
            case "sql.include-lookahead":
                return test.Plan(include);
            case "sql.invert-anti-join":
                all.Expression = Expression.Not(Token(Code, "red"));
                break;
            case "sql.fetch-raw":
                all.OnlyIds = true;
                break;
            case "sql.duplicate-union":
                all.Expression = Expression.Or(Token(Code, "red"), Expression.MissingSearchParameter(Date, false));
                break;
            case "sql.duplicate-probe":
                all.Expression = Expression.And(all.Expression, Expression.MissingSearchParameter(Date, false));
                break;
            case "sql.drop-compartment":
                var filter = new MatchFilter.Compartment(Expression.CompartmentSearch("Patient", "p1", "Observation"));
                return test.Plan(all) with { Filter = filter };
        }

        return test.Plan(all);
    }

    private static SqlSearchPlan AuthorizeChain(SqlSearchPlan plan, TraversalAuth auth)
    {
        var chain = (MatchFilter.Chain)plan.Filter;
        var link = chain.Link;
        var replacement = new ChainLink(link.ReferenceSearchParamId, link.SourceTypes, link.TargetTypes, link.Reversed, auth);
        return plan with { Filter = chain with { Link = replacement } };
    }

    private static SqlSearchPlan AuthorizeEdge(SqlSearchPlan plan, TraversalAuth auth)
    {
        var edge = plan.Includes.Edges.Single();
        var replacement = new IncludeEdge(edge.Id, edge.Reversed, edge.ReferenceSearchParamId, edge.SeedTypes, edge.ProducedTypes, edge.Producers, auth);
        return plan with { Includes = plan.Includes with { Edges = [replacement] } };
    }

    private void CheckMutation(SearchVerification test, string id, SqlSearchPlan original, SearchStatement mutant)
    {
        var baseline = test.Emitter.Emit(original);
        Assert.True(baseline.Text != mutant.Text || !baseline.Parameters.Select(p => p.Value).SequenceEqual(mutant.Parameters.Select(p => p.Value)), id);
        SqlContractVerifier.Parse(mutant.Text);
        var expected = test.Executor.Evaluate(baseline, original);
        Assert.NotEmpty(expected);
        var failure = Record.Exception(() =>
        {
            var actual = test.Executor.Evaluate(mutant, original);
            Assert.Equal(expected.Select(r => (r["ResourceSurrogateId"], r["IsMatch"], r["IsPartial"])), actual.Select(r => (r["ResourceSurrogateId"], r["IsMatch"], r["IsPartial"])));
        });
        Assert.IsAssignableFrom<XunitException>(failure);
        output.WriteLine($"{id} killed");
    }
}
