// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

internal sealed class CompartmentAuthEmitter(ISqlServerFhirModel model, HashingSqlQueryParameterManager parameters)
{
    internal string Emit(SmartCompartmentMembershipContext membership, string candidate)
    {
        var rootType = model.GetResourceTypeId(membership.CompartmentResourceType);
        var rootId = parameters.AddParameter(VLatest.Resource.ResourceId, membership.CompartmentResourceId, true);
        List<string> alternatives = [$"({candidate}.ResourceTypeId = {rootType} AND {candidate}.ResourceId = {rootId})"];
        if (!membership.SharedResourceTypes.IsDefaultOrEmpty)
        {
            alternatives.Add($"{candidate}.ResourceTypeId IN ({string.Join(", ", membership.SharedResourceTypes.Select(model.GetResourceTypeId))})");
        }

        var reference = $"SELECT 1 FROM dbo.ReferenceSearchParam m WHERE m.ResourceTypeId = {candidate}.ResourceTypeId AND m.ResourceSurrogateId = {candidate}.ResourceSurrogateId";
        var matchesRoot = $"m.ReferenceResourceTypeId = {rootType} AND m.ReferenceResourceId = {rootId} AND m.BaseUri IS NULL";
        if (!membership.MembershipRules.IsDefaultOrEmpty)
        {
            var rules = membership.MembershipRules.Where(rule => !rule.SearchParameterUrls.IsDefaultOrEmpty)
                .Select(rule => $"(m.ResourceTypeId = {model.GetResourceTypeId(rule.ResourceType)} AND m.SearchParamId IN ({string.Join(", ", rule.SearchParameterUrls.Select(SearchParamId))}))")
                .ToArray();
            if (rules.Length != 0)
            {
                alternatives.Add($"EXISTS ({reference} AND {matchesRoot} AND ({string.Join(" OR ", rules)}))");
            }
        }

        if (!membership.ConditionalRules.IsDefaultOrEmpty)
        {
            foreach (var rule in membership.ConditionalRules)
            {
                if (rule.Visibility is not (SmartCompartmentConditionalVisibility.HasNoReference or SmartCompartmentConditionalVisibility.ReferencesCompartmentRoot))
                {
                    continue;
                }

                var id = SearchParamId(new Uri(rule.ReferenceSearchParameterUrl));
                var probe = $"{reference} AND m.SearchParamId = {id}";
                var condition = rule.Visibility == SmartCompartmentConditionalVisibility.HasNoReference
                    ? $"NOT EXISTS ({probe})"
                    : $"EXISTS ({probe} AND {matchesRoot})";
                alternatives.Add($"({candidate}.ResourceTypeId = {model.GetResourceTypeId(rule.ResourceType)} AND {condition})");
            }
        }

        return "(" + string.Join(" OR ", alternatives) + ")";
    }

    private object SearchParamId(Uri url) =>
        parameters.AddParameter(VLatest.SearchParam.SearchParamId, model.GetSearchParamId(url), true);
}
