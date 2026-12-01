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
    }
}
