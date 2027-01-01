// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators
{
    internal static class SmartCompartmentPredicateSqlWriter
    {
        internal static void Append(
            IndentedStringBuilder scope,
            HashingSqlQueryParameterManager parameters,
            ISqlServerFhirModel model,
            SmartCompartmentMembershipContext membership,
            string candidateTableAlias,
            bool candidateIsResourceTable)
        {
            const string membershipAlias = "smartCompartmentMembership";
            const string rootAlias = "smartCompartmentRoot";

            var candidateResourceTypeId = candidateIsResourceTable
                ? VLatest.Resource.ResourceTypeId
                : VLatest.ReferenceSearchParam.ResourceTypeId;
            var candidateResourceSurrogateId = candidateIsResourceTable
                ? VLatest.Resource.ResourceSurrogateId
                : VLatest.ReferenceSearchParam.ResourceSurrogateId;

            object compartmentResourceTypeId = parameters.AddParameter(
                VLatest.Resource.ResourceTypeId,
                model.GetResourceTypeId(membership.CompartmentResourceType),
                true);
            object compartmentResourceId = parameters.AddParameter(
                VLatest.Resource.ResourceId,
                membership.CompartmentResourceId,
                true);

            scope.Append("(")
                .Append("(")
                .Append(candidateResourceTypeId, candidateTableAlias)
                .Append(" = ")
                .Append(compartmentResourceTypeId)
                .Append(" AND ");

            if (candidateIsResourceTable)
            {
                scope.Append(VLatest.Resource.ResourceId, candidateTableAlias)
                    .Append(" = ")
                    .Append(compartmentResourceId);
            }
            else
            {
                scope.Append("EXISTS (SELECT 1 FROM ")
                    .Append(VLatest.Resource)
                    .Append(' ')
                    .Append(rootAlias)
                    .Append(" WHERE ")
                    .Append(VLatest.Resource.ResourceTypeId, rootAlias)
                    .Append(" = ")
                    .Append(candidateResourceTypeId, candidateTableAlias)
                    .Append(" AND ")
                    .Append(VLatest.Resource.ResourceSurrogateId, rootAlias)
                    .Append(" = ")
                    .Append(candidateResourceSurrogateId, candidateTableAlias)
                    .Append(" AND ")
                    .Append(VLatest.Resource.ResourceId, rootAlias)
                    .Append(" = ")
                    .Append(compartmentResourceId)
                    .Append(")");
            }

            scope.Append(")");

            if (!membership.SharedResourceTypes.IsDefaultOrEmpty)
            {
                scope.Append(" OR ")
                    .Append(candidateResourceTypeId, candidateTableAlias)
                    .Append(" IN (")
                    .Append(string.Join(
                        ", ",
                        membership.SharedResourceTypes.Select(resourceType => parameters.AddParameter(
                            VLatest.Resource.ResourceTypeId,
                            model.GetResourceTypeId(resourceType),
                            true))))
                    .Append(")");
            }

            if (!membership.MembershipRules.IsDefaultOrEmpty)
            {
                scope.Append(" OR EXISTS (SELECT 1 FROM ")
                    .Append(VLatest.ReferenceSearchParam)
                    .Append(' ')
                    .Append(membershipAlias)
                    .Append(" WHERE ")
                    .Append(VLatest.ReferenceSearchParam.ResourceTypeId, membershipAlias)
                    .Append(" = ")
                    .Append(candidateResourceTypeId, candidateTableAlias)
                    .Append(" AND ")
                    .Append(VLatest.ReferenceSearchParam.ResourceSurrogateId, membershipAlias)
                    .Append(" = ")
                    .Append(candidateResourceSurrogateId, candidateTableAlias)
                    .Append(" AND ")
                    .Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, membershipAlias)
                    .Append(" = ")
                    .Append(compartmentResourceTypeId)
                    .Append(" AND ")
                    .Append(VLatest.ReferenceSearchParam.ReferenceResourceId, membershipAlias)
                    .Append(" = ")
                    .Append(compartmentResourceId)
                    .Append(" AND ")
                    .Append(VLatest.ReferenceSearchParam.BaseUri, membershipAlias)
                    .Append(" IS NULL AND (");

                for (int ruleIndex = 0; ruleIndex < membership.MembershipRules.Length; ruleIndex++)
                {
                    SmartCompartmentMembershipRule rule = membership.MembershipRules[ruleIndex];
                    if (ruleIndex > 0)
                    {
                        scope.Append(" OR ");
                    }

                    scope.Append("(")
                        .Append(VLatest.ReferenceSearchParam.ResourceTypeId, membershipAlias)
                        .Append(" = ")
                        .Append(parameters.AddParameter(
                            VLatest.ReferenceSearchParam.ResourceTypeId,
                            model.GetResourceTypeId(rule.ResourceType),
                            true))
                        .Append(" AND ")
                        .Append(VLatest.ReferenceSearchParam.SearchParamId, membershipAlias)
                        .Append(" IN (")
                        .Append(string.Join(
                            ", ",
                            rule.SearchParameterUrls.Select(url => parameters.AddParameter(
                                VLatest.ReferenceSearchParam.SearchParamId,
                                model.GetSearchParamId(url),
                                true))))
                        .Append("))");
                }

                scope.Append("))");
            }

            if (!membership.ConditionalRules.IsDefaultOrEmpty)
            {
                // Conditional-visibility legs (for example the SMART Device limits). Each rule authorizes a candidate
                // of a given resource type that either references the compartment root (own device) or has no
                // reference at all (unassigned device). Candidates that satisfy neither (for example a device
                // assigned to a different patient) are excluded, closing the _include/_revinclude and chained/_has leaks. This loop is
                // generic: the rules are data supplied by SmartCompartmentSearchRewriter.GetConditionalCompartmentRules,
                // so no resource-type-specific logic lives here.
                for (int conditionalIndex = 0; conditionalIndex < membership.ConditionalRules.Length; conditionalIndex++)
                {
                    SmartCompartmentConditionalMembershipRule rule = membership.ConditionalRules[conditionalIndex];

                    // Defense in depth. Only the two visibilities below authorize anything; anything else (today,
                    // a Never rule used to fail closed when the restriction cannot be enforced) must not widen the
                    // predicate. SmartCompartmentMembershipContextFactory already drops those rules, and this guard
                    // keeps a future visibility value from silently falling into the "EXISTS" branch below.
                    if (rule.Visibility != SmartCompartmentConditionalVisibility.HasNoReference &&
                        rule.Visibility != SmartCompartmentConditionalVisibility.ReferencesCompartmentRoot)
                    {
                        continue;
                    }

                    string conditionalAlias = "smartCompartmentConditional" + conditionalIndex.ToString(CultureInfo.InvariantCulture);

                    object ruleResourceTypeId = parameters.AddParameter(
                        VLatest.Resource.ResourceTypeId,
                        model.GetResourceTypeId(rule.ResourceType),
                        true);
                    object ruleSearchParamId = parameters.AddParameter(
                        VLatest.ReferenceSearchParam.SearchParamId,
                        model.GetSearchParamId(new Uri(rule.ReferenceSearchParameterUrl)),
                        true);

                    scope.Append(" OR (")
                        .Append(candidateResourceTypeId, candidateTableAlias)
                        .Append(" = ")
                        .Append(ruleResourceTypeId)
                        .Append(" AND ");

                    scope.Append(rule.Visibility == SmartCompartmentConditionalVisibility.HasNoReference ? "NOT EXISTS" : "EXISTS")
                        .Append(" (SELECT 1 FROM ")
                        .Append(VLatest.ReferenceSearchParam)
                        .Append(' ')
                        .Append(conditionalAlias)
                        .Append(" WHERE ")
                        .Append(VLatest.ReferenceSearchParam.ResourceTypeId, conditionalAlias)
                        .Append(" = ")
                        .Append(candidateResourceTypeId, candidateTableAlias)
                        .Append(" AND ")
                        .Append(VLatest.ReferenceSearchParam.ResourceSurrogateId, conditionalAlias)
                        .Append(" = ")
                        .Append(candidateResourceSurrogateId, candidateTableAlias)
                        .Append(" AND ")
                        .Append(VLatest.ReferenceSearchParam.SearchParamId, conditionalAlias)
                        .Append(" = ")
                        .Append(ruleSearchParamId);

                    if (rule.Visibility == SmartCompartmentConditionalVisibility.ReferencesCompartmentRoot)
                    {
                        scope.Append(" AND ")
                            .Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, conditionalAlias)
                            .Append(" = ")
                            .Append(compartmentResourceTypeId)
                            .Append(" AND ")
                            .Append(VLatest.ReferenceSearchParam.ReferenceResourceId, conditionalAlias)
                            .Append(" = ")
                            .Append(compartmentResourceId)
                            .Append(" AND ")
                            .Append(VLatest.ReferenceSearchParam.BaseUri, conditionalAlias)
                            .Append(" IS NULL");
                    }

                    scope.Append("))");
                }
            }

            scope.Append(")");
        }
    }
}
