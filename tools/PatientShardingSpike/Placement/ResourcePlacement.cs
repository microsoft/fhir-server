// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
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

        /// <summary>
        /// Patient ids referenced through absolute URLs of another server in compartment params (only for located
        /// compartment types and Patient.link). They never affect placement but get a <c>CompartmentPointer</c> keyed by the id.
        /// </summary>
        public IReadOnlyList<string> ExternalPatientIds { get; init; } = [];

        /// <summary>Compartment references the placer saw but could not resolve to a local patient.</summary>
        public UnresolvedPatientReferences Unresolved { get; init; }

        /// <summary>
        /// Patients that need a <c>CompartmentPointer</c> candidate: non-primary local compartment patients plus external
        /// ids, distinct, for located compartment types and for a Patient's <c>link.other</c> targets (never Linkage).
        /// The partitioner keeps those whose bucket differs from the home bucket.
        /// </summary>
        public IEnumerable<string> PointerPatientIds()
        {
            if (Reason != PlacementReason.Patient && (!NeedsLocator || Reason == PlacementReason.Linkage))
            {
                yield break;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string patientId in CompartmentPatientIds)
            {
                if (!string.Equals(patientId, PrimaryPatientId, StringComparison.Ordinal) && seen.Add(patientId))
                {
                    yield return patientId;
                }
            }

            foreach (string patientId in ExternalPatientIds)
            {
                if (!string.Equals(patientId, PrimaryPatientId, StringComparison.Ordinal) && seen.Add(patientId))
                {
                    yield return patientId;
                }
            }
        }
    }

    /// <summary>How a compartment reference resolves.</summary>
    internal enum PatientReferenceKind
    {
        /// <summary>Not a Patient reference.</summary>
        None,

        /// <summary>Local <c>Patient/{id}</c>.</summary>
        Local,

        /// <summary>Absolute URL under this server's base; treated as local.</summary>
        ServerBaseUrl,

        /// <summary>Absolute URL of another server ending in <c>/Patient/{id}</c>.</summary>
        External,

        /// <summary>Contained reference (<c>#id</c>).</summary>
        Contained,

        /// <summary>Conditional reference (<c>Patient?identifier=...</c>).</summary>
        Conditional,

        /// <summary>Bundle-local <c>urn:uuid</c>/<c>urn:oid</c> reference.</summary>
        Urn,
    }

    /// <summary>Unresolvable compartment references seen while placing a resource.</summary>
    [Flags]
    internal enum UnresolvedPatientReferences
    {
        /// <summary>None.</summary>
        None = 0,

        /// <summary>Foreign absolute URL.</summary>
        External = 1,

        /// <summary>Contained Patient.</summary>
        Contained = 2,

        /// <summary>Conditional reference.</summary>
        Conditional = 4,

        /// <summary><c>urn:</c> reference.</summary>
        Urn = 8,
    }
}
