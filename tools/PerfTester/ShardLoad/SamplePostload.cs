// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Changes the data generator applied after the load (the "postload" block of its post-postload reports): deleted
    /// Patients, and resources whose subject moved to another patient.
    /// </summary>
    internal sealed class SamplePostload
    {
        /// <summary>Gets or sets deleted Patients; a read of each should return 410 Gone.</summary>
        public List<string> DeletedPatientIds { get; set; } = new();

        /// <summary>Gets or sets resources whose subject changed; each should be found under its new subject.</summary>
        public List<SampleUpdatedResource> UpdatedResources { get; set; } = new();
    }
}
