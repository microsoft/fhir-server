// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hl7.Fhir.Model;
using Hl7.Fhir.Rest;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Security;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Integration.Persistence;
using Microsoft.Health.Test.Utilities;
using Xunit;
using SearchEntryMode = Microsoft.Health.Fhir.ValueSets.SearchEntryMode;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Shared.Tests.Integration.Features.Search;

/// <summary>Compares live SQL Server pages with predicates over the original, independently retained FHIR graph.</summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Trait("DataStore", "SqlServer")]
public class SqlSearchDifferentialOracleTests : IClassFixture<SqlSearchDifferentialOracleTests.Storage>, IAsyncLifetime
{
    private readonly Storage _fixture;
    private readonly IFhirRequestContext _original;
    private ResourceWrapperFactory _factory;

    /// <summary>Isolates scope grants and bundle issues to this test.</summary>
    public SqlSearchDifferentialOracleTests(Storage fixture)
    {
        _fixture = fixture;
        _original = fixture.FhirRequestContextAccessor.RequestContext;
        fixture.FhirRequestContextAccessor.RequestContext = new FhirRequestContext(
            "GET",
            "http://localhost/",
            "http://localhost/",
            nameof(SqlSearchDifferentialOracleTests),
            new Dictionary<string, StringValues>(),
            new Dictionary<string, StringValues>());
    }

