// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Text.RegularExpressions;

#pragma warning disable CA5394 // Load generation does not need cryptographic randomness.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class GeneratedRequest
    {
        public string CallType { get; init; }

        public string Category { get; init; }

        public HttpMethod Method { get; init; }

        /// <summary>Gets the URL relative to the FHIR base; empty for transaction bundles.</summary>
        public string RelativeUrl { get; init; }

        public string Body { get; init; }

        public bool IsTransaction { get; init; }

        /// <summary>Gets the number of distinct shards a transaction bundle's entries span under the placement contract.</summary>
        public int? IntendedShards { get; init; }
    }
}
