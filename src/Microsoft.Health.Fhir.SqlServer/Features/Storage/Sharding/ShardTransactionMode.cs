// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Selects how multi-shard write batches are coordinated across SQL Server shards.
    /// </summary>
    public enum ShardTransactionMode
    {
        /// <summary>
        /// Each touched shard executes its own local write independently in parallel with no cross-shard transaction (Branch 0).
        /// </summary>
        None = 0,

        /// <summary>
        /// Multi-shard write batches run sequentially inside a .NET <see cref="System.Transactions.TransactionScope"/>
        /// using Azure SQL Elastic Transactions (2PC). Single-shard batches bypass distributed transaction promotion (Branch 1).
        /// </summary>
        Elastic2PC = 1,
    }
}
