// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class SampleGroup
    {
        public string Id { get; set; }

        /// <summary>Gets or sets the number of members; <see cref="MemberIds"/> may hold only a sample of them.</summary>
        public int Size { get; set; }

        public List<string> MemberIds { get; set; } = new();
    }
}
