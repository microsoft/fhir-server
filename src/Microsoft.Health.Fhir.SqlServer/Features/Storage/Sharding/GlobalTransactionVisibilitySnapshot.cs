// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Point-in-time global transaction visibility state read from the Control DB for application-level transaction queries.
    /// </summary>
    public sealed class GlobalTransactionVisibilitySnapshot
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="GlobalTransactionVisibilitySnapshot"/> class.
        /// </summary>
        /// <param name="boundaryTransactionId">
        /// Highest global <c>TransactionId</c> with no older <c>InProgress</c> transaction.
        /// Rows with <c>TransactionId &lt;= BoundaryTransactionId</c> (and not in <paramref name="abortedTransactionIds"/>) are visible.
        /// </param>
        /// <param name="abortedTransactionIds">Optional list of aborted global transaction IDs at or below <paramref name="boundaryTransactionId"/>.</param>
        public GlobalTransactionVisibilitySnapshot(long boundaryTransactionId, IReadOnlyList<long> abortedTransactionIds = null)
        {
            BoundaryTransactionId = boundaryTransactionId;
            AbortedTransactionIds = abortedTransactionIds ?? Array.Empty<long>();
        }

        /// <summary>
        /// Gets the inclusive upper bound of visible global transaction IDs.
        /// </summary>
        public long BoundaryTransactionId { get; }

        /// <summary>
        /// Gets aborted global transaction IDs at or below <see cref="BoundaryTransactionId"/> whose shard rows must be excluded from reads.
        /// </summary>
        public IReadOnlyList<long> AbortedTransactionIds { get; }
    }
}
