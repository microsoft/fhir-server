// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SemanticSearch;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    // Holds properties specific to Sql search.
    public class SqlSearchOptions : SearchOptions
    {
        public SqlSearchOptions(SearchOptions searchOptions)
            : base(searchOptions)
        {
            if (searchOptions is SqlSearchOptions sqlSearchOptions)
            {
                SortValueCollector = sqlSearchOptions.SortValueCollector;
            }
        }

        /// <summary>
        /// Marks whether we need to execute the second set of queries for (certain types of) sort.
        /// </summary>
        public bool SortQuerySecondPhase { get; internal set; } = false;

        /// <summary>
        /// Sets whether this search query is of type sort with filter.
        /// </summary>
        public bool IsSortWithFilter { get; internal set; } = false;

        /// <summary>
        /// Keeps track of whether we searched for sort values as part of the current SQL query.
        /// </summary>
        public bool? DidWeSearchForSortValue { get; internal set; }

        /// <summary>
        /// Keeps track of whether missing modifier is specified for search parameter used in sort.
        /// </summary>
        public bool SortHasMissingModifier { get; internal set; }

        /// <summary>
        /// Gets or sets the prepared vector query used to rank structured matches before pagination.
        /// </summary>
        public PreparedVectorSearchQuery PreparedVectorQuery { get; set; }

        /// <summary>
        /// Gets or sets the vector query configuration decision to use approximate retrieval: how many nearest chunks to
        /// examine per requested result, or null when the query must rank exactly.
        /// </summary>
        internal int? ApproximateVectorCandidateMultiplier { get; set; }

        /// <summary>
        /// Gets or sets the validated semantic continuation token, or null for the first page.
        /// </summary>
        internal SemanticSearchContinuationToken SemanticContinuationToken { get; set; }

        /// <summary>
        /// Set when a SMART compartment membership context was attached to the root expression for this
        /// search. The SQL query generator re-checks this flag so that a rewrite step that reconstructs the
        /// root expression (dropping the attached context) fails loudly instead of silently generating
        /// include, chained or _has CTEs without compartment authorization.
        /// </summary>
        public bool IsSmartCompartmentSearch { get; internal set; }

        /// <summary>
        /// Gets or sets the collector that receives the sort value of every match of a search sorted by a search parameter,
        /// or null when the caller doesn't need them. Sharded search uses the values to merge the results of several shards.
        /// </summary>
        internal SortValueCollector SortValueCollector { get; set; }

        /// <summary>
        /// Performs a shallow clone of this instance
        /// </summary>
        public SqlSearchOptions CloneSqlSearchOptions() => (SqlSearchOptions)MemberwiseClone();
    }
}
