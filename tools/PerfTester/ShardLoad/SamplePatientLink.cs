// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// A Patient.link from <see cref="PatientId"/> to <see cref="OtherId"/>.
    /// </summary>
    internal sealed class SamplePatientLink
    {
        public string PatientId { get; set; }

        public string OtherId { get; set; }

        /// <summary>Gets or sets whether the target is an absolute or foreign-URL reference (the core keeps its pointer by id).</summary>
        public bool External { get; set; }

        /// <summary>Gets or sets the target reference as written, for an external target (e.g. <c>https://other.example/fhir/Patient/B</c>).</summary>
        public string Reference { get; set; }
    }
}