    /// <inheritdoc/>
    public async ValueTask InitializeAsync() => _factory = await SqlSearchIndexing.CreateAsync(_fixture);

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        _fixture.FhirRequestContextAccessor.RequestContext = _original;
        return ValueTask.CompletedTask;
    }

    /// <summary>Exercises the production parser, index writer, SQL engine, continuation tokens and scope expansion.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenIndexedGraph_WhenSearching_ThenEveryPageMatchesTheReferencePredicates(bool keyJoin)
    {
        ForceShape(keyJoin);
        string prefix = Guid.NewGuid().ToString("N");
        Patient[] patients =
        [
            new() { Id = prefix + "a", Gender = AdministrativeGender.Female, BirthDate = "1980-04-05" },
            new() { Id = prefix + "b", Gender = AdministrativeGender.Male },
            new() { Id = prefix + "c", BirthDate = "1997-05-01" },
        ];
        var observations = new[] { patients[0], patients[1], patients[0], patients[2] }.Select((p, i) => new Observation
        {
            Id = prefix + "o" + i,
            Status = ObservationStatus.Final,
            Code = new CodeableConcept("urn:differential", i == 2 ? "blue" : "red"),
            Subject = new ResourceReference("Patient/" + p.Id),
        }).ToArray();
        Dictionary<string, ResourceWrapper> stored = [];
        foreach (var resource in patients.Cast<Resource>().Concat(observations))
        {
            stored.Add(resource.Id, await StoreAsync(resource));
        }

        Patient Subject(Observation observation) => patients.Single(p => "Patient/" + p.Id == observation.Subject.Reference);
        bool IsRed(Observation observation) => observation.Code.Coding.Any(c => c.Code == "red");
        var first = stored[patients[0].Id].LastModified;
        var before = first.AddDays(-1);
        var after = first.AddDays(1);
        var bounds = new[]
        {
            Tuple.Create("_lastUpdated", "ge" + before.ToString("o", CultureInfo.InvariantCulture)),
            Tuple.Create("_lastUpdated", "lt" + after.ToString("o", CultureInfo.InvariantCulture)),
            Tuple.Create("_lastUpdated", "lt" + after.ToString("o", CultureInfo.InvariantCulture)),
        };
        await CheckAsync(patients, p => stored[p.Id].LastModified >= before && stored[p.Id].LastModified < after, bounds, onlyIds: true);
        await CheckAsync(patients, p => p.Gender != AdministrativeGender.Male, [Tuple.Create("gender:not", "male")]);
        await CheckAsync(patients, p => !p.Gender.HasValue, [Tuple.Create("gender:missing", "true")]);
        await CheckAsync(observations, o => Subject(o).Gender == AdministrativeGender.Female, [Tuple.Create("subject:Patient.gender", "female")]);
        await CheckAsync(observations, o => IsRed(o) && o.Status == ObservationStatus.Final, [Tuple.Create("code", "urn:differential|red"), Tuple.Create("status", "final")]);
        await CheckAsync(observations, o => Subject(o).Gender != AdministrativeGender.Male, [Tuple.Create("subject:Patient.gender:not", "male")]);
        await CheckAsync(patients, p => observations.Any(o => Subject(o) == p && IsRed(o)), [Tuple.Create("_has:Observation:subject:code", "red")]);
        await CheckAsync(patients.OrderByDescending(p => p.BirthDate, StringComparer.Ordinal).ToArray(), _ => true, [Tuple.Create("_sort", "-birthdate")]);

        var forward = await _fixture.SearchService.SearchAsync("Observation", [Ids(observations), Tuple.Create("_include", "Observation:subject")], CancellationToken.None);
        Assert.Equal(observations.Select(o => o.Id), IdsOf(forward, SearchEntryMode.Match));
        Assert.Equal(observations.Select(Subject).Distinct().OrderBy(p => stored[p.Id].ResourceSurrogateId).Select(p => p.Id), IdsOf(forward, SearchEntryMode.Include));
        Tuple<string, string>[] reverse = [Ids(patients), Tuple.Create("_revinclude", "Observation:subject"), Tuple.Create("_includesCount", "1")];
        var page = await _fixture.SearchService.SearchAsync("Patient", reverse, CancellationToken.None);
        Assert.Equal(patients.Select(p => p.Id), IdsOf(page, SearchEntryMode.Match));
        var targets = IdsOf(page, SearchEntryMode.Include).ToList();
        Assert.Single(targets);
        Assert.NotNull(page.IncludesContinuationToken);
        while (page.IncludesContinuationToken != null)
        {
            var cursor = Tuple.Create("includesCt", ContinuationTokenEncoder.Encode(page.IncludesContinuationToken));
            page = await _fixture.SearchService.SearchAsync("Patient", [.. reverse, cursor], CancellationToken.None, isIncludesOperation: true);
            targets.Add(Assert.Single(IdsOf(page, SearchEntryMode.Include)));
            Assert.True(targets.Count <= observations.Length);
        }

        Assert.Equal(observations.Select(o => o.Id), targets);
        var compartment = await _fixture.SearchService.SearchCompartmentAsync("Patient", patients[0].Id, "Observation", [Ids(observations)], CancellationToken.None);
        Assert.Equal(observations.Where(o => Subject(o) == patients[0]).Select(o => o.Id), IdsOf(compartment, SearchEntryMode.Match));
        var access = _fixture.FhirRequestContextAccessor.RequestContext.AccessControlContext;
        access.ApplyFineGrainedAccessControl = true;
        access.ApplyFineGrainedAccessControlWithSearchParameters = true;
        var grant = new SearchParams();
        grant.Add("gender", "female");
        access.AllowedResourceActions.Add(new ScopeRestriction("Patient", DataActions.Read | DataActions.Search, "system", grant));
        await CheckAsync(patients, p => p.Gender == AdministrativeGender.Female, []);
    }

    /// <summary>The marker occupies a physical row but never a page slot, even for an IDs-only history query.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenHardDeleteMarker_WhenPagingVersions_ThenOnlyVisibleVersionsAreCounted(bool keyJoin)
    {
        ForceShape(keyJoin);
        string prefix = Guid.NewGuid().ToString("N");
        var erased = new Observation { Id = prefix + "gone", Status = ObservationStatus.Final, Code = new CodeableConcept("urn:differential", "erased") };
        var kept = new Observation { Id = prefix + "kept", Status = ObservationStatus.Final, Code = new CodeableConcept("urn:differential", "kept") };
        var invisible = await StoreAsync(erased);
        var first = await StoreAsync(kept);
        var deleted = await StoreAsync(kept, deleted: true);
        await using var connection = new SqlConnection(((SqlServerFhirStorageTestsFixture)_fixture.Service).TestConnectionString);
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @type smallint = (SELECT ResourceTypeId FROM dbo.Resource WHERE ResourceId = @id AND ResourceSurrogateId = @sid);
            EXEC dbo.HardDeleteResource @ResourceTypeId = @type, @ResourceId = @id, @KeepCurrentVersion = 0, @IsResourceChangeCaptureEnabled = 1;
            SELECT COUNT(*) FROM dbo.Resource WHERE ResourceTypeId = @type AND ResourceId = @id AND RawResource = 0xF;
            """;
        command.Parameters.Add("@id", SqlDbType.VarChar, 128).Value = erased.Id;
        command.Parameters.Add("@sid", SqlDbType.BigInt).Value = invisible.ResourceSurrogateId;
        Assert.Equal(1, await command.ExecuteScalarAsync());
        var versions = ResourceVersionType.Latest | ResourceVersionType.History | ResourceVersionType.SoftDeleted;
        Tuple<string, string>[] query = [Ids(new[] { erased, kept }), Tuple.Create("_count", "1"), Tuple.Create("_total", "accurate")];
        var page = await _fixture.SearchService.SearchAsync("Observation", query, CancellationToken.None, resourceVersionTypes: versions, onlyIds: true);
        Assert.Equal(2, page.TotalCount);
        var original = Assert.Single(page.Results).Resource;
        Assert.Equal(first.ResourceSurrogateId, original.ResourceSurrogateId);
        Assert.True(original.IsHistory);
        Assert.Null(original.RawResource);
        Assert.NotNull(page.ContinuationToken);
        var cursor = Tuple.Create("ct", ContinuationTokenEncoder.Encode(page.ContinuationToken));
        var last = await _fixture.SearchService.SearchAsync("Observation", [.. query, cursor], CancellationToken.None, resourceVersionTypes: versions, onlyIds: true);
        var tombstone = Assert.Single(last.Results).Resource;
        Assert.Equal(deleted.ResourceSurrogateId, tombstone.ResourceSurrogateId);
        Assert.True(tombstone.IsDeleted);
        Assert.Null(last.ContinuationToken);
    }

    private void ForceShape(bool keyJoin) =>
        ((SqlServerFhirStorageTestsFixture)_fixture.Service).SearchStatementExecutor.ForcedShape = keyJoin ? PhysicalShape.KeyJoin : PhysicalShape.SemiJoin;

    private static Tuple<string, string> Ids(IEnumerable<Resource> resources) => Tuple.Create("_id", string.Join(",", resources.Select(r => r.Id)));

    private static IEnumerable<string> IdsOf(SearchResult result, SearchEntryMode mode) =>
        result.Results.Where(entry => entry.SearchEntryMode == mode).Select(entry => entry.Resource.ResourceId);

    private async Task<ResourceWrapper> StoreAsync(Resource resource, bool deleted = false)
    {
        resource.Meta = new Meta { LastUpdated = DateTimeOffset.UtcNow };
        var wrapper = _factory.Create(resource.ToResourceElement(), deleted, keepMeta: true);
        var result = await _fixture.DataStore.UpsertAsync(new ResourceWrapperOperation(wrapper, true, true, null, false, false, null), CancellationToken.None);
        return result.Wrapper;
    }

    private async Task CheckAsync<T>(T[] graph, Func<T, bool> predicate, Tuple<string, string>[] filters, bool onlyIds = false)
        where T : Resource
    {
        var expected = graph.Where(predicate).Select(resource => resource.Id).ToArray();
        var found = new List<string>();
        string cursor = null;
        do
        {
            List<Tuple<string, string>> query = [Ids(graph), .. filters, Tuple.Create("_count", "1"), Tuple.Create("_total", "accurate")];
            if (cursor != null)
            {
                query.Add(Tuple.Create("ct", ContinuationTokenEncoder.Encode(cursor)));
            }

            var page = await _fixture.SearchService.SearchAsync(graph[0].TypeName, query, CancellationToken.None, onlyIds: onlyIds);
            Assert.Empty(page.UnsupportedSearchParameters);
            Assert.Equal(expected.Length, page.TotalCount);
            Assert.All(page.Results, r => Assert.Equal(onlyIds, r.Resource.RawResource == null));
            found.AddRange(IdsOf(page, SearchEntryMode.Match));
            cursor = page.ContinuationToken;
            Assert.Equal(found.Count < expected.Length, cursor != null);
            Assert.True(cursor == null || page.Results.Any());
        }
        while (cursor != null);

        Assert.Equal(expected, found);
    }

    /// <summary>Creates a SQL Server database scoped to these tests.</summary>
    public sealed class Storage : FhirStorageTestsFixture
    {
        /// <summary>Enables the SQL Server fixture's default include replay configuration.</summary>
        public Storage()
            : base(new SqlServerFhirStorageTestsFixture())
        {
        }
    }
}
