// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// A Patient referenced by a <see cref="SampleRulePlaced"/> resource's rule parameter.
    /// </summary>
    internal sealed class SampleRulePlacedPatient
    {
        public string PatientId { get; set; }

        /// <summary>Gets or sets the reference as written: <c>Patient/X</c>, or an absolute URL for an external patient.</summary>
        public string Reference { get; set; }

        public bool External { get; set; }

        /// <summary>Gets or sets whether an external reference's id equals a local Patient's id.</summary>
        public bool CollidingWithLocalPatient { get; set; }

        /// <summary>Gets or sets whether this patient places the resource.</summary>
        public bool Primary { get; set; }

        /// <summary>Gets or sets whether a compartment pointer is expected for this patient.</summary>
        public bool Pointer { get; set; }
    }
}
