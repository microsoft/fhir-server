// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// A resource whose only patient link is through another resource: <c>{Type}?{via type}.subject=Patient/{PatientId}</c> returns it.
    /// </summary>
    internal sealed class SampleIndirect
    {
        public string Type { get; set; }

        public string Id { get; set; }

        /// <summary>Gets or sets the intermediate resource, for example "Specimen/s1" or "Encounter/e1".</summary>
        public string Via { get; set; }

        public string PatientId { get; set; }
    }
}
