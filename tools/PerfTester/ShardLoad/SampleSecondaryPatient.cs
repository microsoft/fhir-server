// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// A patient referenced by resources that belong to another patient's home shard, reached through compartment pointers.
    /// </summary>
    internal sealed class SampleSecondaryPatient
    {
        public string Id { get; set; }

        public List<SampleInboundRef> Inbound { get; set; } = new();
    }
}
