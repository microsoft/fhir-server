// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Controls how per-shard write operations execute inside an ambient Elastic 2PC
    /// <see cref="System.Transactions.TransactionScope"/>.
    /// </summary>
    public enum Elastic2PCShardExecutionMode
    {
        /// <summary>
        /// Execute each shard sequentially in ascending shard-ID order inside the root
        /// <see cref="System.Transactions.TransactionScope"/>.
        /// </summary>
        Sequential = 0,

        /// <summary>
        /// Execute shard merges concurrently using
        /// <see cref="System.Transactions.Transaction.DependentClone(System.Transactions.DependentCloneOption)"/>
        /// with <see cref="System.Transactions.DependentCloneOption.BlockCommitUntilComplete"/>.
        /// </summary>
        Parallel = 1,
    }
}
