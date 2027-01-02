// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Lowering;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using SortOrder = Microsoft.Health.Fhir.Core.Features.Search.SortOrder;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

/// <summary>Runs searches through the real planner and emitter against rows supplied by the test, without a database.</summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Collection(ModelInfoProviderSerialCollection.Name)]
public class SqlServerSearchServiceOrchestrationTests : IClassFixture<ModelInfoProviderFixture>
{
    private static readonly SearchParameterInfo Type = new("_type", "_type", SearchParamType.Token, SearchParameterNames.ResourceTypeUri);
    private static readonly SearchParameterInfo Id = new("_id", "_id", SearchParamType.Token, SearchParameterNames.IdUri);
    private static readonly SearchParameterInfo LastUpdated = new("_lastUpdated", "_lastUpdated", SearchParamType.Date, SearchParameterNames.LastUpdatedUri);
    private static readonly SearchParameterInfo Code = new("code", "code", SearchParamType.Token, new Uri("http://hl7.org/fhir/SearchParameter/clinical-code"));
    private static readonly SearchParameterInfo Date = new("date", "date", SearchParamType.Date, new Uri("http://hl7.org/fhir/SearchParameter/clinical-date"));
    private static readonly SearchParameterInfo Subject = new("subject", "subject", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"), null, null, ["Patient"]);

    private readonly ISqlServerFhirModel _model = Substitute.For<ISqlServerFhirModel>();
    private readonly IFhirDataStore _store = Substitute.For<IFhirDataStore>();
    private readonly ISqlRetryService _retry = Substitute.For<ISqlRetryService>();
    private readonly IQueryPlanReuseChecker _reuseChecker = Substitute.For<IQueryPlanReuseChecker>();
    private readonly IFhirRequestContext _context = Substitute.For<IFhirRequestContext>();
    private readonly List<OperationOutcomeIssue> _issues = [];
    private readonly Dictionary<string, object> _properties = [];
    private readonly FakeExecutor _executor = new();
    private readonly SqlServerSearchService _service;

    public SqlServerSearchServiceOrchestrationTests(ModelInfoProviderFixture fixture)
    {
        _ = fixture;
        var types = new Dictionary<string, short> { ["Patient"] = 1, ["Observation"] = 2 };
        _model.ResourceTypeIdRange.Returns(((short)1, (short)2));
        _model.GetResourceTypeId(Arg.Any<string>()).Returns(call => types[call.Arg<string>()]);
        _model.GetResourceTypeName(Arg.Any<short>()).Returns(call => types.Single(pair => pair.Value == call.Arg<short>()).Key);
        _model.TryGetResourceTypeId(Arg.Any<string>(), out Arg.Any<short>()).Returns(call =>
        {
            bool found = types.TryGetValue((string)call[0], out var id);
            call[1] = id;
            return found;
        });
        _model.GetSearchParamId(Arg.Any<Uri>()).Returns((short)10);
        _context.BundleIssues.Returns(_issues);
        _context.Properties.Returns(_properties);
        _context.AccessControlContext.Returns(new AccessControlContext());
        var accessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
        accessor.RequestContext.Returns(_context);
        var converter = Substitute.For<ICompressedRawResourceConverter>();
        converter.ReadCompressedRawResource(Arg.Any<Stream>()).Returns("{}");

        var schema = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max) { Current = SchemaVersionConstants.Max };
        var definitions = new Lazy<ISearchParameterDefinitionManager>(() => Substitute.For<ISearchParameterDefinitionManager>());
        var compartments = new SqlCompartmentSearchRewriter(new Lazy<ICompartmentDefinitionManager>(() => Substitute.For<ICompartmentDefinitionManager>()), definitions);
        var smart = new SmartCompartmentSearchRewriter(compartments, definitions, Options.Create(new CoreFeatureConfiguration()));
        var generators = new SearchParamTableExpressionQueryGeneratorFactory(new SearchParameterToSearchValueTypeMap());
        _service = new SqlServerSearchService(
            Substitute.For<ISearchOptionsFactory>(),
            _store,
            _model,
            new SearchPlanner(_model, generators, compartments, smart),
            new SearchSqlEmitter(_model, schema),
            _executor,
            new ResourceIdLookup(_store, _model),
            new SearchStatisticsCollector(_model),
            _retry,
            Options.Create(new SqlServerDataStoreConfiguration { CommandTimeout = TimeSpan.FromSeconds(30) }),
            new FhirSqlServerConfiguration(),
            accessor,
            converter,
            _reuseChecker,
            Options.Create(new CoreFeatureConfiguration()),
            NullLogger<SqlServerSearchService>.Instance);
    }

