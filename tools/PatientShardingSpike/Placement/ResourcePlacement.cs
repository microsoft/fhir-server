// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement
{
    /// <summary>Why a resource landed in its bucket.</summary>
    internal enum PlacementReason
    {
        /// <summary>Patient resource, keyed by its own id.</summary>
        Patient,

        /// <summary>Linkage placed by the Patient in its <c>source</c> item.</summary>
        Linkage,

        /// <summary>Reference type replicated to every shard; home bucket is hashed by type and id.</summary>
        Replicated,

        /// <summary>Placed in its primary patient's bucket.</summary>
        PrimaryPatient,

        /// <summary>No placement rule applied (or no patient reference found); hashed by type and id.</summary>
        Hashed,
    }

    /// <summary>The placement decision for one resource.</summary>
    /// <param name="ResourceType">FHIR resource type.</param>
    /// <param name="ResourceId">Logical id, exactly as stored.</param>
    /// <param name="HomeBucket">Bucket holding the authoritative copy.</param>
    /// <param name="Reason">Which rule chose the bucket.</param>
    /// <param name="PrimaryPatientId">Patient whose bucket was chosen, when placed by patient.</param>
    /// <param name="CompartmentPatientIds">Every distinct Patient in the resource's compartment (including the primary).</param>
    /// <param name="NeedsLocator">True when a <c>ResourceLocator</c> row is required to find the resource by id.</param>
    internal sealed record ResourcePlacement(
        string ResourceType,
        string ResourceId,
        short HomeBucket,
        PlacementReason Reason,
        string PrimaryPatientId,
        IReadOnlyList<string> CompartmentPatientIds,
        bool NeedsLocator)
    {
        /// <summary>True when the resource is copied to every shard.</summary>
        public bool IsReplicated => Reason == PlacementReason.Replicated;
    }
}
