// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// A resource that references a secondary patient.
    /// </summary>
    internal sealed class SampleInboundRef
    {
        public string Type { get; set; }

        public string Id { get; set; }

        /// <summary>Gets or sets the search parameter that carries the reference, for example "subscriber" or "performer".</summary>
        public string Param { get; set; }

        /// <summary>Gets or sets the patient whose shard stores the resource (see <see cref="CompartmentRules"/>); null if unknown.</summary>
        public string HomePatientId { get; set; }

        /// <summary>Gets or sets a value indicating whether the reference is an absolute or foreign URL, matched by patient id.</summary>
        public bool External { get; set; }
    }
}
