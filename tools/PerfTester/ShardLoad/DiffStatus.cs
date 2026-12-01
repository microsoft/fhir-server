// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json.Serialization;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// The outcome of comparing one query (or write scenario) between the baseline and the sharded server.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<DiffStatus>))]
    internal enum DiffStatus
    {
        /// <summary>Same results.</summary>
        Pass,

        /// <summary>Different results, totals, or statuses.</summary>
        Mismatch,

        /// <summary>A chain or _has query the sharded server rejected with 400 (intermediate-id cap) while the baseline answered.</summary>
        ChainCap,

        /// <summary>The page limit cut off a result that differs in its first pages; not evidence either way.</summary>
        Inconclusive,

        /// <summary>Both servers returned the same error status (the query is not supported).</summary>
        Unsupported,

        /// <summary>A transport error or timeout.</summary>
        Error,
    }
}
