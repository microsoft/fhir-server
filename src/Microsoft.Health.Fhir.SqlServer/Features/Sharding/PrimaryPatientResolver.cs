// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Finds the Patient references that place a resource.
    /// </summary>
    /// <remarks>
    /// The primary patient is the first local Patient reference, in document order, of the first Patient compartment
    /// search parameter that has one. Parameters are tried in the order subject, patient, beneficiary, then the remaining
    /// parameters in compartment definition order. Only local references (<c>Patient/{id}</c>, or an absolute URL of this
    /// server) count. Ids are compared case-sensitively.
    /// </remarks>
    public sealed class PrimaryPatientResolver
    {
        private static readonly string[] PreferredParameters = { "subject", "patient", "beneficiary" };

        private readonly ICompartmentDefinitionManager _compartmentDefinitionManager;
        private readonly Dictionary<string, IReadOnlyList<string>> _orderedParameterCache = new(StringComparer.Ordinal);
        private readonly object _cacheLock = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="PrimaryPatientResolver"/> class.
        /// </summary>
        /// <param name="compartmentDefinitionManager">The compartment definitions.</param>
        public PrimaryPatientResolver(ICompartmentDefinitionManager compartmentDefinitionManager)
        {
            _compartmentDefinitionManager = EnsureArg.IsNotNull(compartmentDefinitionManager, nameof(compartmentDefinitionManager));
        }

        /// <summary>
        /// Determines whether a resource type is a member of the Patient compartment.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <returns><c>true</c> if it is a member.</returns>
        public bool IsPatientCompartmentType(string resourceType)
            => !string.Equals(resourceType, KnownResourceTypes.Patient, StringComparison.Ordinal) && GetOrderedParameters(resourceType).Count > 0;

        /// <summary>
        /// Gets the Patient compartment search parameters of a resource type in placement priority order.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <returns>The parameter codes; empty if the type isn't a member.</returns>
        public IReadOnlyList<string> GetOrderedParameters(string resourceType)
        {
            EnsureArg.IsNotNull(resourceType, nameof(resourceType));

            lock (_cacheLock)
            {
                if (_orderedParameterCache.TryGetValue(resourceType, out IReadOnlyList<string> cached))
                {
                    return cached;
                }
            }

            var ordered = new List<string>();
            if (_compartmentDefinitionManager.TryGetSearchParamsInDefinitionOrder(resourceType, CompartmentType.Patient, out IReadOnlyList<string> definitionOrder))
            {
                foreach (string preferred in PreferredParameters)
                {
                    if (Contains(definitionOrder, preferred))
                    {
                        ordered.Add(preferred);
                    }
                }

                foreach (string parameter in definitionOrder)
                {
                    if (!Contains(ordered, parameter))
                    {
                        ordered.Add(parameter);
                    }
                }
            }

            lock (_cacheLock)
            {
                _orderedParameterCache[resourceType] = ordered;
            }

            return ordered;
        }

        /// <summary>
        /// Resolves the primary patient of a resource.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <param name="searchIndices">The resource's search indices, in extraction order.</param>
        /// <returns>The primary Patient id, or <c>null</c> if the resource references no patient.</returns>
        public string ResolvePrimaryPatient(string resourceType, IReadOnlyCollection<SearchIndexEntry> searchIndices)
        {
            IReadOnlyList<string> patients = GetCompartmentPatients(resourceType, searchIndices);
            return patients.Count > 0 ? patients[0] : null;
        }

        /// <summary>
        /// Gets every distinct Patient the resource belongs to through the Patient compartment, primary patient first.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <param name="searchIndices">The resource's search indices, in extraction order.</param>
        /// <returns>The Patient ids, in placement priority order.</returns>
        public IReadOnlyList<string> GetCompartmentPatients(string resourceType, IReadOnlyCollection<SearchIndexEntry> searchIndices)
            => GetPatientReferences(GetOrderedParameters(resourceType), searchIndices);

        /// <summary>
        /// Gets the ids of every Patient the resource references through a Patient compartment parameter, local or external,
        /// local references first. A search such as <c>subject=Patient/X</c> matches external references with id X too, so
        /// compartment pointers cover them.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <param name="searchIndices">The resource's search indices, in extraction order.</param>
        /// <returns>The Patient ids.</returns>
        public IReadOnlyList<string> GetReferencedPatientIds(string resourceType, IReadOnlyCollection<SearchIndexEntry> searchIndices)
            => GetReferencedPatientIds(GetOrderedParameters(resourceType), searchIndices);

        /// <summary>
        /// Gets the ids of every Patient the given parameters reference, local or external, local references first.
        /// </summary>
        /// <param name="orderedParameters">The search parameter codes, in priority order.</param>
        /// <param name="searchIndices">The resource's search indices, in extraction order.</param>
        /// <returns>The Patient ids.</returns>
        public static IReadOnlyList<string> GetReferencedPatientIds(IReadOnlyList<string> orderedParameters, IReadOnlyCollection<SearchIndexEntry> searchIndices)
        {
            IReadOnlyList<string> local = GetPatientReferences(orderedParameters, searchIndices);
            IReadOnlyList<string> any = GetPatientReferences(orderedParameters, searchIndices, includeExternal: true);
            if (any.Count == local.Count)
            {
                return local;
            }

            var result = new List<string>(local);
            var seen = new HashSet<string>(local, StringComparer.Ordinal);
            foreach (string id in any)
            {
                if (seen.Add(id))
                {
                    result.Add(id);
                }
            }

            return result;
        }

        /// <summary>
        /// Gets the distinct Patient references of the given parameters, in parameter order then document order.
        /// </summary>
        /// <param name="orderedParameters">The search parameter codes, in priority order.</param>
        /// <param name="searchIndices">The resource's search indices, in extraction order.</param>
        /// <param name="includeExternal">Whether references with a base URL of another server count; only local references place a resource.</param>
        /// <returns>The Patient ids.</returns>
        public static IReadOnlyList<string> GetPatientReferences(IReadOnlyList<string> orderedParameters, IReadOnlyCollection<SearchIndexEntry> searchIndices, bool includeExternal = false)
        {
            if (orderedParameters == null || orderedParameters.Count == 0 || searchIndices == null || searchIndices.Count == 0)
            {
                return Array.Empty<string>();
            }

            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string parameter in orderedParameters)
            {
                foreach (SearchIndexEntry entry in searchIndices)
                {
                    if (entry.Value is ReferenceSearchValue reference
                        && (includeExternal || reference.BaseUri == null)
                        && string.Equals(reference.ResourceType, KnownResourceTypes.Patient, StringComparison.Ordinal)
                        && string.Equals(entry.SearchParameter?.Code, parameter, StringComparison.Ordinal)
                        && seen.Add(reference.ResourceId))
                    {
                        result.Add(reference.ResourceId);
                    }
                }
            }

            return result;
        }

        private static bool Contains(IReadOnlyList<string> list, string value)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], value, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
