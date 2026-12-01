// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// A subscriber and the dependents covered by their Coverage resources.
    /// </summary>
    internal sealed class SampleHousehold
    {
        public string SubscriberId { get; set; }

        public List<string> MemberIds { get; set; } = new();

        public List<string> CoverageIds { get; set; } = new();
    }
}
