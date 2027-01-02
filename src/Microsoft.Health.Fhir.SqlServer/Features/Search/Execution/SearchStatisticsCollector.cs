// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

internal sealed class SearchStatisticsCollector(ISqlServerFhirModel model)
{
    internal IReadOnlyCollection<SearchStatisticKey> Collect(SqlSearchPlan plan)
    {
        var result = new HashSet<SearchStatisticKey>();
        Visit(plan.Filter, plan.Scope.Types.Ids, plan.Scope.SurrogateIds != default, result);
        if (plan.Page is { Phase: SortPhase.Valued, Order: OrderSpec.SearchValue sort } && plan.Projection != Projection.Count)
        {
            SearchParamTableExpressionQueryGenerator generator = sort.Parameter.Type == SearchParamType.Date
                ? DateTimeQueryGenerator.Instance : StringQueryGenerator.Instance;
            AddProbe(new(generator, model.GetSearchParamId(sort.Parameter.Url), []), plan.Scope.Types.Ids, false, result);
        }

        return result;
    }

    private void Visit(MatchFilter filter, EquatableArray<short> types, bool bounded, HashSet<SearchStatisticKey> result)
    {
        switch (filter)
        {
            case MatchFilter.And conjunction:
                foreach (var resource in conjunction.Operands.OfType<MatchFilter.ResourcePredicate>())
                {
                    if (resource.Predicate is { Negated: false, Expression: SearchParameterExpression scalar } &&
                        scalar.Parameter.Code == SearchParameterNames.ResourceType && MatchFilterFactory.TryValues(scalar, out var permitted))
                    {
                        types = [.. Resolve(permitted)];
                    }
                }

                foreach (var child in conjunction.Operands)
                {
                    Visit(child, types, bounded, result);
                }

                break;
            case MatchFilter.Or union:
                foreach (var branch in union.Operands)
                {
                    Visit(branch, types, bounded, result);
                }

                break;
            case MatchFilter.Chain chain:
                Visit(chain.Target, chain.Link.Reversed ? chain.Link.SourceTypes : chain.Link.TargetTypes, false, result);
                break;
            case MatchFilter.TableExists exists:
                AddProbe(exists.Probe, types, false, result);
                break;
            case MatchFilter.TableNotExists absent:
                AddProbe(absent.Probe, types, bounded && absent.Probe.Arms.Count == 0, result);
                break;
        }
    }

    private void AddProbe(TableProbe probe, EquatableArray<short> types, bool includeSurrogate, HashSet<SearchStatisticKey> result)
    {
        var table = probe.Generator.Table.TableName;
        var columns = SqlServerSearchService.GetKeyColumns(table);
        if (types.Count == 0 && probe.Arms.Count != 0 && probe.Arms[0].Expression.Parameter.BaseResourceTypes is { } bases)
        {
            types = [.. Resolve(bases)];
        }

        var targets = table == VLatest.ReferenceSearchParam.TableName
            ? Resolve(probe.Arms.SelectMany(arm => References(arm.Expression))).Select(id => (short?)id).Distinct().DefaultIfEmpty().ToArray()
            : new short?[] { null };
        foreach (var type in types)
        {
            if (includeSurrogate)
            {
                result.Add(new(table, "ResourceSurrogateId", type, probe.SearchParamId, null));
            }

            foreach (var column in columns)
            {
                foreach (var target in targets)
                {
                    result.Add(new(table, column, type, probe.SearchParamId, target));
                }
            }
        }
    }

    private static IEnumerable<string> References(Expression expression) => expression switch
    {
        StringExpression { FieldName: FieldName.ReferenceResourceType } text => [text.Value],
        SearchParameterExpression parameter => References(parameter.Expression),
        MultiaryExpression group => group.Expressions.SelectMany(References),
        _ => [],
    };

    private IEnumerable<short> Resolve(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            if (model.TryGetResourceTypeId(name, out var id))
            {
                yield return id;
            }
        }
    }
}
