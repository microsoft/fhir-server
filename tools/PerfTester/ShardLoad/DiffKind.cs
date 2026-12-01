// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json.Serialization;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// How a diff query's results are compared.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<DiffKind>))]
    internal enum DiffKind
    {
        /// <summary>A search bundle: matches (as a set, or in order when sorted), includes, and total.</summary>
        Search,

        /// <summary>A single resource read: id, version and content.</summary>
        Read,

        /// <summary>Only Bundle.total (<c>_summary=count</c>, <c>_total=accurate</c>).</summary>
        Count,

        /// <summary>A history bundle: every (id, version) pair.</summary>
        History,
    }
}
