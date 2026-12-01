// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class SampleResourceRef
    {
        public string Type { get; set; }

        public string Id { get; set; }

        /// <summary>Gets or sets a searchable name (Practitioner family name, Organization name), if any.</summary>
        public string Name { get; set; }
    }
}
