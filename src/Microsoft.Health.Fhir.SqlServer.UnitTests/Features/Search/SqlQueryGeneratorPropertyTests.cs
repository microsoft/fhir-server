// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using CsCheck;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using SortOrder = Microsoft.Health.Fhir.Core.Features.Search.SortOrder;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

/// <summary>Checks SQL structure across combinations of FHIR search features.</summary>
[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
[Collection(ModelInfoProviderSerialCollection.Name)]
public class SqlQueryGeneratorPropertyTests : IClassFixture<ModelInfoProviderFixture>
{
    private static readonly string[] Types = ["Patient", "Observation", "Encounter", "DiagnosticReport", .. SmartCompartmentSearchRewriter.UniversalResourceTypes];
    private static readonly SearchParameterInfo Type = SearchParameterInfo.ResourceTypeSearchParameter;
    private static readonly SearchParameterInfo Updated = new(SearchParameterNames.LastUpdated, SearchParameterNames.LastUpdated);
    private static readonly SearchParameterInfo Tag = Parameter("_tag", SearchParamType.Token, "Resource");
    private static readonly SearchParameterInfo Security = Parameter("_security", SearchParamType.Token, "Resource");
    private static readonly SearchParameterInfo Identifier = Parameter("identifier", SearchParamType.Token, "Patient");
    private static readonly SearchParameterInfo Gender = Parameter("gender", SearchParamType.Token, "Patient");
    private static readonly SearchParameterInfo Name = Parameter("name", SearchParamType.String, "Patient");
    private static readonly SearchParameterInfo Date = Parameter("date", SearchParamType.Date, "Observation");
    private static readonly SearchParameterInfo Subject = Parameter("subject", SearchParamType.Reference, "Observation", "Patient");
    private static readonly SearchParameterInfo Patient = Parameter("patient", SearchParamType.Reference, "Observation", "Patient");
    private static readonly SearchParameterInfo Practitioner = Parameter("general-practitioner", SearchParamType.Reference, "Patient", "Practitioner");
    private static readonly DateTimeOffset Start = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly SearchParamTableExpressionQueryGeneratorFactory Factory = new(new SearchParameterToSearchValueTypeMap());
    private static readonly SchemaInformation Schema = new(SchemaVersionConstants.Min, SchemaVersionConstants.Max) { Current = SchemaVersionConstants.Max };

    private readonly ISqlServerFhirModel _model = Substitute.For<ISqlServerFhirModel>();
    private readonly PartitionEliminationRewriter _partition;
    private readonly SqlCompartmentSearchRewriter _compartment;
    private readonly SmartCompartmentSearchRewriter _smart;

    /// <summary>Sets up stable resource and parameter IDs for the SQL rewriters.</summary>
    public SqlQueryGeneratorPropertyTests()
    {
        var parameters = new[] { Tag, Identifier, Gender, Name, Date, Subject, Patient, Security, Practitioner }
            .Select((p, i) => (p.Url, Id: (short)(i + 1))).ToDictionary(p => p.Url, p => p.Id);
        _model.GetSearchParamId(Arg.Any<Uri>()).Returns(c => parameters[c.Arg<Uri>()]);
        _model.ResourceTypeIdRange.Returns(((short)1, (short)Types.Length));
        _model.GetResourceTypeName(Arg.Any<short>()).Returns(c => Types[c.Arg<short>() - 1]);
        _model.GetResourceTypeId(Arg.Any<string>()).Returns(c => TypeId(c.Arg<string>()));
        _model.TryGetResourceTypeId(Arg.Any<string>(), out Arg.Any<short>()).Returns(c =>
        {
            c[1] = TypeId(c.Arg<string>());
            return true;
        });
        var definitions = Substitute.For<ISearchParameterDefinitionManager>();
        definitions.GetSearchParameter("Resource", SearchParameterNames.ResourceType).Returns(Type);
        definitions.GetSearchParameter("Patient", SearchParameterNames.Id).Returns(new SearchParameterInfo(SearchParameterNames.Id, SearchParameterNames.Id));
        _partition = new PartitionEliminationRewriter(_model, Schema, () => definitions);
        var compartments = Substitute.For<ICompartmentDefinitionManager>();
        compartments.TryGetResourceTypes(CompartmentType.Patient, out Arg.Any<HashSet<string>>()).Returns(c =>
        {
            c[1] = new HashSet<string> { "Observation" };
            return true;
        });
        compartments.TryGetSearchParams("Observation", CompartmentType.Patient, out Arg.Any<HashSet<string>>()).Returns(c =>
        {
            c[2] = new HashSet<string> { "subject" };
            return true;
        });
        definitions.TryGetSearchParameter("Observation", "subject", out Arg.Any<SearchParameterInfo>()).Returns(c =>
        {
            c[2] = Subject;
            return true;
        });
        var resolver = new Lazy<ISearchParameterDefinitionManager>(() => definitions);
        _compartment = new SqlCompartmentSearchRewriter(new Lazy<ICompartmentDefinitionManager>(() => compartments), resolver);
        _smart = new SmartCompartmentSearchRewriter(_compartment, resolver, Options.Create(new CoreFeatureConfiguration()));
    }

    private enum Filter
    {
        Tag,
        Missing,
        NotReferenced,
        Union,
        Identifier,
        Name,
        DateRange,
        Reference,
    }

    private enum Chain
    {
        None,
        Forward,
        Nested,
        Reverse,
        Siblings,
        Deduplicated,
    }

    private enum Mode
    {
        Search,
        Count,
        Forward,
        Reverse,
        Wildcard,
        Iterate,
        Multiple,
        IncludesCount,
        Replay,
    }

    private enum Scope
    {
        None,
        Compartment,
        Single,
        Multiple,
    }

    private enum SortBy
    {
        Default,
        LastUpdated,
        Name,
        Date,
    }

    /// <summary>Checks each generated batch, including its parameter bindings and hash boundaries.</summary>
    [Fact]
    public void GivenValidSearchCombinations_WhenSqlGenerated_ThenBatchIsStructurallyValid()
    {
        var searches = Gen.OneOf("Patient", "Observation", "Encounter", "DiagnosticReport", "Multi", "All")
            .SelectMany(Searches)
            .Where(search => !HasKnownReplayDefect(search));
        new SeededSearches(searches).Sample(Validate, iter: 500, threads: 1, print: s => $"{s} [{string.Join(", ", s.Filters)}]");
    }

    /// <summary>Pins a pre-existing reference to a CTE from the preceding statement.</summary>
    [Fact]
    public void GivenRegularUnionBeforeSortedSmartInclude_WhenScopeReplayed_ThenPriorStatementCteIsOutOfScope()
    {
        var search = new Search("Patient", [Filter.Union], Chain.None, Mode.Forward, Scope.Single, SortBy.Name, Descending: true);
        using SqlCommand command = new();
        string sql = Generate(search, command);

        var violations = SqlQueryStructuralValidator.FindViolations(sql, command.Parameters.Cast<SqlParameter>().Select(p => p.ParameterName));
        Assert.Equal("SelectStatement: CTE 'cte3' references 'cte2', which is not declared earlier in the same WITH clause", Assert.Single(violations));
    }

    private static bool HasKnownReplayDefect(Search search)
    {
        if (search.Mode is Mode.Search or Mode.Count or Mode.IncludesCount || search.Scope is Scope.None or Scope.Compartment)
        {
            return false;
        }

        // The sibling chains filter on gender and identifier, triggering both OPTION clauses pinned in SqlQueryGeneratorGoldenTests.
        if (search.Chain is Chain.Siblings or Chain.Deduplicated)
        {
            return true;
        }

        // Replaying SortValue either reaches into the previous statement's union or mixes column counts across scopes.
        bool sortsValues = search.Sort is SortBy.Date or SortBy.Name &&
            (search.Descending || search.Page || search.Filters.Contains(search.Sort == SortBy.Name ? Filter.Name : Filter.DateRange));
        return sortsValues && (search.Scope == Scope.Multiple || search.Filters.Contains(Filter.Union));
    }

    private static Gen<Search> Searches(string resource)
    {
        Filter[] common = [Filter.Tag, Filter.Missing, Filter.NotReferenced, Filter.Union];
        Filter[] filters = resource switch
        {
            "Patient" => [.. common, Filter.Identifier, Filter.Name],
            "Observation" => [.. common, Filter.DateRange, Filter.Reference],
            _ => common,
        };
        var chains = resource switch
        {
            "Patient" => Gen.OneOf(Chain.None, Chain.Reverse),
            "Observation" => Gen.OneOf(Chain.None, Chain.Forward, Chain.Nested, Chain.Siblings, Chain.Deduplicated),
            _ => Gen.Const(Chain.None),
        };
        var modes = resource switch
        {
            "Patient" => Gen.OneOf(Mode.Search, Mode.Count, Mode.Forward, Mode.Reverse, Mode.Wildcard, Mode.Multiple),
            "Observation" => Gen.OneOf(Mode.Search, Mode.Count, Mode.Forward, Mode.Wildcard, Mode.Iterate, Mode.Multiple, Mode.IncludesCount, Mode.Replay),
            _ => Gen.OneOf(Mode.Search, Mode.Count),
        };
        var sorts = resource switch
        {
            "Patient" => Gen.OneOf(SortBy.Default, SortBy.LastUpdated, SortBy.Name),
            "Observation" => Gen.OneOf(SortBy.Default, SortBy.LastUpdated, SortBy.Date),
            _ => Gen.OneOf(SortBy.Default, SortBy.LastUpdated),
        };
        return from predicates in Gen.OneOf(filters).ArrayUnique[0, filters.Length]
               from chain in chains
               from mode in modes
               from scope in Gen.Enum<Scope>()
               from sort in sorts
               from desc in Gen.Bool
               from page in Gen.Bool
               from reuse in Gen.Bool
               from isAsync in Gen.Bool
               from retry in Gen.Bool
               from limit in Gen.OneOf(1, 10, 100)
               let count = mode is Mode.Count or Mode.IncludesCount
               let orderBy = count ? SortBy.Default : mode == Mode.Replay ? SortBy.Date : sort
               select new Search(resource, predicates, chain, mode, scope, orderBy, orderBy != SortBy.Default && desc, !count && page, reuse, isAsync, retry, limit);
    }

    private void Validate(Search search)
    {
        using SqlCommand command = new();
        string sql = Generate(search, command);

        Assert.False(string.IsNullOrWhiteSpace(sql));
        int start = sql.IndexOf(SqlQueryGenerator.ParametersHashStart, StringComparison.Ordinal);
        while (start >= 0)
        {
            int end = sql.IndexOf(SqlQueryGenerator.ParametersHashEnd, start, StringComparison.Ordinal);
            Assert.True(start <= end, sql);
            start = sql.IndexOf(SqlQueryGenerator.ParametersHashStart, end, StringComparison.Ordinal);
        }

        SqlQueryStructuralValidator.Validate(sql, command.Parameters, search.Scope == Scope.Compartment);
    }

    private string Generate(Search search, SqlCommand command)
    {
        List<Expression> terms = search.Filters.Select(Predicate).ToList();
        if (search.Resource == "Multi")
        {
            terms.Add(Expression.SearchParameter(Type, Expression.In(FieldName.TokenCode, null, new[] { "Patient", "Observation" })));
        }
        else if (search.Resource != "All")
        {
            terms.Add(Token(Type, search.Resource));
        }

        AddChainsAndIncludes(search, terms);
        if (search.Scope is Scope.Single or Scope.Multiple)
        {
            terms.Add(SmartUnion(search.Scope));
        }
        else if (search.Scope == Scope.Compartment)
        {
            terms.Add(new SmartCompartmentSearchExpression("Patient", "patient-a"));
        }

        var options = CreateOptions(search, terms);
        var expression = terms.Count == 0 ? null : Expression.And(terms);
        var root = (SqlRootExpression)expression
            ?.AcceptVisitor(LastUpdatedToResourceSurrogateIdRewriter.Instance)
            .AcceptVisitor(_compartment)
            .AcceptVisitor(_smart)
            .AcceptVisitor(FlatteningRewriter.Instance)
            .AcceptVisitor(UntypedReferenceRewriter.Instance)
            .AcceptVisitor(new SqlRootExpressionRewriter(Factory))
            .AcceptVisitor(DateTimeTableExpressionCombiner.Instance)
            .AcceptVisitor(_partition)
            .AcceptVisitor(new SortRewriter(Factory), options)
            .AcceptVisitor(SearchParamTableExpressionReorderer.Instance)
            .AcceptVisitor(MissingSearchParamVisitor.Instance)
            .AcceptVisitor(NotExpressionRewriter.Instance)
            .AcceptVisitor(new ChainFlatteningRewriter(Factory))
            .AcceptVisitor(ResourceColumnPredicatePushdownRewriter.Instance)
            .AcceptVisitor(DateTimeBoundedRangeRewriter.Instance)
            .AcceptVisitor(StringOverflowRewriter.Instance)
            .AcceptVisitor(NumericRangeRewriter.Instance)
            .AcceptVisitor(IncludeMatchSeedRewriter.Instance)
            .AcceptVisitor(TopRewriter.Instance, options)
            .AcceptVisitor(options.IsIncludesOperation ? IncludesOperationRewriter.Instance : IncludeRewriter.Instance, null)
            ?? SqlRootExpression.WithResourceTableExpressions();
        if (search.Scope == Scope.Compartment)
        {
            options.IsSmartCompartmentSearch = true;
            root = root.WithSmartCompartmentMembership(SmartCompartmentMembershipContextFactory.Create(expression, _compartment, _smart));
        }

        var builder = new IndentedStringBuilder(new StringBuilder());
        var generator = new SqlQueryGenerator(
            builder,
            new HashingSqlQueryParameterManager(new SqlQueryParameterManager(command.Parameters)),
            _model,
            Schema,
            Factory,
            search.Reuse,
            options.IsAsyncOperation,
            search.Retry ? SqlExceptionFactory.GetSqlException(SqlErrorCodes.QueryProcessorNoQueryPlan, "no plan") : null,
            search.Chain == Chain.Deduplicated,
            NullLogger.Instance);
        generator.VisitSqlRoot(root, options);
        SqlCommandSimplifier.RemoveRedundantParameters(builder, command.Parameters, NullLogger.Instance);
        return generator.CalculateHashThenAddNormalizedQueryShape(builder.ToString(), null, new SqlQueryHashCalculator(), out _);
    }

    private static SqlSearchOptions CreateOptions(Search search, List<Expression> terms)
    {
        var order = search.Descending ? SortOrder.Descending : SortOrder.Ascending;
        bool singleType = search.Resource is not ("All" or "Multi");
        string token = null;
        if (search.Page)
        {
            if (search.Sort is SortBy.Date or SortBy.Name)
            {
                token = new ContinuationToken([search.Sort == SortBy.Name ? "smith" : "2025-01-01T00:00:00.0000000", 5000L]).ToJson();
            }
            else
            {
                bool primary = singleType || search.Sort == SortBy.Default;
                short id = TypeId(singleType ? search.Resource : "Patient");
                token = new ContinuationToken(primary ? [id, 5000L] : [5000L]).ToJson();
                var field = primary ? SqlFieldName.PrimaryKey : SqlFieldName.ResourceSurrogateId;
                object key = primary ? new PrimaryKeyValue(id, 5000L) : 5000L;
                terms.Add(Expression.SearchParameter(
                    primary ? SqlSearchParameters.PrimaryKeyParameter : SqlSearchParameters.ResourceSurrogateIdParameter,
                    search.Descending ? Expression.LessThan(field, null, key) : Expression.GreaterThan(field, null, key)));
            }
        }

        return new SqlSearchOptions(new SearchOptions
        {
            MaxItemCount = search.Limit,
            IncludeCount = 5,
            CountOnly = search.Mode is Mode.Count or Mode.IncludesCount,
            IsAsyncOperation = search.Async,
            ContinuationToken = token,
            IncludesContinuationToken = search.Mode switch
            {
                Mode.IncludesCount => "[2,100,300,null,null,false]",
                Mode.Replay => new IncludesContinuationToken([2, 100, 300, 1, 250, false, null, token, search.Limit]).ToJson(),
                _ => null,
            },
            Sort = search.Sort switch
            {
                SortBy.Name => [(Name, order), (Updated, SortOrder.Ascending)],
                SortBy.Date => [(Date, order), (Updated, SortOrder.Ascending)],
                SortBy.LastUpdated when !singleType => [(Updated, order)],
                _ => [(Type, order), (Updated, order)],
            },
            SearchParameters = [],
            UnsupportedSearchParams = [],
            ResourceVersionTypes = ResourceVersionType.Latest,
        });
    }

    private static Expression Predicate(Filter filter) => filter switch
    {
        Filter.Tag => Token(Tag, "alpha"),
        Filter.Identifier => Token(Identifier, "mrn-1"),
        Filter.Name => Expression.SearchParameter(Name, Expression.StartsWith(FieldName.String, null, "smith", true)),
        Filter.DateRange => Expression.SearchParameter(Date, Expression.And(
            Expression.GreaterThan(FieldName.DateTimeEnd, null, Start),
            Expression.LessThan(FieldName.DateTimeStart, null, Start.AddDays(5)))),
        Filter.Reference => Expression.SearchParameter(Subject, Expression.StringEquals(FieldName.ReferenceResourceId, null, "patient-a", false)),
        Filter.Missing => Expression.MissingSearchParameter(Security, isMissing: true),
        Filter.NotReferenced => new NotReferencedExpression(null, null, wildCard: true),
        Filter.Union => Expression.Union(UnionOperator.All, [Token(Tag, "alpha"), Token(Tag, "beta")]),
        _ => throw new ArgumentOutOfRangeException(nameof(filter)),
    };

    private static void AddChainsAndIncludes(Search search, List<Expression> terms)
    {
        var forward = Expression.Chained(["Observation"], Subject, ["Patient"], false, Token(Gender, "male"));
        switch (search.Chain)
        {
            case Chain.Forward:
                terms.Add(forward);
                break;
            case Chain.Nested:
                var practitioner = Expression.Chained(["Patient"], Practitioner, ["Practitioner"], false, Token(Tag, "alpha"));
                terms.Add(Expression.Chained(["Observation"], Subject, ["Patient"], false, practitioner));
                break;
            case Chain.Reverse:
                terms.Add(Expression.Chained(["Observation"], Subject, ["Patient"], true, Predicate(Filter.DateRange)));
                break;
            case Chain.Siblings:
            case Chain.Deduplicated:
                terms.Add(forward);
                terms.Add(Expression.Chained(["Observation"], Patient, ["Patient"], false, Token(Identifier, "mrn-1")));
                break;
        }

        var reference = search.Resource == "Patient" ? Practitioner : Subject;
        if (search.Mode is Mode.Forward or Mode.Multiple or Mode.Iterate or Mode.IncludesCount or Mode.Replay)
        {
            terms.Add(new IncludeExpression([search.Resource], reference, search.Resource, reference.TargetResourceTypes[0], null, false, false, false));
        }

        if (search.Mode == Mode.Reverse || (search.Mode == Mode.Multiple && search.Resource == "Patient"))
        {
            terms.Add(new IncludeExpression(["Patient"], Patient, "Observation", "Patient", null, false, true, false));
        }

        if (search.Mode == Mode.Wildcard || (search.Mode == Mode.Multiple && search.Resource == "Observation"))
        {
            terms.Add(new IncludeExpression([search.Resource], null, search.Resource, null, reference.TargetResourceTypes, true, false, false));
        }

        if (search.Mode == Mode.Iterate)
        {
            terms.Add(new IncludeExpression(["Patient"], Practitioner, "Patient", "Practitioner", null, false, false, true));
        }
    }

    private static UnionExpression SmartUnion(Scope scope)
    {
        var legs = new[] { "alpha", "beta" }.Take(scope == Scope.Single ? 1 : 2).Select(code =>
        {
            var parameter = Expression.And(Token(Tag, code));
            parameter.IsSmartV2UnionExpressionForScopesSearchParameters = true;
            var leg = Expression.And(parameter);
            leg.IsSmartV2UnionExpressionForScopesSearchParameters = true;
            return (Expression)leg;
        });
        var union = Expression.Union(UnionOperator.All, legs.ToArray());
        union.IsSmartV2UnionExpressionForScopesSearchParameters = true;
        return union;
    }

    private static SearchParameterExpression Token(SearchParameterInfo parameter, string value) =>
        Expression.SearchParameter(parameter, Expression.StringEquals(FieldName.TokenCode, null, value, false));

    private static SearchParameterInfo Parameter(string name, SearchParamType type, string resource, string target = null) =>
        new(name, name, type, new Uri($"http://hl7.org/fhir/SearchParameter/{resource}-{name}"), null, $"{resource}.{name}", target == null ? [] : [target], [resource]);

    private static short TypeId(string resource) => (short)(Array.IndexOf(Types, resource) + 1);

    private sealed record Search(
        string Resource,
        Filter[] Filters,
        Chain Chain,
        Mode Mode,
        Scope Scope,
        SortBy Sort,
        bool Descending,
        bool Page = false,
        bool Reuse = false,
        bool Async = false,
        bool Retry = false,
        int Limit = 10);

    // CsCheck's Sample(seed:) fixes only the first draw. Use one stream for the entire run, including shrinking.
    private sealed class SeededSearches(Gen<Search> searches) : Gen<Search>
    {
        private readonly PCG _random = new(stream: 1, seed: 12345);

        public override Search Generate(PCG pcg, Size min, out Size size) => searches.Generate(_random, min, out size);
    }
}
