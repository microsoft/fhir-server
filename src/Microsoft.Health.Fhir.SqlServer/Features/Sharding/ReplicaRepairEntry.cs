// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// A leased replica repair.
    /// </summary>
    /// <param name="ResourceTypeId">The resource type id.</param>
    /// <param name="ResourceId">The resource id.</param>
    /// <param name="ShardId">The shard whose copy must be re-applied.</param>
    /// <param name="Attempts">The number of attempts, including this one.</param>
    /// <param name="EnqueueDate">When the entry was first enqueued (UTC).</param>
    public sealed record ReplicaRepairEntry(short ResourceTypeId, string ResourceId, short ShardId, int Attempts, DateTime EnqueueDate);
}