    /// <summary>A search that cannot match returns without a statement, whatever it was asked to return.</summary>
    [Theory]
    [InlineData(false, TotalType.None)]
    [InlineData(false, TotalType.Accurate)]
    [InlineData(true, TotalType.None)]
    public async Task GivenContradictoryTypes_WhenSearched_ThenNothingIsExecuted(bool countOnly, TotalType total)
    {
        var options = Search(Expression.And(Equal(Type, "Patient"), Equal(Type, "Observation")));
        options.CountOnly = countOnly;
        options.IncludeTotal = total;
        options.ContinuationToken = countOnly ? null : "[1,5]";

        var result = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Empty(result.Results);
        Assert.Null(result.ContinuationToken);
        int? expectedTotal = countOnly || total == TotalType.Accurate ? 0 : null;
        Assert.Equal(expectedTotal, result.TotalCount);
        Assert.Empty(_executor.Statements);
        Assert.Empty(_retry.ReceivedCalls());
    }

    /// <summary>The lookahead row becomes the cursor of the next page and is not returned.</summary>
    [Fact]
    public async Task GivenMoreMatchesThanThePage_WhenSearched_ThenTheTokenPointsAtTheLastReturnedMatch()
    {
        var options = Search(Equal(Code, "a"), pageSize: 2);
        _executor.Rows(Match(1, 10), Match(1, 11), Match(2, 12));

        var first = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Equal(["r10", "r11"], first.Results.Select(entry => entry.Resource.ResourceId));
        Assert.Equal("[1,11]", first.ContinuationToken);
        Assert.Contains(_executor.Statements[0].Parameters, p => Equals(p.Value, 3L));

        options.ContinuationToken = first.ContinuationToken;
        options.IncludeTotal = TotalType.Accurate;
        _executor.Rows(Match(2, 12));
        _executor.Count(3);
        var second = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Equal("r12", Assert.Single(second.Results).Resource.ResourceId);
        Assert.Null(second.ContinuationToken);
        Assert.Equal(3, second.TotalCount);
        Assert.Contains("T1 >", _executor.Statements[1].Text);
        Assert.Contains("COUNT_BIG(*)", _executor.Statements[2].Text);
    }

    /// <summary>A first page that holds every match is its own total.</summary>
    [Fact]
    public async Task GivenSinglePage_WhenTotalRequested_ThenNoCountIsExecuted()
    {
        var options = Search(Equal(Code, "a"));
        options.IncludeTotal = TotalType.Accurate;
        _executor.Rows(Match(1, 10), Match(1, 11));

        var result = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Equal(2, result.TotalCount);
        Assert.Single(_executor.Statements);
    }

    /// <summary>A count beyond the range of the bundle total is rejected.</summary>
    [Fact]
    public async Task GivenCountBeyondInt_WhenCounted_ThenTheSearchIsRejected()
    {
        var options = Search(Equal(Code, "a"));
        options.CountOnly = true;
        _executor.Count(int.MaxValue + 1L);

        await Assert.ThrowsAsync<InvalidSearchOperationException>(() => _service.SearchAsync(options, CancellationToken.None));
        Assert.Equal(OperationOutcomeConstants.IssueType.NotSupported, Assert.Single(_issues).Code);
    }

    /// <summary>Ids are returned without reading or allocating a resource body.</summary>
    [Fact]
    public async Task GivenOnlyIds_WhenSearched_ThenNoResourceBodyIsRead()
    {
        var options = Search(Equal(Code, "a"));
        options.OnlyIds = true;
        _executor.Rows(Match(1, 10));

        var result = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Null(Assert.Single(result.Results).Resource.RawResource);
        Assert.Equal(Projection.KeysOnly, _executor.Statements[0].Result.Projection);
        Assert.Contains("CAST(NULL AS varbinary(max)) AS RawResource", _executor.Statements[0].Text);
    }

