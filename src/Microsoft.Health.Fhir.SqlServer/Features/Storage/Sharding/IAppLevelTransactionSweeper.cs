// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Sweeps unfinalized committed/aborted global transactions across shards and purges expired finalized history.
    /// </summary>
    public interface IAppLevelTransactionSweeper
    {
        /// <summary>
        /// Runs one pass of shard finalization for committed/aborted global transactions that were not yet finalized
        /// (e.g., due to process crashes or transient shard errors) and purges expired finalized Control DB rows.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The number of global transactions transitioned to finalized during this pass.</returns>
        Task<int> SweepUnfinalizedTransactionsAsync(CancellationToken cancellationToken);
    }
}
