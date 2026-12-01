// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// How a transaction bundle that writes to more than one database commits (ADR 2611 section 5).
    /// </summary>
    public enum CrossShardTransactionMode
    {
        /// <summary>
        /// A distributed transaction over the shard databases (Azure SQL elastic transactions).
        /// </summary>
        Elastic,

        /// <summary>
        /// Transaction bundles that write to more than one database are rejected.
        /// </summary>
        Disabled,
    }
}
