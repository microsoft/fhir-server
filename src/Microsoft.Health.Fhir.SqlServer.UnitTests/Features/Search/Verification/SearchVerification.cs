// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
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
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Schema;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification;

internal sealed class SearchVerification
{
    internal SearchVerification(int seed = 17)
    {
        Records = FhirFixture.Generate(seed);
        Oracle = new(Records);
        Executor = new(Records);
        var model = Substitute.For<ISqlServerFhirModel>();
        model.ResourceTypeIdRange.Returns(((short)1, (short)4));
        model.GetResourceTypeId(Arg.Any<string>()).Returns(call => FhirFixture.TypeId(call.Arg<string>()));
        model.GetResourceTypeName(Arg.Any<short>()).Returns(call => FhirFixture.Types[call.Arg<short>() - 1]);
        model.TryGetResourceTypeId(Arg.Any<string>(), out Arg.Any<short>()).Returns(call =>
        {
            short id = FhirFixture.TypeId((string)call[0]);
            call[1] = id;
            return id != 0;
        });
        model.GetSearchParamId(Arg.Any<Uri>()).Returns(call => SearchFields.Id(call.Arg<Uri>()));
        model.GetCompartmentTypeId("Patient").Returns((byte)1);
        var schema = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max) { Current = SchemaVersionConstants.Max };
        var definitions = new Lazy<ISearchParameterDefinitionManager>(() => Substitute.For<ISearchParameterDefinitionManager>());
        definitions.Value.GetSearchParameter("Resource", "_type").Returns(SearchFields.ResourceType);
        definitions.Value.GetSearchParameter("Patient", "_id").Returns(new SearchParameterInfo("_id", "_id", SearchParamType.Token, SearchParameterNames.IdUri));
        definitions.Value.TryGetSearchParameter("Observation", "subject", out Arg.Any<SearchParameterInfo>()).Returns(call =>
        {
            call[2] = SearchFields.Subject;
            return true;
        });
        var membership = new Lazy<ICompartmentDefinitionManager>(() => Substitute.For<ICompartmentDefinitionManager>());
        membership.Value.TryGetResourceTypes(CompartmentType.Patient, out Arg.Any<HashSet<string>>()).Returns(call =>
        {
            call[1] = new HashSet<string> { "Observation" };
            return true;
        });
        membership.Value.TryGetSearchParams("Observation", CompartmentType.Patient, out Arg.Any<HashSet<string>>()).Returns(call =>
        {
            call[2] = new HashSet<string> { "subject" };
            return true;
        });
        var compartments = new SqlCompartmentSearchRewriter(membership, definitions);
        var features = Options.Create(new CoreFeatureConfiguration());
        var smart = new SmartCompartmentSearchRewriter(compartments, definitions, features);
        Planner = new(model, new SearchParamTableExpressionQueryGeneratorFactory(new SearchParameterToSearchValueTypeMap()), compartments, smart);
        Emitter = new(model, schema);
        var context = Substitute.For<IFhirRequestContext>();
        context.BundleIssues.Returns(Issues);
        context.Properties.Returns(new Dictionary<string, object>());
        context.AccessControlContext.Returns(Access);
        var accessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
        accessor.RequestContext.Returns(context);
        var converter = Substitute.For<ICompressedRawResourceConverter>();
        converter.ReadCompressedRawResource(Arg.Any<Stream>()).Returns("{}");
        var store = Substitute.For<IFhirDataStore>();
        Service = new SqlServerSearchService(
            Substitute.For<ISearchOptionsFactory>(),
            store,
            model,
            Planner,
            Emitter,
            Executor,
            new ResourceIdLookup(store, model),
            new SearchStatisticsCollector(model),
            Substitute.For<ISqlRetryService>(),
            Options.Create(new SqlServerDataStoreConfiguration { CommandTimeout = TimeSpan.FromSeconds(30) }),
            new FhirSqlServerConfiguration(),
            accessor,
            converter,
            Substitute.For<IQueryPlanReuseChecker>(),
            features,
            NullLogger<SqlServerSearchService>.Instance)
        {
            StoredProcedureLayerIsEnabled = false,
        };
    }

    internal List<FhirFixture> Records { get; }

    internal FhirSearchReferenceOracle Oracle { get; }

    internal SearchPlanner Planner { get; }

    internal SearchSqlEmitter Emitter { get; }

    internal SqlServerSearchService Service { get; }

    internal AstSearchStatementExecutor Executor { get; }

    internal AccessControlContext Access { get; } = new();

    internal List<OperationOutcomeIssue> Issues { get; } = [];

    internal SqlSearchPlan Plan(SearchOptions options, SortPhase? phase = null, PageCursor cursor = null)
    {
        var (field, direction) = options.Sort.FirstOrDefault();
        OrderSpec order = field?.Code switch
        {
            null or "_type" => new OrderSpec.TypeThenSurrogate(field == null ? SortOrder.Ascending : direction),
            "_lastUpdated" => new OrderSpec.Surrogate(direction),
            _ => new OrderSpec.SearchValue(field, direction),
        };
        var page = new OrderAndPage(order, phase ?? SortPhasePlanner.Remaining(order, null)[0], cursor, options.MaxItemCount, true);
        var projection = options.CountOnly ? Projection.Count : options.OnlyIds ? Projection.KeysOnly : Projection.KeysAndResource;
        var mode = options.CountOnly ? IncludeMode.None : IncludeMode.Inline;
        return Planner.Plan(new(options.ResourceVersionTypes, page, projection, mode, options.IncludeCount, Access.CompartmentResourceType), options.Expression);
    }

    internal async Task<long[]> VerifyAsync(SearchOptions request, PhysicalShape shape, Func<SearchOptions, Task<SearchResult>> search = null)
    {
        search ??= options => Service.SearchAsync(options, CancellationToken.None);
        var options = request.Clone();
        Executor.Shape = shape;
        var matches = Oracle.Matches(options);
        var ids = new List<long>();
        var plan = Plan(options);
        int start = Executor.Statements.Count;
        do
        {
            var result = await search(options);

            var page = matches.Skip(ids.Count).Take(options.MaxItemCount).ToArray();
            var actual = result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Match).ToArray();
            Assert.Equal(page.Select(r => (r.Type, r.Id, r.Sid)), actual.Select(e => (e.Resource.ResourceTypeName, e.Resource.ResourceId, e.Resource.ResourceSurrogateId)));
            Assert.All(result.Results, entry => Assert.Equal(options.OnlyIds, entry.Resource.RawResource == null));
            if (options.IncludeTotal == TotalType.Accurate)
            {
                Assert.Equal(matches.Length, result.TotalCount);
            }

            options.IncludeTotal = TotalType.None;
            ids.AddRange(actual.Select(e => e.Resource.ResourceSurrogateId));
            Assert.Equal(ids.Count < matches.Length, result.ContinuationToken != null);
            Assert.True(actual.Length > 0 || result.ContinuationToken == null);
            await CheckIncludesAsync(options, page, result, search);
            options.ContinuationToken = result.ContinuationToken;
        }
        while (options.ContinuationToken != null);

        Assert.Distinct(ids);
        Assert.Equal(matches.Select(r => r.Sid), ids);
        options.CountOnly = true;
        var count = await search(options);
        Assert.Equal(matches.Length, count.TotalCount);
        if (plan.Filter is MatchFilter.Empty && plan.Page.Phase == SortPhase.None)
        {
            Assert.Equal(start, Executor.Statements.Count);
        }

        return ids.ToArray();
    }

    private async Task CheckIncludesAsync(SearchOptions options, FhirFixture[] page, SearchResult result, Func<SearchOptions, Task<SearchResult>> search)
    {
        var expected = Oracle.PageIncludes(options, page).Select(r => r.Sid).ToArray();
        var included = result.Results.Where(e => e.SearchEntryMode == SearchEntryMode.Include).Select(e => e.Resource.ResourceSurrogateId).ToList();
        if (!options.ContainsIterativeInclude || !options.IncludesOperationSupported)
        {
            Assert.True(included.Count <= options.IncludeCount);
        }

        var replay = options.Clone();
        replay.IncludesContinuationToken = result.IncludesContinuationToken;
        if (replay.IsIncludesOperation)
        {
            replay.CountOnly = true;
            var count = await search(replay);
            Assert.Equal(Oracle.Includes(options, Oracle.Matches(options)).Length, count.TotalCount);
            replay.CountOnly = false;
        }

        while (replay.IsIncludesOperation)
        {
            var next = await search(replay);
            Assert.InRange(next.Results.Count(), 1, options.IncludeCount);
            Assert.All(next.Results, entry => Assert.Equal(SearchEntryMode.Include, entry.SearchEntryMode));
            included.AddRange(next.Results.Select(e => e.Resource.ResourceSurrogateId));
            Assert.True(included.Count <= expected.Length);
            replay.IncludesContinuationToken = next.IncludesContinuationToken;
        }

        if (!expected.SequenceEqual(included))
        {
            throw new IncludeMismatchException(expected, included);
        }
    }

    internal sealed class IncludeMismatchException(IEnumerable<long> expected, IEnumerable<long> actual)
        : Xunit.Sdk.XunitException($"Expected includes [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].");
}
