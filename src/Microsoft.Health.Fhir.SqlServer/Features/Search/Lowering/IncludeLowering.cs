// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Lowering;

internal sealed class IncludeLowering(ISqlServerFhirModel model)
{
    internal IncludePlan Lower(
        SearchCompilationInput input,
        IEnumerable<IncludeExpression> includes,
        SmartCompartmentMembershipContext membership,
        MatchFilter granularScope)
    {
        if (input.IncludeMode == IncludeMode.None)
        {
            return IncludePlan.None;
        }

        var pending = includes.Distinct().OrderBy(x => x.Iterate).ToList();
        var emitted = new Dictionary<IncludeExpression, IncludeEdge>();
        while (pending.Count != 0)
        {
            var next = pending.FirstOrDefault(edge => !edge.Iterate || !pending.Any(other => other != edge && Feeds(other, edge)));
            if (next == null)
            {
                throw new SearchOperationNotSupportedException(Resources.CyclicIncludeIterateNotSupported);
            }

            pending.Remove(next);
            List<ProducerRef> producers = [];
            if (next.Iterate)
            {
                producers.AddRange(emitted.Where(pair => Feeds(pair.Key, next)).Select(pair => new ProducerRef.Edge(pair.Value.Id)));
            }

            // An iterative expression describes the hop, not the primary search. SeedTypes filters PageMatches.
            producers.Add(new ProducerRef.Matches());

            var allowed = next.AllowedResourceTypesByScope;
            var types = allowed == null || allowed.Contains(KnownResourceTypes.All)
                ? ResourceTypeSet.All
                : new ResourceTypeSet(Resolve(allowed));

            var auth = TraversalAuth.Create(input.CompartmentResourceType, membership, granularScope, types);
            emitted.Add(next, new(
                emitted.Count,
                next.Reversed,
                next.WildCard ? null : model.GetSearchParamId(next.ReferenceSearchParameter.Url),
                TypeIds(RequiredTypes(next)),
                TypeIds(ProducedTypes(next)),
                [.. producers],
                auth));
        }

        return emitted.Count == 0 ? IncludePlan.None : new([.. emitted.Values], input.IncludeLimit, input.IncludeCursor, input.IncludeMode);
    }

    private static IReadOnlyCollection<string> RequiredTypes(IncludeExpression include) =>
        include is { Reversed: true, WildCard: true, TargetResourceType: null } ? include.ResourceTypes : include.Requires;

    private static IReadOnlyCollection<string> ProducedTypes(IncludeExpression include)
    {
        if (include is { Reversed: true, WildCard: true } && !IsWildcard(include.SourceResourceType))
        {
            return include.Produces.Contains(include.SourceResourceType) ? [include.SourceResourceType] : [];
        }

        return include.Produces;
    }

    private static bool Feeds(IncludeExpression producer, IncludeExpression consumer)
    {
        var required = RequiredTypes(consumer);
        var produced = ProducedTypes(producer);
        return produced.Intersect(required).Any() || required.Any(IsWildcard) || produced.Any(IsWildcard);
    }

    private static bool IsWildcard(string type) => type is null or "*" or KnownResourceTypes.All or KnownResourceTypes.Resource or KnownResourceTypes.DomainResource;

    private ResourceTypeSet TypeIds(IReadOnlyCollection<string> types) =>
        types.Any(IsWildcard) ? ResourceTypeSet.All : new ResourceTypeSet(Resolve(types));

    private IEnumerable<short> Resolve(IEnumerable<string> types)
    {
        foreach (var type in types)
        {
            if (model.TryGetResourceTypeId(type, out short id))
            {
                yield return id;
            }
        }
    }
}
