// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// How a resource's home bucket was chosen.
    /// </summary>
    public enum PlacementKind
    {
        /// <summary>A Patient, placed by the hash of its own id.</summary>
        Patient,

        /// <summary>A Patient compartment member, placed with its primary patient.</summary>
        PatientCompartment,

        /// <summary>Placed with the Patient referenced by a configured placement rule.</summary>
        Rule,

        /// <summary>Placed by the hash of <c>Type/id</c>.</summary>
        Hashed,

        /// <summary>A reference type: home bucket is the hash of <c>Type/id</c>, copied to every shard.</summary>
        Replicated,
    }

    /// <summary>
    /// The placement of a resource.
    /// </summary>
    /// <param name="Kind">How the bucket was chosen.</param>
    /// <param name="Bucket">The home bucket.</param>
    /// <param name="PrimaryPatientId">The Patient whose bucket was used, if any.</param>
    /// <param name="SecondaryPatientIds">Other Patient compartment members, which get compartment pointers.</param>
    public sealed record ResourcePlacement(PlacementKind Kind, short Bucket, string PrimaryPatientId, IReadOnlyList<string> SecondaryPatientIds);
}
