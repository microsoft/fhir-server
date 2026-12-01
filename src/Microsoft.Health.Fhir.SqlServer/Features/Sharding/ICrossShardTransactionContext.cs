// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Exposes the cross-shard transaction of the current request, such as a sequential transaction bundle.
    /// </summary>
    internal interface ICrossShardTransactionContext
    {
        /// <summary>
        /// Gets the open transaction, or <c>null</c> outside one.
        /// </summary>
        ICrossShardTransaction Current { get; }
    }
}
