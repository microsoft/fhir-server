// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Text.Json.Nodes;

#pragma warning disable CA5394 // Load generation does not need cryptographic randomness.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class GeneratedBundle
    {
        public string Json { get; init; }

        public bool IsCrossShard { get; init; }

        public IReadOnlyList<string> PatientIds { get; init; }

        /// <summary>Gets the distinct shards (under the placement contract) of the patients the entries reference.</summary>
        public IReadOnlyList<int> Shards { get; init; }

        public int EntryCount { get; init; }
    }
}
