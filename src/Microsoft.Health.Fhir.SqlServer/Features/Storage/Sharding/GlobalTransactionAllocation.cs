// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Result of allocating a global transaction ID range in the Control DB.
    /// </summary>
    public sealed class GlobalTransactionAllocation
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="GlobalTransactionAllocation"/> class.
        /// </summary>
        /// <param name="transactionId">The allocated global transaction ID (first surrogate ID in the reserved range).</param>
        /// <param name="sequenceRangeFirstValue">The first uniquifier sequence value reserved for this transaction.</param>
        public GlobalTransactionAllocation(long transactionId, int sequenceRangeFirstValue = 0)
        {
            TransactionId = transactionId;
            SequenceRangeFirstValue = sequenceRangeFirstValue;
        }

        /// <summary>
        /// Gets the allocated global transaction ID (matches <c>MergeResourcesBeginTransaction</c>'s timestamp * 80000 + uniquifier format).
        /// </summary>
        public long TransactionId { get; }

        /// <summary>
        /// Gets the first uniquifier sequence value reserved for this transaction.
        /// </summary>
        public int SequenceRangeFirstValue { get; }
    }
}
