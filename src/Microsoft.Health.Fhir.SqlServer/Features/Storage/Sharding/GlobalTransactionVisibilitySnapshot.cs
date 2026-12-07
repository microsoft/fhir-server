// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Point-in-time global transaction visibility state read from the Control DB for application-level transaction queries.
    /// Aborted transactions continue holding back <see cref="BoundaryTransactionId"/> until shard compensation finalizes them,
    /// so readers only need a single scalar comparison (<c>TransactionId IS NULL OR TransactionId &lt;= @VisibilityBoundary</c>).
    /// </summary>
    public sealed class GlobalTransactionVisibilitySnapshot
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="GlobalTransactionVisibilitySnapshot"/> class.
        /// </summary>
        /// <param name="boundaryTransactionId">
        /// Inclusive upper bound of visible <c>TransactionId</c> values:
        /// <c>MIN(TransactionId WHERE State IN (InProgress, AbortedUnfinalized)) - 1</c>,
        /// or <see cref="long.MaxValue"/> when no blocking transactions exist.
        /// </param>
        public GlobalTransactionVisibilitySnapshot(long boundaryTransactionId)
        {
            BoundaryTransactionId = boundaryTransactionId;
        }

        /// <summary>
        /// Gets the inclusive upper bound of visible transaction IDs.
        /// </summary>
        public long BoundaryTransactionId { get; }
    }
}