    /// <summary>History and deletion are part of the scope of the statement and the shape of its rows.</summary>
    [Fact]
    public async Task GivenHistory_WhenSearched_ThenInvisibleVersionsAreExcludedAndTheFlagIsRead()
    {
        var options = Search(Equal(Type, "Patient"));
        options.ResourceVersionTypes = ResourceVersionType.Latest | ResourceVersionType.History | ResourceVersionType.SoftDeleted;
        options.Sort = [(LastUpdated, SortOrder.Descending)];
        _executor.Rows(Match(1, 11) with { IsHistory = true }, Match(1, 10));

        var result = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Equal([true, false], result.Results.Select(entry => entry.Resource.IsHistory));
        Assert.True(_executor.Statements[0].Result.HasHistory);
        Assert.Contains("r.RawResource <> 0xF", _executor.Statements[0].Text);
        Assert.Contains("ORDER BY k.Sid1 DESC", _executor.Statements[0].Text);
    }

    /// <summary>An ascending sort returns resources without a value first, then continues with valued ones in the same page.</summary>
    [Fact]
    public async Task GivenAscendingSort_WhenTheMissingPhaseEndsEarly_ThenTheValuedPhaseFillsThePage()
    {
        var options = Search(Equal(Type, "Patient"), pageSize: 3);
        options.Sort = [(Date, SortOrder.Ascending)];
        _executor.Rows(Match(1, 10));
        _executor.Rows(Match(1, 20) with { Sort = new DateTime(2020, 1, 1) }, Match(1, 21) with { Sort = new DateTime(2021, 1, 1) }, Match(1, 22) with { Sort = new DateTime(2022, 1, 1) });

        var result = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Equal(["r10", "r20", "r21"], result.Results.Select(entry => entry.Resource.ResourceId));
        Assert.Equal("[\"2021-01-01T00:00:00.0000000\",21]", result.ContinuationToken);
        Assert.Equal(2, _executor.Statements.Count);
        Assert.Contains("NOT EXISTS", _executor.Statements[0].Text);
        Assert.DoesNotContain("Sorted AS", _executor.Statements[0].Text);
        Assert.Contains("Sorted AS", _executor.Statements[1].Text);

        // The token resumes the valued phase. The missing phase is not read again.
        options.ContinuationToken = result.ContinuationToken;
        _executor.Rows(Match(1, 22) with { Sort = new DateTime(2022, 1, 1) });
        var next = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Equal("r22", Assert.Single(next.Results).Resource.ResourceId);
        Assert.Equal(3, _executor.Statements.Count);
        Assert.Contains("SortValue >", _executor.Statements[2].Text);
    }

    /// <summary>When the first phase fills the page exactly, the sentinel token starts the second phase on the next request.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenFirstPhaseFillsThePage_WhenSearched_ThenTheSentinelIsReturnedOnlyIfTheSecondPhaseHasRows(bool secondPhaseHasRows)
    {
        var options = Search(Equal(Type, "Patient"), pageSize: 1);
        options.Sort = [(Date, SortOrder.Descending)];
        _executor.Rows(Match(1, 20) with { Sort = new DateTime(2020, 1, 1) });
        _executor.Rows(secondPhaseHasRows ? new[] { Match(1, 10) } : Array.Empty<Row>());

        var result = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Equal("r20", Assert.Single(result.Results).Resource.ResourceId);
        Assert.Equal(secondPhaseHasRows ? "[\"sentinelSortValue\",0]" : null, result.ContinuationToken);
        Assert.Equal(Projection.KeysOnly, _executor.Statements[1].Result.Projection);

        if (secondPhaseHasRows)
        {
            options.ContinuationToken = result.ContinuationToken;
            _executor.Rows(Match(1, 10));
            var next = await _service.SearchAsync(options, CancellationToken.None);

            Assert.Equal("r10", Assert.Single(next.Results).Resource.ResourceId);
            Assert.Equal(3, _executor.Statements.Count);
            Assert.Contains("NOT EXISTS", _executor.Statements[2].Text);
        }
    }

    /// <summary>A filter on the sort parameter leaves no resource without a value, so only the valued phase runs.</summary>
    [Fact]
    public async Task GivenFilterOnTheSortParameter_WhenSearched_ThenOnlyTheValuedPhaseIsExecuted()
    {
        var filter = Expression.SearchParameter(Date, Expression.GreaterThan(FieldName.DateTimeStart, null, DateTimeOffset.UnixEpoch));
        var options = Search(Expression.And(Equal(Type, "Patient"), filter), pageSize: 3);
        options.Sort = [(Date, SortOrder.Ascending)];
        _executor.Rows(Match(1, 20) with { Sort = new DateTime(2020, 1, 1) });

        var result = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Single(result.Results);
        Assert.Null(result.ContinuationToken);
        Assert.Contains("Sorted AS", Assert.Single(_executor.Statements).Text);
    }

