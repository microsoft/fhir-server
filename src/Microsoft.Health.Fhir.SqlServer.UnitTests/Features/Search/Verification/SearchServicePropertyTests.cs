// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CsCheck;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;
using static Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification.SearchFields;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification;

/// <summary>Bounded differential checks over generated resources, real service pages and both SQL strategies.</summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Collection(ModelInfoProviderSerialCollection.Name)]
public class SearchServicePropertyTests : IClassFixture<ModelInfoProviderFixture>
{
    private const string Seed = "0N0XIzNsQ0O2";
    private const int Iter = 2;

    /// <summary>Iterative includes cannot be replayed. The lookahead target must stay out of the response.</summary>
    [Fact]
    public async Task GivenIterativeIncludes_WhenTheLimitIsExceeded_ThenOnlyTheAllowedPrefixIsReturned()
    {
        var test = new SearchVerification();
        var request = Queries(17).Single(q => q.ContainsIterativeInclude);
        request.IncludeCount = 1;
        request.IncludesOperationSupported = true;
        var result = await test.Service.SearchAsync(request, CancellationToken.None);
        var expected = test.Oracle.Includes(request, test.Oracle.Matches(request)).Take(request.IncludeCount);
        Assert.Equal(expected.Select(r => r.Sid), result.Results.Where(r => r.SearchEntryMode == ValueSets.SearchEntryMode.Include).Select(r => r.Resource.ResourceSurrogateId));
        Assert.Null(result.IncludesContinuationToken);
        Assert.NotEmpty(test.Issues);
    }

    /// <summary>An exact match on the last indexed character cannot match a longer value with the same prefix.</summary>
    [Fact]
    public async Task GivenExactIndexWidth_WhenQueryingAString_ThenOverflowSuffixesAreNotIgnored()
    {
        var test = new SearchVerification();
        var exact = Expression.SearchParameter(Name, Expression.StringEquals(FieldName.String, null, FhirFixture.Overflow[..256], false));
        Assert.Empty(await BothAsync(test, Request(exact)));
    }

    /// <summary>Every seed exercises the full query family rather than relying on random coverage.</summary>
    [Fact]
    public Task GivenGeneratedGraphs_WhenWalkingEveryPage_ThenBothShapesMatchTheOracle() =>
        Gen.Int[1, 100000].SampleAsync(
            async seed =>
            {
                var test = new SearchVerification(seed);
                foreach (var options in Queries(seed))
                {
                    await BothAsync(test, options);
                }
            },
            seed: Seed,
            iter: Iter,
            threads: 1);

    /// <summary>Include replay cannot return a link from the lookahead match or drop a truncated target.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTruncatedRevInclude_WhenReplaying_ThenPagesPartitionIncludedResources(bool descending)
    {
        var test = new SearchVerification();
        var options = Request(Expression.And(OfType("Patient"), Include(true)), 2);
        options.Sort = [(LastUpdated, descending ? SortOrder.Descending : SortOrder.Ascending)];
        options.IncludeCount = 1;
        options.IncludesOperationSupported = true;
        await BothAsync(test, options);
        Assert.NotEmpty(test.Issues);
        Assert.Contains(test.Executor.Statements, s => s.Text.Contains("COUNT_BIG(*) FROM Included", StringComparison.Ordinal));
    }

    /// <summary>The stored procedures use actual TVP values and the requested snapshot boundary.</summary>
    [Fact]
    public async Task GivenLookupShortcuts_WhenSearching_ThenTokenAndSnapshotRowsMatch()
    {
        var test = new SearchVerification();
        test.Service.StoredProcedureLayerIsEnabled = true;
        await BothAsync(test, Request(Expression.And(OfType("Observation"), Token(Code, "red"))));
        Assert.Contains(test.Executor.Statements, statement => statement.Text == "dbo.GetResourcesByTokens");
        var options = Request(OfType("Observation"), 100);
        options.IncludeTotal = TotalType.None;
        string Boundary(int day) => (FhirFixture.At(day).UtcTicks << 3).ToString(CultureInfo.InvariantCulture);
        string globalStartSurrogateId = Boundary(2);
        string globalEndSurrogateId = Boundary(9);
        options.QueryHints =
        [
            (KnownQueryParameterNames.Type, "Observation"),
            (KnownQueryParameterNames.StartSurrogateId, globalStartSurrogateId),
            (KnownQueryParameterNames.EndSurrogateId, Boundary(9)),
            (KnownQueryParameterNames.GlobalEndSurrogateId, globalEndSurrogateId),
        ];
        var snapshot = await test.Service.SearchAsync(options, CancellationToken.None);
        var match = Assert.Single(snapshot.Results);
        Assert.Equal("old", match.Resource.ResourceId);
        Assert.True(match.Resource.IsHistory);
        Assert.Equal("dbo.GetResourcesByTypeAndSurrogateIdRange", test.Executor.Statements[^1].Text);
    }

