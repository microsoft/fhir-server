// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Replica repair backlog statistics.
    /// </summary>
    /// <param name="Backlog">The number of pending entries.</param>
    /// <param name="OldestEnqueueDate">When the oldest entry was enqueued (UTC), or <c>null</c> when the backlog is empty.</param>
    /// <param name="MaxAttempts">The highest attempt count of a pending entry.</param>
    public sealed record ReplicaRepairStats(int Backlog, DateTime? OldestEnqueueDate, int MaxAttempts)
    {
        /// <summary>
        /// Gets empty statistics.
        /// </summary>
        public static ReplicaRepairStats Empty { get; } = new(0, null, 0);
    }
}