    /// <summary>Without the $includes operation the page keeps the allowed number of included resources and says so.</summary>
    [Fact]
    public async Task GivenTooManyIncludesWithoutIncludesOperation_WhenSearched_ThenTheyAreTruncatedWithAWarning()
    {
        var options = Search(Expression.And(Equal(Type, "Observation"), Include()), includeCount: 1);
        _executor.Rows(Match(2, 10), Included(1, 5), Included(1, 6));

        var result = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Equal(["r10", "r5"], result.Results.Select(entry => entry.Resource.ResourceId));
        Assert.Equal(SearchEntryMode.Include, result.Results.Last().SearchEntryMode);
        Assert.Null(result.IncludesContinuationToken);
        Assert.Equal(Core.Resources.TruncatedIncludeMessage, Assert.Single(_issues).Diagnostics);
    }

    /// <summary>With the $includes operation the page returns the first page of included resources and the token for the rest.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTooManyIncludesWithIncludesOperation_WhenSearched_ThenTheFirstIncludesPageAndItsTokenAreReturned(bool customSort)
    {
        var options = Search(Expression.And(Equal(Type, "Observation"), Include()), pageSize: 2, includeCount: 1);
        options.IncludesOperationSupported = true;
        options.Sort = customSort ? [(Date, SortOrder.Descending)] : [];
        var sort = customSort ? new DateTime(2020, 1, 1) : (DateTime?)null;
        _executor.Rows(Match(2, 10) with { Sort = sort }, Match(2, 11) with { Sort = sort }, Included(1, 5) with { Partial = true }, Included(1, 6) with { Partial = true });
        _executor.Rows(Included(1, 5), Included(1, 6));
        if (customSort)
        {
            _executor.Rows();
        }

        var result = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Equal(["r10", "r11", "r5"], result.Results.Select(entry => entry.Resource.ResourceId));
        Assert.Equal(Core.Resources.TruncatedIncludeMessageForIncludes, Assert.Single(_issues).Diagnostics);
        var token = IncludesContinuationToken.FromString(result.IncludesContinuationToken);
        Assert.Equal((short)1, token.IncludeResourceTypeId);
        Assert.Equal(5L, token.IncludeResourceSurrogateId);
        int? expectedPageSize = customSort ? 2 : null;
        Assert.Equal(expectedPageSize, token.MatchPageSize);
        Assert.Equal(10L, token.MatchResourceSurrogateIdMin);
        Assert.Equal(11L, token.MatchResourceSurrogateIdMax);

        // The client follows the token with $includes and reads from the first resource that did not fit.
        var includes = Search(options.Expression, pageSize: 2, includeCount: 1);
        includes.Sort = options.Sort;
        includes.IncludesContinuationToken = result.IncludesContinuationToken;
        _executor.Rows(Included(1, 6));
        var rest = await _service.SearchAsync(includes, CancellationToken.None);

        Assert.Equal("r6", Assert.Single(rest.Results).Resource.ResourceId);
        Assert.Null(rest.IncludesContinuationToken);
        var statement = _executor.Statements.Last();
        Assert.Contains(statement.Parameters, p => Equals(p.Value, 5L));
        Assert.Equal(customSort, !statement.Parameters.Any(p => Equals(p.Value, 10L)));
    }

