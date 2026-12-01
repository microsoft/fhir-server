// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using EnsureThat;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Decides the home bucket of a resource (ADR 2611 section 1).
    /// </summary>
    /// <remarks>
    /// Precedence: Patient (hash of its id), then replicated types (hash of <c>Type/id</c>, copied to every shard), then
    /// placement rules, then Patient compartment members (the primary patient's bucket), then everything else (hash of
    /// <c>Type/id</c>). A located type's placement depends on its content, so a locator row records
    /// it, keyed by the hash of <c>Type/id</c>; placement is fixed by the first write.
    /// </remarks>
    public sealed class ResourcePlacementPolicy
    {
        private readonly PrimaryPatientResolver _primaryPatientResolver;
        private readonly IReadOnlySet<string> _replicatedTypes;
        private readonly IReadOnlyDictionary<string, string> _placementRules;

        /// <summary>
        /// Initializes a new instance of the <see cref="ResourcePlacementPolicy"/> class.
        /// </summary>
        /// <param name="primaryPatientResolver">The primary patient resolver.</param>
        /// <param name="configuration">The sharding configuration.</param>
        public ResourcePlacementPolicy(PrimaryPatientResolver primaryPatientResolver, IOptions<ShardingConfiguration> configuration)
        {
            _primaryPatientResolver = EnsureArg.IsNotNull(primaryPatientResolver, nameof(primaryPatientResolver));
            EnsureArg.IsNotNull(configuration?.Value, nameof(configuration));

            BucketCount = configuration.Value.BucketCount;
            _replicatedTypes = configuration.Value.ResolveReplicatedResourceTypes();
            _placementRules = configuration.Value.ResolvePlacementRules();
        }

        /// <summary>
        /// Gets the number of buckets.
        /// </summary>
        public int BucketCount { get; }

        /// <summary>
        /// Gets the replicated resource types.
        /// </summary>
        public IReadOnlySet<string> ReplicatedTypes => _replicatedTypes;

        /// <summary>
        /// Determines whether a resource type is replicated to every shard.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <returns><c>true</c> if replicated.</returns>
        public bool IsReplicated(string resourceType) => _replicatedTypes.Contains(resourceType);

        /// <summary>
        /// Determines whether a resource type's placement depends on content, so it needs a locator row.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <returns><c>true</c> if located.</returns>
        public bool IsLocated(string resourceType)
            => !string.Equals(resourceType, KnownResourceTypes.Patient, StringComparison.Ordinal)
               && !IsReplicated(resourceType)
               && (_placementRules.ContainsKey(resourceType) || _primaryPatientResolver.IsPatientCompartmentType(resourceType));

        /// <summary>
        /// Determines whether a resource type has secondary-patient compartment pointers.
        /// </summary>
        /// <remarks>
        /// Patient is included because <c>Patient.link</c> puts a Patient in the compartments of the Patients it links to. A type
        /// placed by a rule has pointers for the Patients its rule parameter references that don't place it, such as external
        /// references, so a search on that parameter can be routed.
        /// </remarks>
        /// <param name="resourceType">The resource type.</param>
        /// <returns><c>true</c> if the type can have pointers.</returns>
        public bool HasCompartmentPointers(string resourceType)
            => IsLocated(resourceType)
                ? _placementRules.ContainsKey(resourceType) || _primaryPatientResolver.IsPatientCompartmentType(resourceType)
                : string.Equals(resourceType, KnownResourceTypes.Patient, StringComparison.Ordinal) && _primaryPatientResolver.GetOrderedParameters(resourceType).Count > 0;

        /// <summary>
        /// Determines whether a reference parameter of a type is covered by compartment pointers: every resource of the type that
        /// references Patient X through it is on X's shard or has a pointer on X's shard.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <param name="parameterCode">The search parameter code.</param>
        /// <returns><c>true</c> if a search on the parameter can be routed to the patient's shard and its pointers.</returns>
        public bool IsPointerParameter(string resourceType, string parameterCode)
            => HasCompartmentPointers(resourceType) && GetPointerParameters(resourceType).Contains(parameterCode, StringComparer.Ordinal);

        /// <summary>
        /// Gets the bucket of the locator row of a resource: the hash of <c>Type/id</c>.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <param name="resourceId">The resource id.</param>
        /// <returns>The bucket.</returns>
        public short GetLocatorBucket(string resourceType, string resourceId)
            => ShardPlacementHash.GetResourceBucket(resourceType, resourceId, BucketCount);

        /// <summary>
        /// Gets the home bucket of a resource whose placement doesn't depend on content.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <param name="resourceId">The resource id.</param>
        /// <param name="bucket">The home bucket.</param>
        /// <returns><c>false</c> if the type is located, so the bucket must be read from the locator.</returns>
        public bool TryGetComputedBucket(string resourceType, string resourceId, out short bucket)
        {
            if (string.Equals(resourceType, KnownResourceTypes.Patient, StringComparison.Ordinal))
            {
                bucket = ShardPlacementHash.GetPatientBucket(resourceId, BucketCount);
                return true;
            }

            if (IsLocated(resourceType))
            {
                bucket = -1;
                return false;
            }

            bucket = GetLocatorBucket(resourceType, resourceId);
            return true;
        }

        /// <summary>
        /// Places a new resource.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <param name="resourceId">The resource id.</param>
        /// <param name="searchIndices">The resource's search indices, in extraction order.</param>
        /// <returns>The placement.</returns>
        public ResourcePlacement Place(string resourceType, string resourceId, IReadOnlyCollection<SearchIndexEntry> searchIndices)
        {
            EnsureArg.IsNotNullOrEmpty(resourceType, nameof(resourceType));
            EnsureArg.IsNotNullOrEmpty(resourceId, nameof(resourceId));

            if (string.Equals(resourceType, KnownResourceTypes.Patient, StringComparison.Ordinal))
            {
                return new ResourcePlacement(PlacementKind.Patient, ShardPlacementHash.GetPatientBucket(resourceId, BucketCount), resourceId, Array.Empty<string>());
            }

            if (IsReplicated(resourceType))
            {
                return new ResourcePlacement(PlacementKind.Replicated, GetLocatorBucket(resourceType, resourceId), null, Array.Empty<string>());
            }

            if (_placementRules.TryGetValue(resourceType, out string ruleParameter))
            {
                IReadOnlyList<string> rulePatients = PrimaryPatientResolver.GetPatientReferences(new[] { ruleParameter }, searchIndices);
                return rulePatients.Count > 0
                    ? new ResourcePlacement(PlacementKind.Rule, ShardPlacementHash.GetPatientBucket(rulePatients[0], BucketCount), rulePatients[0], rulePatients.Skip(1).ToArray())
                    : new ResourcePlacement(PlacementKind.Hashed, GetLocatorBucket(resourceType, resourceId), null, Array.Empty<string>());
            }

            IReadOnlyList<string> patients = _primaryPatientResolver.GetCompartmentPatients(resourceType, searchIndices);
            if (patients.Count > 0)
            {
                return new ResourcePlacement(
                    PlacementKind.PatientCompartment,
                    ShardPlacementHash.GetPatientBucket(patients[0], BucketCount),
                    patients[0],
                    patients.Skip(1).ToArray());
            }

            return new ResourcePlacement(PlacementKind.Hashed, GetLocatorBucket(resourceType, resourceId), null, Array.Empty<string>());
        }

        /// <summary>
        /// Gets the ids of every Patient that needs a compartment pointer to the resource: the Patients it references through a
        /// Patient compartment parameter, or through its placement rule's parameter, local ones first (primary first), then external ones.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <param name="searchIndices">The resource's search indices.</param>
        /// <returns>The Patient ids.</returns>
        public IReadOnlyList<string> GetCompartmentPatients(string resourceType, IReadOnlyCollection<SearchIndexEntry> searchIndices)
            => HasCompartmentPointers(resourceType)
                ? PrimaryPatientResolver.GetReferencedPatientIds(GetPointerParameters(resourceType), searchIndices)
                : Array.Empty<string>();

        private IReadOnlyList<string> GetPointerParameters(string resourceType)
            => _placementRules.TryGetValue(resourceType, out string ruleParameter)
                ? new[] { ruleParameter }
                : _primaryPatientResolver.GetOrderedParameters(resourceType);
    }
}
