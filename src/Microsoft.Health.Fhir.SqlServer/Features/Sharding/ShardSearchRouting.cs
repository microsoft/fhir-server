// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Finds the conditions of a search expression that limit the shards a search must query (ADR 2611 section 3).
    /// </summary>
    /// <remarks>
    /// A conjunct is routable when every resource it can match lives on a shard the conjunct names:
    /// <list type="bullet">
    /// <item><c>_id</c> with known resource types names the home shards of those resources.</item>
    /// <item>A Patient compartment search, or a reference parameter covered by compartment pointers such as <c>subject=Patient/X</c>
    /// or a placement rule's parameter such as <c>Device?patient=Patient/X</c>, names the shard of patient X and the shards its
    /// compartment pointers name.</item>
    /// <item>An <c>Or</c> of routable conditions names the union of their shards.</item>
    /// </list>
    /// The search must query the intersection of the shards of its routable conjuncts, or every shard when there are none.
    /// </remarks>
    internal sealed class ShardSearchRouting
    {
        /// <summary>
        /// The largest number of patients a reference condition can name and still route the search.
        /// </summary>
        internal const int MaxRoutedPatients = 100;

        private readonly ResourcePlacementPolicy _placement;
        private readonly PrimaryPatientResolver _primaryPatientResolver;

        public ShardSearchRouting(ResourcePlacementPolicy placement, PrimaryPatientResolver primaryPatientResolver)
        {
            _placement = EnsureArg.IsNotNull(placement, nameof(placement));
            _primaryPatientResolver = EnsureArg.IsNotNull(primaryPatientResolver, nameof(primaryPatientResolver));
        }

        /// <summary>
        /// Analyzes a search expression.
        /// </summary>
        /// <param name="expression">The expression, or <c>null</c> for a search without conditions.</param>
        /// <param name="allResourceTypes">Every resource type, used when the search doesn't restrict the types.</param>
        /// <returns>The analysis.</returns>
        public ShardSearchAnalysis Analyze(Expression expression, IReadOnlyCollection<string> allResourceTypes)
        {
            EnsureArg.IsNotNull(allResourceTypes, nameof(allResourceTypes));

            var conjuncts = new List<Expression>();
            Flatten(expression, conjuncts);

            HashSet<string> types = null;
            var typeConjuncts = new List<Expression>();
            var otherConjuncts = new List<Expression>();
            bool hasIncludes = false;
            foreach (Expression conjunct in conjuncts)
            {
                if (TryGetTypes(conjunct, out HashSet<string> conjunctTypes))
                {
                    typeConjuncts.Add(conjunct);
                    if (types == null)
                    {
                        types = conjunctTypes;
                    }
                    else
                    {
                        types.IntersectWith(conjunctTypes);
                    }
                }
                else
                {
                    otherConjuncts.Add(conjunct);
                    hasIncludes |= conjunct is IncludeExpression;
                }
            }

            var routable = new List<IReadOnlyList<ShardRouteAtom>>();
            foreach (Expression conjunct in otherConjuncts)
            {
                var atoms = new List<ShardRouteAtom>();
                if (TryGetAtoms(conjunct, types, (IReadOnlyCollection<string>)types ?? allResourceTypes, atoms))
                {
                    routable.Add(atoms.Distinct().ToList());
                }
            }

            return new ShardSearchAnalysis(types, typeConjuncts, otherConjuncts, routable, hasIncludes);
        }

        private static void Flatten(Expression expression, List<Expression> conjuncts)
        {
            if (expression == null)
            {
                return;
            }

            if (expression is MultiaryExpression { MultiaryOperation: MultiaryOperator.And } and)
            {
                foreach (Expression child in and.Expressions)
                {
                    Flatten(child, conjuncts);
                }
            }
            else
            {
                conjuncts.Add(expression);
            }
        }

        /// <summary>
        /// Gets the resource types of a <c>_type</c> condition.
        /// </summary>
        internal static bool TryGetTypes(Expression conjunct, out HashSet<string> types)
        {
            types = null;
            if (conjunct is not SearchParameterExpression { Parameter.Code: SearchParameterNames.ResourceType } parameter)
            {
                return false;
            }

            var values = new HashSet<string>(StringComparer.Ordinal);
            if (!TryGetTokenCodes(parameter.Expression, values))
            {
                return false;
            }

            types = values;
            return true;
        }

        private static bool TryGetTokenCodes(Expression expression, HashSet<string> values)
        {
            switch (expression)
            {
                case StringExpression { StringOperator: StringOperator.Equals, FieldName: FieldName.TokenCode, ComponentIndex: null } equals:
                    values.Add(equals.Value);
                    return true;
                case InExpression<string> { FieldName: FieldName.TokenCode, ComponentIndex: null } inExpression:
                    values.UnionWith(inExpression.Values);
                    return true;
                case MultiaryExpression { MultiaryOperation: MultiaryOperator.Or } or:
                    return or.Expressions.All(e => TryGetTokenCodes(e, values));
                default:
                    return false;
            }
        }

        private bool TryGetAtoms(Expression conjunct, HashSet<string> types, IReadOnlyCollection<string> candidateTypes, List<ShardRouteAtom> atoms)
        {
            switch (conjunct)
            {
                case MultiaryExpression { MultiaryOperation: MultiaryOperator.Or } or:
                    return or.Expressions.Count > 0 && or.Expressions.All(e => TryGetAtoms(e, types, candidateTypes, atoms));

                case CompartmentSearchExpression compartment when conjunct.GetType() == typeof(CompartmentSearchExpression):
                    return TryGetCompartmentAtom(compartment, candidateTypes, atoms);

                case SearchParameterExpression { Parameter.Code: SearchParameterNames.Id } id when types != null:
                    var ids = new HashSet<string>(StringComparer.Ordinal);
                    if (!TryGetTokenCodes(id.Expression, ids))
                    {
                        return false;
                    }

                    foreach (string type in types)
                    {
                        atoms.AddRange(ids.Select(i => ShardRouteAtom.ForResource(type, i)));
                    }

                    return true;

                case SearchParameterExpression { Parameter.Type: SearchParamType.Reference } reference when types != null && types.Count > 0:
                    return IsPatientCompartmentParameter(reference.Parameter.Code, types)
                        && TryGetPatientIds(reference.Expression, reference.Parameter, atoms);

                default:
                    return false;
            }
        }

        private bool TryGetCompartmentAtom(CompartmentSearchExpression compartment, IReadOnlyCollection<string> candidateTypes, List<ShardRouteAtom> atoms)
        {
            if (!string.Equals(compartment.CompartmentType, KnownResourceTypes.Patient, StringComparison.Ordinal) || string.IsNullOrEmpty(compartment.CompartmentId))
            {
                return false;
            }

            IEnumerable<string> types = compartment.FilteredResourceTypes?.Count > 0
                ? candidateTypes.Intersect(compartment.FilteredResourceTypes, StringComparer.Ordinal)
                : candidateTypes;

            // Every compartment member the search can return must be on the patient's shard or reachable through a pointer.
            if (!types.All(t => string.Equals(t, KnownResourceTypes.Patient, StringComparison.Ordinal)
                || !_primaryPatientResolver.IsPatientCompartmentType(t)
                || _placement.HasCompartmentPointers(t)))
            {
                return false;
            }

            atoms.Add(ShardRouteAtom.ForPatient(compartment.CompartmentId));
            return true;
        }

        private bool IsPatientCompartmentParameter(string code, HashSet<string> types)
        {
            foreach (string type in types)
            {
                if (!_placement.IsPointerParameter(type, code))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryGetPatientIds(Expression expression, SearchParameterInfo parameter, List<ShardRouteAtom> atoms)
        {
            switch (expression)
            {
                case MultiaryExpression { MultiaryOperation: MultiaryOperator.Or } or:
                    return or.Expressions.Count > 0 && or.Expressions.All(e => TryGetPatientIds(e, parameter, atoms));

                case StringExpression { StringOperator: StringOperator.Equals, FieldName: FieldName.ReferenceResourceId } idOnly:
                    // An id without a type matches any target type, so it names a patient only when Patient is the only target.
                    if (parameter.TargetResourceTypes?.Count == 1 && string.Equals(parameter.TargetResourceTypes[0], KnownResourceTypes.Patient, StringComparison.Ordinal))
                    {
                        atoms.Add(ShardRouteAtom.ForPatient(idOnly.Value));
                        return true;
                    }

                    return false;

                case MultiaryExpression { MultiaryOperation: MultiaryOperator.And } and:
                    string type = null;
                    IReadOnlyCollection<string> ids = null;
                    foreach (Expression part in and.Expressions)
                    {
                        switch (part)
                        {
                            case StringExpression { StringOperator: StringOperator.Equals, FieldName: FieldName.ReferenceResourceType } typeExpression:
                                type = typeExpression.Value;
                                break;
                            case StringExpression { StringOperator: StringOperator.Equals, FieldName: FieldName.ReferenceResourceId } idExpression:
                                ids = new[] { idExpression.Value };
                                break;
                            case InExpression<string> { FieldName: FieldName.ReferenceResourceId } inExpression when inExpression.Values.Count <= MaxRoutedPatients:
                                // A resolved chain names its targets this way. A long list reads too many pointer sets to be worth routing.
                                ids = inExpression.Values;
                                break;
                            case StringExpression { StringOperator: StringOperator.Equals, FieldName: FieldName.ReferenceBaseUri }:
                            case MissingFieldExpression { FieldName: FieldName.ReferenceBaseUri }:
                                // External references to a patient have compartment pointers too, keyed by the patient id.
                                break;
                            default:
                                return false;
                        }
                    }

                    if (ids != null && string.Equals(type, KnownResourceTypes.Patient, StringComparison.Ordinal))
                    {
                        atoms.AddRange(ids.Select(ShardRouteAtom.ForPatient));
                        return true;
                    }

                    return false;

                default:
                    return false;
            }
        }
    }
}
