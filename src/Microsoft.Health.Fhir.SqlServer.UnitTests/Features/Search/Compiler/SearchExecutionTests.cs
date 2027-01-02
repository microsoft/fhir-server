// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Compiler;

/// <summary>Verifies the result contract without a SQL Server connection.</summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Collection(ModelInfoProviderSerialCollection.Name)]
public class SearchExecutionTests : IClassFixture<ModelInfoProviderFixture>
{
    /// <summary>Initializes the model used by resource keys.</summary>
    public SearchExecutionTests(ModelInfoProviderFixture fixture)
    {
        _ = fixture;
    }

    /// <summary>Keys-only results never materialize the resource bytes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GivenKeysOnly_WhenReading_ThenPayloadIsNeverFetched(bool databaseNull)
    {
        using var reader = Substitute.For<DbDataReader>();
        reader.GetInt16(0).Returns((short)1);
        reader.GetString(1).Returns("abc");
        reader.GetInt32(2).Returns(2);
        reader.GetBoolean(3).Returns(true);
        reader.GetInt64(4).Returns(123L);
        reader.IsDBNull(10).Returns(databaseNull);
        reader.GetBoolean(11).Returns(true);

        var row = SearchRowReader.Read(reader, new(Projection.KeysOnly, false, true));

        Assert.Equal("abc", row.ResourceId);
        Assert.Equal(2, row.Version);
        Assert.Equal(123L, row.ResourceSurrogateId);
        Assert.True(row.IsDeleted);
        Assert.True(row.IsHistory);
        Assert.Null(row.RawResource);
        reader.Received().IsDBNull(10);
        reader.DidNotReceive().GetFieldValue<byte[]>(10);
        reader.DidNotReceive().GetValue(10);
    }

    /// <summary>The optional history flag follows the sort value when both are requested.</summary>
    [Fact]
    public void GivenSortedHistory_WhenReading_ThenBothOptionalColumnsArePreserved()
    {
        using var table = new DataTable();
        object[] values = [(short)1, "abc", 2, false, 123L, "PUT", true, false, true, "hash", new byte[] { 0xF }, DateTime.UnixEpoch, true];
        foreach (var value in values)
        {
            table.Columns.Add(null, value.GetType());
        }

        table.Rows.Add(values);
        using var reader = table.CreateDataReader();
        Assert.True(reader.Read());
        var row = SearchRowReader.Read(reader, new(Projection.KeysAndResource, true, true));

        Assert.True(row.IsHistory);
        Assert.True(row.IsInvisible);
        Assert.Equal("1970-01-01T00:00:00.0000000", row.SortValue);
        Assert.Equal("hash", row.SearchParamHash);
        Assert.True(row.IsMatch);
    }

    /// <summary>The lookup returns a page, preserves order and filters soft deletes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenIdLookup_WhenReading_ThenOnlyVisibleMatchesInKeyOrderAreReturned(bool deleted)
    {
        var plan = IdPlan();
        var model = Substitute.For<ISqlServerFhirModel>();
        model.GetResourceTypeName(1).Returns("Patient");
        var store = Substitute.For<IFhirDataStore>();
        store.GetAsync(Arg.Any<IReadOnlyList<ResourceKey>>(), Arg.Any<CancellationToken>()).Returns(
            new ResourceWrapper[] { Resource("a", 1, deleted), Resource("b", 2, true), Resource("c", 3, deleted) });

        var result = await new ResourceIdLookup(store, model).TryExecuteAsync(plan, new SearchOptions { UnsupportedSearchParams = [] }, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(result.TotalCount);
        Assert.Equal(deleted ? Array.Empty<string>() : ["c", "a"], result.Results.Select(entry => entry.Resource.ResourceId));
    }

    /// <summary>Additional filtering, custom ordering, and pagination cannot take the id shortcut.</summary>
    [Fact]
    public async Task GivenIneligiblePlan_WhenLookingUpIds_ThenDataStoreIsNotCalled()
    {
        var store = Substitute.For<IFhirDataStore>();
        var lookup = new ResourceIdLookup(store, Substitute.For<ISqlServerFhirModel>());
        var plan = IdPlan();
        var options = new SearchOptions { UnsupportedSearchParams = [] };
        SqlSearchPlan[] cases =
        [
            plan with { Projection = Projection.Count },
            plan with { Projection = Projection.KeysOnly },
            plan with { Scope = plan.Scope with { Versions = VersionFilter.From(ResourceVersionType.History) } },
            plan with { Scope = plan.Scope with { Types = ResourceTypeSet.All } },
            plan with { Scope = plan.Scope with { SurrogateIds = new SurrogateIdRange(1, 2) } },
            plan with { Page = plan.Page with { PageSize = 2 } },
            plan with { Page = plan.Page with { Order = new OrderSpec.SearchValue(new SearchParameterInfo("date", "date"), SortOrder.Ascending) } },
            plan with { Includes = IncludePlan.None with { Mode = IncludeMode.Inline } },
        ];
        foreach (var candidate in cases)
        {
            Assert.Null(await lookup.TryExecuteAsync(candidate, options, CancellationToken.None));
        }

        options.IncludeTotal = TotalType.Accurate;
        Assert.Null(await lookup.TryExecuteAsync(plan, options, CancellationToken.None));
        await store.DidNotReceive().GetAsync(Arg.Any<IReadOnlyList<ResourceKey>>(), Arg.Any<CancellationToken>());
    }

    private static SqlSearchPlan IdPlan()
    {
        var id = new SearchParameterInfo("_id", "_id");
        var predicate = Expression.SearchParameter(id, Expression.In(FieldName.TokenCode, null, new[] { "a", "b", "c" }));
        return new(
            new SearchScope(new ResourceTypeSet([1]), default, VersionFilter.From(ResourceVersionType.Latest)),
            MatchFilterFactory.Resource(predicate),
            new OrderAndPage(new OrderSpec.Surrogate(SortOrder.Descending), SortPhase.None, null, 3, true),
            IncludePlan.None,
            Projection.KeysAndResource);
    }

    private static ResourceWrapper Resource(string id, long sid, bool deleted) =>
        new(id, "1", "Patient", null, null, DateTimeOffset.UnixEpoch, deleted, null, null, null, resourceSurrogateId: sid);
}
