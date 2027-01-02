// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;
using static Microsoft.Health.Fhir.SqlServer.Features.Search.Planning.MatchFilterFactory;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification;

/// <summary>Exhaustive checks over the stated finite domains, not proofs over all possible searches.</summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Collection(ModelInfoProviderSerialCollection.Name)]
public class SmallDomainTests : IClassFixture<ModelInfoProviderFixture>
{
    /// <summary>Every open or closed lower or upper bound in the domain survives every pair and triple intersection.</summary>
    [Fact]
    public void GivenAllBoundTriples_WhenIntersecting_ThenMembershipIsExactlyConjunction()
    {
        long[] values = [long.MinValue, -2, -1, 0, 1, 2, long.MaxValue];
        var bounds = (from value in values
                      from lower in new[] { false, true }
                      from inclusive in new[] { false, true }
                      select new Constraint(value, lower, inclusive)).ToArray();
        foreach (var a in bounds)
        {
            Assert.Equal(a.Interval, a.Interval.Intersect(a.Interval));
            foreach (var b in bounds)
            {
                var pair = a.Interval.Intersect(b.Interval);
                Assert.Equal(pair, b.Interval.Intersect(a.Interval));
                foreach (long value in values)
                {
                    Assert.Equal(a.Allows(value) && b.Allows(value), pair.Contains(value));
                }

                foreach (var c in bounds)
                {
                    var triple = pair.Intersect(c.Interval);
                    Assert.Equal(triple, a.Interval.Intersect(b.Interval.Intersect(c.Interval)));
                    foreach (long value in values)
                    {
                        Assert.Equal(a.Allows(value) && b.Allows(value) && c.Allows(value), triple.Contains(value));
                    }
                }
            }
        }
    }

    /// <summary>All constants and both polarities of two variables agree with their truth tables after simplification.</summary>
    [Fact]
    public void GivenBooleanTerms_WhenCombining_ThenAllAssignmentsAgree()
    {
        var test = new SearchVerification();
        var probes = new[] { SearchFields.Code, SearchFields.Date }
            .Select(field => test.Plan(SearchFields.Request(Expression.MissingSearchParameter(field, false))).Filter)
            .Cast<MatchFilter.TableExists>().Select(term => term.Probe).ToArray();
        MatchFilter[] atoms = [All, Empty, .. probes.SelectMany(p => new[] { Probe(p, true), Probe(p, false) })];
        foreach (var a in atoms)
        {
            Assert.Equal(a, And(a, All));
            Assert.Equal(a, Or(Empty, a));
            Assert.Equal(Empty, And(a, Empty));
            Assert.Equal(All, Or(a, All));
            foreach (var b in atoms)
            {
                foreach (var c in atoms)
                {
                    for (int mask = 0; mask < 4; mask++)
                    {
                        bool Eval(MatchFilter f) => f switch
                        {
                            MatchFilter.All => true,
                            MatchFilter.Empty => false,
                            MatchFilter.And group => group.Operands.All(Eval),
                            MatchFilter.Or group => group.Operands.Any(Eval),
                            MatchFilter.TableExists exists => (mask & (1 << Array.IndexOf(probes, exists.Probe))) != 0,
                            MatchFilter.TableNotExists missing => (mask & (1 << Array.IndexOf(probes, missing.Probe))) == 0,
                            _ => throw new NotSupportedException(),
                        };
                        Assert.Equal(Eval(a) && (Eval(b) || Eval(c)), Eval(And(a, Or(b, c))));
                        Assert.Equal(Eval(a) || (Eval(b) && Eval(c)), Eval(Or(a, And(b, c))));
                        Assert.Equal(Eval(a) || Eval(b) || Eval(c), Eval(Or(Or(a, b), c)));
                        Assert.Equal(Eval(a) && Eval(b) && Eval(c), Eval(And(a, And(b, c))));
                    }
                }
            }
        }
    }

    /// <summary>Every order, direction and legal cursor state selects exactly the remaining phases.</summary>
    [Fact]
    public void GivenCursorStates_WhenResuming_ThenCompletedPhasesAreNotReadAgain()
    {
        ContinuationToken[] tokens = [null, new([null, 1L]), new(["value", 1L]), new([SqlSearchConstants.SortSentinelValueForCt, 0L])];
        foreach (var direction in Enum.GetValues<SortOrder>())
        {
            OrderSpec[] orders = [new OrderSpec.Surrogate(direction), new OrderSpec.TypeThenSurrogate(direction), new OrderSpec.SearchValue(SearchFields.Date, direction), new OrderSpec.SearchValue(SearchFields.Name, direction)];
            foreach (var order in orders)
            {
                SortPhase[] phases = order is not OrderSpec.SearchValue ? [SortPhase.None] :
                    direction == SortOrder.Ascending ? [SortPhase.Missing, SortPhase.Valued] : [SortPhase.Valued, SortPhase.Missing];
                foreach (var token in tokens)
                {
                    var phase = token == null ? phases[0] : token.SortValue == SqlSearchConstants.SortSentinelValueForCt ? phases[^1] :
                        token.SortValue == null ? SortPhase.Missing : SortPhase.Valued;
                    Assert.Equal(phases.Skip(phase == phases[^1] && phases.Length == 2 ? 1 : 0), SortPhasePlanner.Remaining(order, token));
                }
            }
        }
    }

    /// <summary>One fewer, exactly the boundary and one more exercise underfill, exact fill and lookahead for each phase.</summary>
    [Fact]
    public async Task GivenEachSortPhaseBoundary_WhenFillingAPage_ThenTheServiceDoesNotLoseLookahead()
    {
        var test = new SearchVerification();
        foreach (var direction in Enum.GetValues<SortOrder>())
        {
            foreach (var field in new[] { SearchFields.Date, SearchFields.Name, SearchFields.LastUpdated, SearchFields.ResourceType })
            {
                var options = SearchFields.Request(SearchFields.OfType(field == SearchFields.Date ? "Observation" : "Patient"));
                options.Sort = [(field, direction)];
                var expected = test.Oracle.Matches(options);
                int missing = expected.Count(x => field == SearchFields.Date ? x.Dates.Length == 0 : field == SearchFields.Name && x.Name == null);
                int first = direction == SortOrder.Ascending ? missing : expected.Length - missing;
                foreach (int limit in new[] { first, expected.Length }.SelectMany(n => new[] { n - 1, n, n + 1 }).Where(n => n > 0).Distinct())
                {
                    options.MaxItemCount = limit;
                    var page = await test.Service.SearchAsync(options, CancellationToken.None);
                    Assert.Equal(expected.Take(limit).Select(r => r.Sid), page.Results.Select(e => e.Resource.ResourceSurrogateId));
                    Assert.Equal(limit < expected.Length, page.ContinuationToken != null);
                }
            }
        }
    }

    private readonly record struct Constraint(long Value, bool Lower, bool Inclusive)
    {
        internal ScalarInterval<long> Interval => Lower ? new(new(Value, Inclusive), null) : new(null, new(Value, Inclusive));

        internal bool Allows(long value) => (Inclusive && value == Value) || (Lower ? value > Value : value < Value);
    }
}
