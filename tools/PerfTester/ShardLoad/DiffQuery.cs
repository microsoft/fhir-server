// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// One query of the shard-diff corpus.
    /// </summary>
    internal sealed class DiffQuery
    {
        public string Category { get; set; }

        public string Name { get; set; }

        /// <summary>Gets or sets the relative URL, for example <c>Observation?subject=Patient/x</c>.</summary>
        public string Query { get; set; }

        public DiffKind Kind { get; set; } = DiffKind.Search;

        /// <summary>Gets or sets whether a 400 from the sharded server counts as the chain intermediate-id cap (chain and _has queries).</summary>
        public bool Chain { get; set; }

        /// <summary>Gets or sets the status both servers must return, such as 410 for a deleted resource; null to compare results.</summary>
        public int? ExpectStatus { get; set; }

        /// <summary>Gets or sets a "Type/id" both servers must return as a match, in addition to agreeing with each other.</summary>
        public string ExpectMatch { get; set; }

        /// <summary>Gets the _sort parameter value, or null when the query is unsorted.</summary>
        public string Sort
        {
            get
            {
                var question = Query?.IndexOf('?', StringComparison.Ordinal) ?? -1;
                if (question < 0)
                {
                    return null;
                }

                foreach (var part in Query[(question + 1)..].Split('&'))
                {
                    if (part.StartsWith("_sort=", StringComparison.Ordinal))
                    {
                        return Uri.UnescapeDataString(part["_sort=".Length..]);
                    }
                }

                return null;
            }
        }
    }
}
