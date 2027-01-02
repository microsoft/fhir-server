// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Data;
using System.Linq;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.Test.Utilities;
using Xunit;
using static Microsoft.Health.Fhir.SqlServer.Features.Search.Planning.MatchFilterFactory;
using SqlParameter = Microsoft.Data.SqlClient.SqlParameter;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Planning;

/// <summary>Verifies search semantics before physical planning.</summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
public class SearchPlanTests
{
    /// <summary>Checks every pair of open, closed and unbounded intervals on a finite domain.</summary>
    [Fact]
    public void GivenDiscreteBounds_WhenIntersected_ThenMembershipIsConjunction()
    {
        long[] domain = [long.MinValue, 0, 1, 2, 3, 4, long.MaxValue];
        Bound<long>?[] bounds = [null, .. domain.SelectMany(x => new Bound<long>?[] { new(x, false), new(x, true) })];
        long[] points = [long.MinValue, long.MinValue + 1, -1, 0, 1, 2, 3, 4, 5, long.MaxValue - 1, long.MaxValue];
        var intervals = (from lower in bounds from upper in bounds select new ScalarInterval<long>(lower, upper)).ToArray();

        foreach (var left in intervals)
        {
            foreach (var right in intervals)
            {
                var intersection = left.Intersect(right);
                foreach (long point in points)
                {
                    Assert.Equal(left.Contains(point) && right.Contains(point), intersection.Contains(point));
                }
            }
        }
    }

    /// <summary>Open bounds cannot wrap around the surrogate id domain.</summary>
    [Fact]
    public void GivenAdjacentOrExtremeBounds_WhenFolded_ThenNoSurrogateIdMatches()
    {
        Assert.Equal(Empty, And(Sid(BinaryOperator.GreaterThan, 5), Sid(BinaryOperator.LessThan, 6)));
        Assert.Equal(Empty, Sid(BinaryOperator.GreaterThan, long.MaxValue));
        Assert.Equal(Empty, Sid(BinaryOperator.LessThan, long.MinValue));
        var point = And(Sid(BinaryOperator.GreaterThanOrEqual, 6), Sid(BinaryOperator.LessThanOrEqual, 6));
        var predicate = Assert.IsType<MatchFilter.ResourcePredicate>(point).Predicate;
        var binary = Assert.IsType<BinaryExpression>(Assert.IsType<SearchParameterExpression>(predicate.Expression).Expression);
        Assert.Equal(BinaryOperator.Equal, binary.BinaryOperator);
        Assert.Equal(6L, binary.Value);
    }

    /// <summary>Repeated probes may match different rows, but a missing parameter has no rows.</summary>
    [Fact]
    public void GivenMultipleValues_WhenNormalized_ThenOnlyAbsenceContradictsPresence()
    {
        var date = new SearchParameterInfo("date", "date", SearchParamType.Date);
        var first = new TableProbe(DateTimeQueryGenerator.Instance, 23, [new(new SearchParameterExpression(date, Expression.GreaterThan(FieldName.DateTimeEnd, null, 5)))]);
        var second = first with { Arms = [new(new SearchParameterExpression(date, Expression.LessThan(FieldName.DateTimeStart, null, 4)))] };
        var exists = Probe(first, false);
        var missing = Probe(first with { Arms = [] }, true);
        var link = new ChainLink(1, [2], [3], false, TraversalAuth.Unrestricted);

        Assert.Equal(Empty, And(exists, missing));
        Assert.IsType<MatchFilter.And>(And(exists, Probe(second, false)));
        Assert.IsType<MatchFilter.And>(And(exists, Probe(second, true)));
        Assert.IsType<MatchFilter.And>(And(Chain(link, exists), Chain(link, missing)));
        Assert.IsType<MatchFilter.Or>(Or(exists, missing));
        Assert.Equal(Empty, Chain(link, Empty));
        Assert.IsType<MatchFilter.Chain>(Chain(link, All));
        Assert.Equal(Empty, And(Empty, exists));
        Assert.Equal(exists, And(All, exists));
        Assert.Equal(All, Or(All, exists));
        Assert.Equal(exists, Or(Empty, exists));
        Assert.Equal(Empty, Or());
        Assert.Equal(All, And());
    }

