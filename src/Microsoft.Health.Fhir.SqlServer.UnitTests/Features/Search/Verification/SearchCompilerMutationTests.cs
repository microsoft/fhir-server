// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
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
using Row = System.Collections.Generic.Dictionary<string, object>;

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
            var rows = test.Executor.Evaluate(test.Emitter.Emit(plan, shape));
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
    [InlineData("sql.ignore-include-target-type", @"refTarget\.ResourceTypeId = link\.ReferenceResourceTypeId AND ", "")]
    [InlineData("sql.ignore-chain-target-type", @"link1\.ReferenceResourceTypeId = refTarget1\.ResourceTypeId AND ", "")]
    [InlineData("sql.ignore-include-parameter", @" AND link\.SearchParamId = \d+", "")]
    [InlineData("sql.ignore-chain-parameter", @" AND link1\.SearchParamId = \d+", "")]
    [InlineData("sql.drop-statement-tag", @"/\* plan=[0-9A-F]+ stmt=page \*/", "")]
    public void SqlMutantIsKilled(string id, string pattern, string replacement)
    {
        var test = new SearchVerification();
        var plan = Input(test, id);
        var statement = test.Emitter.Emit(plan);
        var sql = new Regex(pattern, RegexOptions.Singleline, TimeSpan.FromSeconds(1)).Replace(statement.Text, replacement, 1);
        CheckMutation(test, id, plan, statement with { Text = sql });
    }

    /// <summary>Mutate the serialized service boundary, then replay the issued tokens against the original resource graph.</summary>
    [Theory]
    [InlineData("service.drop-second-phase-token")]
    [InlineData("service.ignore-second-phase-token")]
    [InlineData("service.lose-match-cursor")]
    public async Task ServiceMutantIsKilled(string id)
    {
        var test = new SearchVerification();
        var request = SortedReplay(SortOrder.Ascending);
        await test.VerifyAsync(request, PhysicalShape.SemiJoin);
        bool applied = false;
        async Task<SearchResult> Search(SearchOptions options)
        {
            if (options.IsIncludesOperation && !options.CountOnly)
            {
                var token = IncludesContinuationToken.FromString(options.IncludesContinuationToken);
                bool loseCursor = id == "service.lose-match-cursor" && token.MatchContinuationToken != null;
                if (loseCursor || (id == "service.ignore-second-phase-token" && token.SecondPhaseContinuationToken != null))
                {
                    applied = true;
                    options = options.Clone();
                    options.IncludesContinuationToken = loseCursor
                        ? WithoutMatchCursor(token).ToJson()
                        : token.WithSecondPhase(null).ToJson();
                }
            }

            var result = await test.Service.SearchAsync(options, CancellationToken.None);
            if (id == "service.drop-second-phase-token" && !options.IsIncludesOperation &&
                IncludesContinuationToken.FromString(result.IncludesContinuationToken) is { SecondPhaseContinuationToken: not null } issued)
            {
                applied = true;
                return new SearchResult(result.Results, result.ContinuationToken, result.SortOrder, result.UnsupportedSearchParameters, result.SearchIssues, issued.WithSecondPhase(null).ToJson())
                {
                    TotalCount = result.TotalCount,
                };
            }

            return result;
        }

        var failure = await Record.ExceptionAsync(() => test.VerifyAsync(request, PhysicalShape.SemiJoin, Search));
        Assert.True(applied, id);
        Assert.IsType<SearchVerification.IncludeMismatchException>(failure);
        output.WriteLine($"{id} ContractKilled=False ResultKilled=True");
    }

    private static IncludesContinuationToken WithoutMatchCursor(IncludesContinuationToken token) =>
        new([
            token.MatchResourceTypeId,
            token.MatchResourceSurrogateIdMin,
            token.MatchResourceSurrogateIdMax,
            token.IncludeResourceTypeId,
            token.IncludeResourceSurrogateId,
            token.SortQuerySecondPhase,
            token.SecondPhaseContinuationToken,
            null,
            token.MatchPageSize,
        ]);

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
            case "sql.ignore-include-parameter":
                return test.Plan(include);
            case "sql.ignore-include-target-type":
                var wildcard = new IncludeExpression(["Observation"], null, "Observation", null, ["Patient", "Observation", "Encounter"], true, false, false);
                var shared = Expression.SearchParameter(Subject, Expression.StringEquals(FieldName.ReferenceResourceId, null, "shared-1", false));
                return test.Plan(Request(Expression.And(OfType("Observation"), shared, wildcard)));
            case "sql.ignore-chain-target-type":
                return test.Plan(Request(Expression.And(OfType("Observation"), Chain(Expression.MissingSearchParameter(Gender, true))), 40));
            case "sql.ignore-chain-parameter":
                return test.Plan(Request(Expression.And(OfType("Observation"), Chain(Token(Gender, "female"))), 40));
            case "sql.include-lookahead":
                include.MaxItemCount = 2;
                return test.Plan(include);
            case "sql.external-reference":
                return test.Plan(Request(Expression.And(include.Expression, Updated(BinaryOperator.GreaterThan, 13), Updated(BinaryOperator.LessThan, 15)), 40));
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
        var script = SqlContractVerifier.Parse(mutant.Text);
        var expected = test.Executor.Evaluate(baseline);
        Assert.NotEmpty(expected);
        bool contractKilled = false;
        try
        {
            SqlContractVerifier.Verify(mutant, original, test.Executor.Shape, script);
        }
        catch (XunitException)
        {
            contractKilled = true;
        }

        var actual = test.Executor.EvaluateMutant(mutant, script);
        bool resultKilled = !expected.Select(Key).SequenceEqual(actual.Select(Key));
        output.WriteLine($"{id} ContractKilled={contractKilled} ResultKilled={resultKilled}");
        Assert.True(id is "sql.fetch-raw" or "sql.drop-statement-tag" ? contractKilled : resultKilled, id);

        static (object Sid, object Match, object Partial) Key(Row row) =>
            (row["ResourceSurrogateId"], row["IsMatch"], row["IsPartial"]);
    }
}
