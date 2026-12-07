// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Selects the cross-shard transaction coordination strategy when SQL Server sharding is enabled.
    /// </summary>
    public enum ShardTransactionMode
    {
        /// <summary>
        /// Each shard executes its local transaction independently in parallel with no cross-shard coordination (Branch 0 default).
        /// </summary>
        None = 0,

        /// <summary>
        /// Application-level global transaction IDs with a Control DB visibility watermark and lock-free parallel shard writes (Branch 2).
        /// </summary>
        AppLevelTx = 1,
    }
}