    /// <summary>Only exact, valid resource ids can be compared ordinally.</summary>
    [Theory]
    [InlineData("_type")]
    [InlineData("_id")]
    public void GivenSingleValuedResourceColumn_WhenConjoined_ThenSetsIntersect(string code)
    {
        var group = Values(code, "Patient", "Person");
        var result = And(group, Values(code, "Patient", "Observation"));

        var scalar = Assert.IsType<MatchFilter.ResourcePredicate>(result).Predicate;
        Assert.Equal("Patient", Assert.IsType<StringExpression>(Assert.IsType<SearchParameterExpression>(scalar.Expression).Expression).Value);
        Assert.Equal(Empty, And(group, Values(code, "patient")));
        Assert.IsType<MatchFilter.And>(And(group, Values(code, "Patient ")));
        Assert.IsType<MatchFilter.And>(And(group, Values(code, new string('a', 65))));
    }

    /// <summary>Each mask determines the SQL visibility predicates.</summary>
    [Theory]
    [InlineData(1, false, false, false)]
    [InlineData(2, true, null, true)]
    [InlineData(3, null, false, true)]
    [InlineData(4, null, true, true)]
    [InlineData(5, false, null, true)]
    [InlineData(6, true, true, true)]
    [InlineData(7, null, null, true)]
    public void GivenValidVersionMask_WhenPlanned_ThenOnlyRequestedVersionsAreVisible(int mask, bool? history, bool? deleted, bool invisible)
    {
        Assert.Equal(new VersionFilter(history, deleted, invisible), VersionFilter.From((ResourceVersionType)mask));
    }

