// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Controls how the Branch 2 application-level transaction search query rewrite applies
    /// <c>ROW_NUMBER()</c> deduplication and <c>TOP (N+1)</c> pagination.
    /// </summary>
    public enum AppLevelTxSearchRewriteMode
    {
        /// <summary>
        /// Baseline rewrite: deduplicates over the full visible candidate set with <c>ROW_NUMBER()</c>
        /// and defers <c>TOP (N+1)</c> until after deduplication. Matches the benchmark design for
        /// measuring the cost of losing early <c>TOP</c> pushdown on large shards.
        /// </summary>
        FullDedup = 0,

        /// <summary>
        /// Optimized rewrite: filters visibility, deduplicates with <c>ROW_NUMBER()</c>, orders, and applies
        /// <c>TOP (N+1)</c> over narrow key columns only (without <c>RawResource</c>), then joins
        /// <c>dbo.Resource</c> on the clustered PK to fetch <c>RawResource</c> only for surviving page rows.
        /// </summary>
        KeyOnlyDedup = 1,
    }
}
