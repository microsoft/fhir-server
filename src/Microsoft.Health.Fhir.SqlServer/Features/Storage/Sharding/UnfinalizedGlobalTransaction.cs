// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Represents a committed or aborted global transaction that still requires shard-side finalization
    /// (commit cleanup or abort compensation) during crash recovery or deferred cleanup.
    /// </summary>
    public sealed class UnfinalizedGlobalTransaction
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="UnfinalizedGlobalTransaction"/> class.
        /// </summary>
        /// <param name="transactionId">The global transaction ID.</param>
        /// <param name="isCommitted"><c>true</c> if the transaction is committed (cleanup older rows); <c>false</c> if aborted (compensate/delete new rows).</param>
        /// <param name="shardIds">The zero-based shard IDs touched by the transaction, or empty if unknown.</param>
        public UnfinalizedGlobalTransaction(long transactionId, bool isCommitted, IReadOnlyList<int> shardIds)
        {
            TransactionId = transactionId;
            IsCommitted = isCommitted;
            ShardIds = shardIds ?? Array.Empty<int>();
        }

        /// <summary>
        /// Gets the global transaction ID.
        /// </summary>
        public long TransactionId { get; }

        /// <summary>
        /// Gets a value indicating whether the transaction was committed (<c>true</c>) or aborted (<c>false</c>).
        /// </summary>
        public bool IsCommitted { get; }

        /// <summary>
        /// Gets the zero-based shard IDs touched by the transaction.
        /// </summary>
        public IReadOnlyList<int> ShardIds { get; }
    }
}
