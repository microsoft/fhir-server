// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json.Serialization;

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

        /// <summary>
        /// Gets or sets whether only keys and versions are compared, not content: set for a completion form, whose <c>_elements</c>
        /// subset each server builds per query path, so it is not comparable across servers (the full pages already were).
        /// </summary>
        [JsonIgnore]
        public bool IdsOnly { get; set; }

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

        /// <summary>
        /// Gets the form of this query that a truncated result is completed with, or null when it has none: an unsorted search
        /// without _include, _revinclude, _elements or _summary. The form asks for <c>_elements=id&amp;_count=1000</c>, so the
        /// complete result set takes about a tenth of the pages; <c>$everything</c>, which supports neither, is repeated without
        /// <c>_count</c>.
        /// </summary>
        public string CompletionQuery
        {
            get
            {
                if (Kind != DiffKind.Search || Sort != null || string.IsNullOrEmpty(Query))
                {
                    return null;
                }

                var question = Query.IndexOf('?', StringComparison.Ordinal);
                var path = question < 0 ? Query : Query[..question];
                var parts = question < 0 ? new List<string>() : Query[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries).ToList();
                if (parts.Any(p => p.StartsWith("_include", StringComparison.Ordinal)
                    || p.StartsWith("_revinclude", StringComparison.Ordinal)
                    || p.StartsWith("_elements=", StringComparison.Ordinal)
                    || p.StartsWith("_summary=", StringComparison.Ordinal)))
                {
                    return null;
                }

                parts.RemoveAll(p => p.StartsWith("_count=", StringComparison.Ordinal));
                if (!path.EndsWith("/$everything", StringComparison.Ordinal))
                {
                    parts.Add("_elements=id");
                    parts.Add("_count=1000");
                }

                return parts.Count == 0 ? path : path + "?" + string.Join('&', parts);
            }
        }

        /// <summary>
        /// Returns a copy of this query that runs <see cref="CompletionQuery"/> instead, comparing only keys and versions when the
        /// completion form subsets the resources with <c>_elements</c>.
        /// </summary>
        public DiffQuery ToCompletion()
        {
            var completion = CompletionQuery ?? throw new InvalidOperationException($"{Query} has no completion form.");
            return new DiffQuery
            {
                Category = Category,
                Name = Name,
                Query = completion,
                Kind = Kind,
                Chain = Chain,
                ExpectMatch = ExpectMatch,
                IdsOnly = completion.Contains("_elements=", StringComparison.Ordinal),
            };
        }
    }
}
