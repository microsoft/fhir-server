// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace Microsoft.Health.JobManagement
{
    /// <summary>Provides the partitions and isolated database context used by background jobs.</summary>
    public interface IJobPartitionProvider
    {
        /// <summary>Gets the ordered partitions to poll. A null identifier denotes an unpartitioned service.</summary>
        IReadOnlyList<string> PartitionIds { get; }

        /// <summary>Establishes a partition context until the returned scope is disposed.</summary>
        IDisposable BeginScope(string partitionId);
    }
}