    /// <summary>One token filter over one type reads the first page through the stored procedure.</summary>
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, "[1,5]")]
    public async Task GivenSingleTokenFilter_WhenSearched_ThenTheFirstPageUsesTheStoredProcedure(bool storedProcedures, string continuationToken)
    {
        var tokens = Expression.Or(
            Expression.StringEquals(FieldName.TokenCode, null, "a", false),
            Expression.And(Expression.StringEquals(FieldName.TokenSystem, null, "system", false), Expression.StringEquals(FieldName.TokenCode, null, "b", false)));
        var options = Search(Expression.And(Equal(Type, "Patient"), Expression.SearchParameter(Code, tokens)), pageSize: 7);
        options.ContinuationToken = continuationToken;
        _service.StoredProcedureLayerIsEnabled = storedProcedures;
        _executor.Rows(Match(1, 10));

        await _service.SearchAsync(options, CancellationToken.None);

        var statement = Assert.Single(_executor.Statements);
        if (storedProcedures && continuationToken == null)
        {
            Assert.Equal(CommandType.StoredProcedure, statement.CommandType);
            Assert.Equal("dbo.GetResourcesByTokens", statement.Text);
            Assert.Null(statement.ShapeHash);
            Assert.Equal(["@ResourceTypeId", "@SearchParamId", "@Tokens", "@Top"], statement.Parameters.Select(p => p.ParameterName));
            Assert.Equal((short)1, statement.Parameters[0].Value);
            Assert.Equal(8, statement.Parameters[3].Value);
        }
        else
        {
            Assert.Equal(CommandType.Text, statement.CommandType);
            Assert.NotNull(statement.ShapeHash);
        }
    }

    /// <summary>A background job that passes a surrogate id range reads it through the range procedure with the long timeout.</summary>
    [Fact]
    public async Task GivenSurrogateIdRangeHints_WhenSearched_ThenTheRangeProcedureIsUsed()
    {
        var options = Search(Equal(Type, "Patient"));
        options.ResourceVersionTypes = ResourceVersionType.Latest | ResourceVersionType.History;
        options.QueryHints =
        [
            (KnownQueryParameterNames.Type, "Patient"),
            (KnownQueryParameterNames.StartSurrogateId, "100"),
            (KnownQueryParameterNames.EndSurrogateId, "200"),
            (KnownQueryParameterNames.GlobalEndSurrogateId, "300"),
        ];
        _executor.Rows(Match(1, 150) with { IsHistory = true });

        var result = await _service.SearchAsync(options, CancellationToken.None);

        Assert.True(Assert.Single(result.Results).Resource.IsHistory);
        var statement = Assert.Single(_executor.Statements);
        Assert.Equal("dbo.GetResourcesByTypeAndSurrogateIdRange", statement.Text);
        Assert.Equal(CommandType.StoredProcedure, statement.CommandType);
        (string Name, object Value)[] expected = [("@ResourceTypeId", (short)1), ("@StartId", 100L), ("@EndId", 200L), ("@GlobalEndId", 300L), ("@IncludeHistory", true), ("@IncludeDeleted", false)];
        Assert.Equal(expected, statement.Parameters.Select(p => (p.ParameterName, p.Value)));
        Assert.Equal(TimeSpan.FromSeconds(1200), Assert.Single(_executor.Timeouts));
    }

    /// <summary>A read by ids goes to the data store unless the shortcut is switched off.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenIdsOfOneType_WhenSearched_ThenTheDataStoreAnswersWithoutAStatement(bool storedProcedures)
    {
        var options = Search(Expression.And(Equal(Type, "Patient"), Equal(Id, "a")));
        _service.StoredProcedureLayerIsEnabled = storedProcedures;
        _store.GetAsync(Arg.Any<IReadOnlyList<ResourceKey>>(), Arg.Any<CancellationToken>()).Returns(
            new[] { new ResourceWrapper("a", "1", "Patient", null, null, DateTimeOffset.UnixEpoch, false, null, null, null, resourceSurrogateId: 7) });
        _executor.Rows(Match(1, 10));

        var result = await _service.SearchAsync(options, CancellationToken.None);

        Assert.Equal(storedProcedures ? "a" : "r10", Assert.Single(result.Results).Resource.ResourceId);
        Assert.Equal(storedProcedures ? 0 : 1, _executor.Statements.Count);
    }

    /// <summary>The request header decides plan reuse, and the checker can still veto it.</summary>
    [Theory]
    [InlineData("enabled", true, true)]
    [InlineData("enabled", false, false)]
    [InlineData("disabled", true, false)]
    [InlineData("both", true, false)]
    public async Task GivenQueryCacheHeader_WhenSearched_ThenPlanReuseFollowsTheHeaderAndTheChecker(string header, bool reusable, bool expected)
    {
        _properties[KnownQueryParameterNames.QueryCaching] = header;
        _reuseChecker.CanReuseQueryPlan(Arg.Any<SearchOptions>()).Returns(reusable);
        _executor.Rows(Match(1, 10));

        await _service.SearchAsync(Search(Equal(Code, "a")), CancellationToken.None);

        string sql = Assert.Single(_executor.Statements).Text;
        Assert.Equal(expected, sql.Contains("OPTION (OPTIMIZE FOR UNKNOWN)", StringComparison.Ordinal));
        Assert.Equal(expected, !sql.Contains(StatementTag.ParametersHashStart, StringComparison.Ordinal));
    }

    /// <summary>The query shape labels the statement and a continuation token outside the model is rejected before any statement.</summary>
    [Fact]
    public async Task GivenQueryShapeAndForgedToken_WhenSearched_ThenTheStatementIsLabelledAndTheTokenRejected()
    {
        var options = Search(Equal(Code, "a"));
        options.NormalizedQueryShape = "Observation?code";
        _executor.Rows(Match(1, 10));

        await _service.SearchAsync(options, CancellationToken.None);

        Assert.Matches(@"/\* fhir=Observation\?code plan=[0-9A-F]{64} stmt=page \*/", Assert.Single(_executor.Statements).Text);

        options.ContinuationToken = "[3,5]";
        await Assert.ThrowsAsync<BadRequestException>(() => _service.SearchAsync(options, CancellationToken.None));
        Assert.Single(_executor.Statements);
    }

    private static SearchOptions Search(Expression expression, int pageSize = 10, int includeCount = 10) => new()
    {
        Expression = expression,
        MaxItemCount = pageSize,
        IncludeCount = includeCount,
        Sort = [],
        UnsupportedSearchParams = [],
        ResourceVersionTypes = ResourceVersionType.Latest,
    };

    private static Expression Equal(SearchParameterInfo parameter, string value) =>
        Expression.SearchParameter(parameter, Expression.StringEquals(FieldName.TokenCode, null, value, false));

    private static IncludeExpression Include() => new(["Observation"], Subject, "Observation", "Patient", ["Patient"], false, false, false);

    private static Row Match(short type, long id) => new(type, id, true);

    private static Row Included(short type, long id) => new(type, id, false);

    private sealed record Row(short Type, long Id, bool IsMatch, bool Partial = false, DateTime? Sort = null, bool IsHistory = false);

    private sealed class FakeExecutor : ISearchStatementExecutor
    {
        private readonly Queue<object> _results = new();

        public List<SearchStatement> Statements { get; } = [];

        public List<TimeSpan> Timeouts { get; } = [];

        public void Rows(params Row[] rows) => _results.Enqueue(rows);

        public void Count(long count) => _results.Enqueue(count);

        public async Task<T> ExecuteAsync<T>(
            Func<PhysicalShape, SearchStatement> compile,
            Func<DbDataReader, ResultShape, CancellationToken, Task<T>> read,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            Func<SqlException, bool> shouldNotRetry = null)
        {
            var statement = compile(PhysicalShape.SemiJoin);
            Statements.Add(statement);
            Timeouts.Add(timeout);
            using var table = new DataTable();
            object result = _results.Dequeue();
            if (result is long count)
            {
                table.Columns.Add(null, typeof(long));
                table.Rows.Add(count);
            }
            else
            {
                Fill(table, statement.Result, (Row[])result);
            }

            using var reader = table.CreateDataReader();
            return await read(reader, statement.Result, cancellationToken);
        }

        private static void Fill(DataTable table, ResultShape shape, Row[] rows)
        {
            Type[] columns = [typeof(short), typeof(string), typeof(int), typeof(bool), typeof(long), typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(string), typeof(byte[])];
            foreach (var column in columns)
            {
                table.Columns.Add(null, column);
            }

            if (shape.HasSortValue)
            {
                table.Columns.Add(null, typeof(DateTime));
            }

            if (shape.HasHistory)
            {
                table.Columns.Add(null, typeof(bool));
            }

            foreach (var row in rows)
            {
                List<object> values = [row.Type, "r" + row.Id, 1, false, row.Id, "PUT", row.IsMatch, row.Partial, true, "hash", shape.Projection == Projection.KeysOnly ? DBNull.Value : new byte[] { 1 }];
                if (shape.HasSortValue)
                {
                    values.Add(row.Sort ?? (object)DBNull.Value);
                }

                if (shape.HasHistory)
                {
                    values.Add(row.IsHistory);
                }

                table.Rows.Add([.. values]);
            }
        }
    }
}
