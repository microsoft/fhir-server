// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

internal sealed class ResourceIdLookup(IFhirDataStore store, ISqlServerFhirModel model)
{
    internal async Task<SearchResult> TryExecuteAsync(SqlSearchPlan plan, SearchOptions options, CancellationToken cancellationToken)
    {
        if (plan.Scope.Types.Ids.Count != 1 ||
            plan.Scope.Versions != VersionFilter.From(ResourceVersionType.Latest) ||
            plan.Scope.SurrogateIds != default ||
            plan.Projection != Projection.KeysAndResource ||
            options.IncludeTotal != TotalType.None ||
            options.IsIncludesOperation ||
            plan.Includes.Mode != IncludeMode.None ||
            plan.Page.Cursor != null ||
            plan.Page.Order is not (OrderSpec.Surrogate or OrderSpec.TypeThenSurrogate) ||
            plan.Filter is not MatchFilter.ResourcePredicate { Predicate: { Negated: false, Expression: SearchParameterExpression scalar } } ||
            scalar.Parameter.Code != SearchParameterNames.Id ||
            !MatchFilterFactory.TryValues(scalar, out var ids) ||
            ids.Length > plan.Page.PageSize)
        {
            return null;
        }

        var type = model.GetResourceTypeName(plan.Scope.Types.Ids[0]);
        var keys = ids.Select(id => new ResourceKey(type, id, null)).ToArray();
        var resources = await store.GetAsync(keys, cancellationToken);
        var visible = resources.Where(resource => !resource.IsDeleted);
        var ordered = plan.Page.Order.Direction == SortOrder.Ascending
            ? visible.OrderBy(resource => resource.ResourceSurrogateId)
            : visible.OrderByDescending(resource => resource.ResourceSurrogateId);
        return new SearchResult(ordered.Select(resource => new SearchResultEntry(resource)).ToArray(), null, options.Sort, options.UnsupportedSearchParams);
    }
}
