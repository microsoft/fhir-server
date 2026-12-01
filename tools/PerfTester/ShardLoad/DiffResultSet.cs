// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json.Serialization;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// The result of running one query against one server, across all pages read.
    /// </summary>
    internal sealed class DiffResultSet
    {
        /// <summary>Gets or sets the HTTP status of the first failing page, or of the last page; 0 for a transport error.</summary>
        public int Status { get; set; }

        public string Error { get; set; }

        public long? Total { get; set; }

        public int Pages { get; set; }

        /// <summary>Gets or sets whether a next link remained when the page limit was reached.</summary>
        public bool Truncated { get; set; }

        /// <summary>Gets or sets how many $includes continuation pages were read to complete truncated _include/_revinclude results.</summary>
        public int IncludesPages { get; set; }

        /// <summary>Gets or sets how many harness-written resources (shard-load or shard-diff tag) were left out.</summary>
        public int Excluded { get; set; }

        /// <summary>Gets the "Type/id" keys of the harness-written resources that were left out.</summary>
        [JsonIgnore]
        public HashSet<string> ExcludedKeys { get; } = new(StringComparer.Ordinal);

        [JsonIgnore]
        public List<DiffEntry> Matches { get; } = new();

        [JsonIgnore]
        public Dictionary<string, DiffEntry> Includes { get; } = new(StringComparer.Ordinal);

        public int MatchCount => Matches.Count;

        public int IncludeCount => Includes.Count;

        [JsonIgnore]
        public bool IsSuccess => Status >= 200 && Status < 300;
    }
}