    /// <summary>Both root selection and traversal must respect compartment and granular grants.</summary>
    [Fact]
    public async Task GivenCompartmentAndGranularScopes_WhenTraversing_ThenResultsOnlyShrink()
    {
        var test = new SearchVerification();
        var root = OfType("Observation");
        var query = Request(Expression.And(root, Include()));
        var original = await BothAsync(test, query);
        var smart = Expression.SmartCompartmentSearch("Patient", "p1", "Observation");
        test.Access.CompartmentResourceType = "Patient";
        var scoped = await BothAsync(test, Request(Expression.And(root, smart, Include())));
        Assert.NotEmpty(scoped);
        Assert.True(scoped.ToHashSet().IsProperSubsetOf(original));
        Assert.All(scoped, sid => Assert.Equal("p1", test.Records.Single(r => r.Sid == sid).Subject));
        await BothAsync(test, Request(Expression.And(root, smart, Chain(Token(Gender, "female")))));
        test.Access.CompartmentResourceType = null;
        var grants = Expression.Union(UnionOperator.All, [
            Expression.And(root, Token(Code, "red")),
            Expression.And(OfType("Patient"), Token(Gender, "female"))]);
        grants.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        var granular = await BothAsync(test, Request(Expression.And(root, grants, Include(allowed: ["Patient", "Observation"]))));
        Assert.NotEmpty(granular);
        Assert.True(granular.ToHashSet().IsProperSubsetOf(original));
        var allowedTarget = Expression.And(OfType("Patient"), Expression.Not(Token(Gender, "male")));
        await BothAsync(test, Request(Expression.And(root, Chain(allowedTarget))));
    }

    private static async Task<long[]> BothAsync(SearchVerification test, SearchOptions options)
    {
        var semi = await test.VerifyAsync(options, PhysicalShape.SemiJoin);
        var join = await test.VerifyAsync(options, PhysicalShape.KeyJoin);
        Assert.Equal(semi, join);
        return semi;
    }

    private static IEnumerable<SearchOptions> Queries(int seed)
    {
        int size = 2 + (seed % 3);
        var patients = OfType("Patient");
        var observations = OfType("Observation");
        var red = Token(Code, "red");
        var lower = Updated(BinaryOperator.GreaterThanOrEqual, 3 + (seed % 5));
        var upper = Updated(BinaryOperator.LessThan, 16);
        var start = Expression.SearchParameter(Date, Expression.LessThan(FieldName.DateTimeStart, null, FhirFixture.At(7)));
        var end = Expression.SearchParameter(Date, Expression.GreaterThan(FieldName.DateTimeEnd, null, FhirFixture.At(3)));
        var female = Token(Gender, "female");
        var value = Expression.SearchParameter(Number, Expression.GreaterThan(FieldName.Number, null, (decimal)(seed % 7)));
        var target = new ChainedExpression(["Encounter"], Subject, ["Patient"], false, female);
        var report = new ChainedExpression(["DiagnosticReport"], Encounter, ["Encounter"], false, target);
        Expression[] expressions =
        [
            Expression.And(observations, red),
            Expression.And(red, value),
            Expression.Or(red, value),
            Expression.And(observations, Expression.Not(red)),
            Expression.And(observations, Expression.MissingSearchParameter(Code, true)),
            Expression.And(observations, Expression.MissingSearchParameter(Code, false)),
            Expression.SearchParameter(Name, Expression.StartsWith(FieldName.String, null, "al", true)),
            Expression.SearchParameter(Name, Expression.StringEquals(FieldName.String, null, "Alice", false)),
            Expression.SearchParameter(Name, Expression.StringEquals(FieldName.String, null, FhirFixture.Overflow, false)),
            Expression.And(start, end),
            Expression.And(start, end, end),
            Expression.SearchParameter(Quantity, Expression.LessThanOrEqual(FieldName.Quantity, null, 3m)),
            Expression.SearchParameter(UriField, Expression.StringEquals(FieldName.Uri, null, "urn:one", false)),
            Expression.SearchParameter(Subject, Expression.And(Expression.Missing(FieldName.ReferenceBaseUri, null), Expression.StringEquals(FieldName.ReferenceResourceId, null, "p1", false))),
            Expression.And(lower, upper),
            Expression.And(lower, upper, Updated(BinaryOperator.GreaterThan, 10)),
            Expression.And(lower, upper, lower, Updated(BinaryOperator.LessThanOrEqual, 13)),
            Expression.And(lower, upper, Updated(BinaryOperator.GreaterThan, 18)),
            Expression.And(observations, Chain(Expression.Not(Token(Gender, "male")))),
            Expression.And(observations, Chain(Expression.MissingSearchParameter(Gender, true))),
            Expression.And(patients, Chain(red, true)),
            report,
            Expression.And(observations, Include()),
            Expression.And(patients, Include(true)),
            Expression.And(observations, new IncludeExpression(["Observation"], null, "Observation", null, ["Patient"], true, false, false)),
        ];
        foreach (var expression in expressions)
        {
            var request = Request(expression, size);
            request.OnlyIds = seed % 2 == 0;
            yield return request;
        }

        var first = new IncludeExpression(["DiagnosticReport"], Encounter, "DiagnosticReport", "Encounter", ["Encounter"], false, false, false);
        var iterate = new IncludeExpression(["DiagnosticReport"], Subject, "Encounter", "Patient", ["Patient"], false, false, true);
        var iterative = Request(Expression.And(OfType("DiagnosticReport"), first, iterate));
        iterative.ContainsIterativeInclude = true;
        yield return iterative;
        var sortedChain = Request(Expression.And(observations, Chain(Expression.Not(Token(Gender, "male")))), 1);
        sortedChain.Sort = [(Date, SortOrder.Descending)];
        yield return sortedChain;
        foreach (var versions in new[]
        {
            ResourceVersionType.History,
            ResourceVersionType.SoftDeleted,
            ResourceVersionType.Latest | ResourceVersionType.History | ResourceVersionType.SoftDeleted,
        })
        {
            var request = Request(observations, 1);
            request.ResourceVersionTypes = versions;
            request.OnlyIds = true;
            yield return request;
        }

        foreach (var order in new[] { SortOrder.Ascending, SortOrder.Descending })
        {
            foreach (var field in new[] { Date, Name, LastUpdated })
            {
                var request = Request(field == Date ? observations : field == Name ? patients : null, size);
                request.Sort = [(field, order)];
                yield return request;
            }
        }
    }
}