    /// <summary>Rejects an empty or undefined version domain.</summary>
    [Fact]
    public void GivenInvalidMask_WhenPlanned_ThenItIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VersionFilter.From(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => VersionFilter.From((ResourceVersionType)8));
    }

    /// <summary>Checks the continuation boundary in both sort directions.</summary>
    [Theory]
    [InlineData(SortOrder.Ascending)]
    [InlineData(SortOrder.Descending)]
    public void GivenContinuation_WhenPlanningSort_ThenOnlyRemainingPhasesAreReturned(SortOrder direction)
    {
        var order = new OrderSpec.SearchValue(new SearchParameterInfo("date", "date"), direction);
        var missing = new ContinuationToken([null, 3L]);
        var valued = new ContinuationToken(["2025-01-01", 3L]);
        var sentinel = new ContinuationToken([SqlSearchConstants.SortSentinelValueForCt, 0L]);
        var first = direction == SortOrder.Ascending ? SortPhase.Missing : SortPhase.Valued;
        var second = direction == SortOrder.Ascending ? SortPhase.Valued : SortPhase.Missing;

        Assert.Equal([first, second], SortPhasePlanner.Remaining(order, null));
        Assert.Equal([second], SortPhasePlanner.Remaining(order, sentinel));
        Assert.Equal([first, second], SortPhasePlanner.Remaining(order, direction == SortOrder.Ascending ? missing : valued));
        Assert.Equal([second], SortPhasePlanner.Remaining(order, direction == SortOrder.Ascending ? valued : missing));
        Assert.Equal([SortPhase.None], SortPhasePlanner.Remaining(new OrderSpec.TypeThenSurrogate(direction), missing));
        Assert.Equal([SortPhase.None], SortPhasePlanner.Remaining(new OrderSpec.Surrogate(direction), null));
    }

    /// <summary>Traversal must have the required compartment membership.</summary>
    [Fact]
    public void GivenBoundRequest_WhenMembershipIsMissing_ThenTraversalFailsClosed()
    {
        Assert.Throws<UnauthorizedFhirActionException>(() => TraversalAuth.Create("Patient", null, All, ResourceTypeSet.All));
        Assert.Throws<ArgumentNullException>(() => new ChainLink(1, [2], [3], false, null));
        Assert.Equal(TraversalAuth.Unrestricted, TraversalAuth.Create(null, null, All, ResourceTypeSet.All));
    }

    /// <summary>Only a complete index key proves uniqueness for a wider projection.</summary>
    [Fact]
    public void GivenCandidateKeys_WhenCheckingUniqueness_ThenOnlyIndexGuaranteesCount()
    {
        var shape = new RowShape(ColumnSet.Key | ColumnSet.SortValue, [new(ColumnSet.Key, KeyProvenance.Index)], [], StatementId.Page, AuthDomain.Matches);
        var writer = shape with { UniqueKeys = [new(ColumnSet.Key, KeyProvenance.Writer)] };

        Assert.True(shape.IsUniqueOn(ColumnSet.Key | ColumnSet.SortValue));
        Assert.False(shape.IsUniqueOn(ColumnSet.Surrogate));
        Assert.False(shape.IsUniqueOn(ColumnSet.RawResource | ColumnSet.Key));
        Assert.False(writer.IsUniqueOn(ColumnSet.Key));
        Assert.Equal(new ResourceTypeSet([2, 1]), new ResourceTypeSet([1, 2, 2]));
    }

    /// <summary>Changing a value preserves the plan shape, but changing the signature does not.</summary>
    [Fact]
    public void GivenEquivalentPlans_WhenFingerprinting_ThenOnlyShapeAndSignatureMatter()
    {
        var plan = new SqlSearchPlan(
            new SearchScope(new ResourceTypeSet([1]), default, VersionFilter.From(ResourceVersionType.Latest)),
            Values("_id", "foo"),
            new OrderAndPage(new OrderSpec.Surrogate(SortOrder.Ascending), SortPhase.None, null, 20, true),
            IncludePlan.None,
            Projection.KeysOnly);
        SqlParameter[] signature = [new("@p0", SqlDbType.VarChar, 64), new("@p1", SqlDbType.Int, 4)];
        var hash = PlanShapeWriter.Fingerprint(plan, "v1", signature);

        Assert.Equal(64, hash.Length);
        Assert.Equal(hash, PlanShapeWriter.Fingerprint(plan with { Filter = Values("_id", "bar") }, "v1", signature));
        Assert.NotEqual(hash, PlanShapeWriter.Fingerprint(plan with { Filter = Empty }, "v1", signature));
        Assert.NotEqual(hash, PlanShapeWriter.Fingerprint(plan, "v2", signature));
        Assert.NotEqual(hash, PlanShapeWriter.Fingerprint(plan, "v1", [signature[1], signature[0]]));
    }

    /// <summary>Consecutive texts hash with their lengths, so moving a character across their boundary changes the fingerprint.</summary>
    [Fact]
    public void GivenAdjacentTexts_WhenFingerprinting_ThenTheirBoundaryMatters()
    {
        var plan = new SqlSearchPlan(
            new SearchScope(ResourceTypeSet.All, default, VersionFilter.From(ResourceVersionType.Latest)),
            All,
            new OrderAndPage(new OrderSpec.Surrogate(SortOrder.Ascending), SortPhase.None, null, 20, true),
            IncludePlan.None,
            Projection.KeysOnly);

        Assert.NotEqual(
            PlanShapeWriter.Fingerprint(plan with { Filter = Parameter("http://example.org/c", "ab") }, "v1", []),
            PlanShapeWriter.Fingerprint(plan with { Filter = Parameter("http://example.org/ca", "b") }, "v1", []));
    }

    private static MatchFilter Sid(BinaryOperator op, long value) =>
        Resource(new SearchParameterExpression(SqlSearchParameters.ResourceSurrogateIdParameter, new BinaryExpression(op, SqlFieldName.ResourceSurrogateId, null, value)));

    private static MatchFilter Parameter(string url, string code) =>
        Resource(new SearchParameterExpression(
            new SearchParameterInfo(code, code, SearchParamType.Token, new Uri(url)),
            Expression.StringEquals(FieldName.TokenCode, null, "value", false)));

    private static MatchFilter Values(string code, params string[] values) =>
        Resource(new SearchParameterExpression(new SearchParameterInfo(code, code), Expression.In(FieldName.TokenCode, null, values)));
}
