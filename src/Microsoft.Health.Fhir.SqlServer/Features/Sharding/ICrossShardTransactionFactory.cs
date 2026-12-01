// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Starts cross-shard transactions.
    /// </summary>
    internal interface ICrossShardTransactionFactory
    {
        /// <summary>
        /// Starts a transaction. No database is enlisted until it is first written.
        /// </summary>
        /// <returns>The transaction.</returns>
        ICrossShardTransaction Begin();
    }
}
