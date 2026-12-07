// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Executes shard-side finalization (<c>dbo.FinalizeGlobalTransaction</c>) for a committed or aborted
    /// application-level global transaction.
    /// </summary>
    public interface IShardTransactionFinalizer
    {
        /// <summary>
        /// Finalizes <paramref name="transactionId"/> on <paramref name="shardId"/>.
        /// When <paramref name="committed"/> is <c>true</c>, older <c>IsHistory = 0</c> rows and their search parameters
        /// are transitioned to history; when <c>false</c>, newly written rows and their search parameters are deleted.
        /// </summary>
        /// <param name="shardId">The zero-based shard identifier.</param>
        /// <param name="transactionId">The global transaction ID.</param>
        /// <param name="committed"><c>true</c> for commit cleanup; <c>false</c> for abort compensation.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        Task FinalizeShardTransactionAsync(int shardId, long transactionId, bool committed, CancellationToken cancellationToken);
    }
}
