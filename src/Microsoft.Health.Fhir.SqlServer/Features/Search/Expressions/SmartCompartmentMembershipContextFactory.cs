// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions
{
    /// <summary>
    /// Creates SQL SMART compartment membership descriptions from Core search expressions.
    /// </summary>
    internal static class SmartCompartmentMembershipContextFactory
    {
        public static SmartCompartmentMembershipContext Create(
            Expression expression,
            SqlCompartmentSearchRewriter compartmentSearchRewriter,
            SmartCompartmentSearchRewriter smartCompartmentSearchRewriter)
        {
            EnsureArg.IsNotNull(compartmentSearchRewriter, nameof(compartmentSearchRewriter));
            EnsureArg.IsNotNull(smartCompartmentSearchRewriter, nameof(smartCompartmentSearchRewriter));

            SmartCompartmentSearchExpression smartCompartment = FindSmartCompartment(expression);
            if (smartCompartment == null)
            {
                return null;
            }

            IReadOnlyDictionary<string, IReadOnlyCollection<SearchParameterInfo>> parametersByResourceType =
                compartmentSearchRewriter.GetMaterializedCompartmentSearchParameters(
                    smartCompartment.CompartmentType,
                    filteredResourceTypes: null);

            ImmutableArray<SmartCompartmentMembershipRule> rules = parametersByResourceType
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new SmartCompartmentMembershipRule(
                    pair.Key,
                    pair.Value
                        .Select(parameter => parameter.Url)
                        .Distinct()
                        .OrderBy(url => url.AbsoluteUri, StringComparer.Ordinal)
                        .ToImmutableArray()))
                .Where(rule => !rule.SearchParameterUrls.IsDefaultOrEmpty)
                .ToImmutableArray();

            // Conditional-visibility rules (for example the SMART Device limits) come from the same single source
            // of truth the compartment union uses (SmartCompartmentSearchRewriter.GetConditionalCompartmentRules),
            // so the union path and this candidate predicate cannot drift. A type governed by a conditional rule is
            // NOT universally shared: it is authorized only by its conditional leg in the SQL generator (own device
            // referencing the compartment root, or unassigned device with no patient reference). A Never rule
            // authorizes nothing, so it is dropped here while still being counted below when subtracting
            // conditionally visible types from the shared types — that combination is what makes the type
            // invisible rather than universally visible.
            IReadOnlyList<SmartCompartmentConditionalRule> conditionalRules =
                smartCompartmentSearchRewriter.GetConditionalCompartmentRules(smartCompartment.CompartmentType);

            ImmutableArray<SmartCompartmentConditionalMembershipRule> conditionalMembershipRules = conditionalRules
                .Where(rule => rule.Visibility != SmartCompartmentConditionalVisibility.Never)
                .Select(rule => new SmartCompartmentConditionalMembershipRule(
                    rule.ResourceType,
                    rule.ReferenceSearchParameter.Url.AbsoluteUri,
                    rule.Visibility))
                .ToImmutableArray();

            // Same single source of truth as the compartment union: universal types minus conditionally
            // visible types (see SmartCompartmentSearchRewriter.GetSharedResourceTypes).
            ImmutableArray<string> sharedResourceTypes =
                SmartCompartmentSearchRewriter.GetSharedResourceTypes(conditionalRules).ToImmutableArray();

            return new SmartCompartmentMembershipContext(
                smartCompartment.CompartmentType,
                smartCompartment.CompartmentId,
                sharedResourceTypes,
                rules,
                conditionalMembershipRules);
        }

        private static SmartCompartmentSearchExpression FindSmartCompartment(Expression expression)
        {
            if (expression is SmartCompartmentSearchExpression smartCompartment)
            {
                return smartCompartment;
            }

            if (expression is IExpressionsContainer container)
            {
                for (int i = 0; i < container.Expressions.Count; i++)
                {
                    SmartCompartmentSearchExpression result = FindSmartCompartment(container.Expressions[i]);
                    if (result != null)
                    {
                        return result;
                    }
                }
            }

            return null;
        }
    }
}
