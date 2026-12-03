// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using EnsureThat;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Features.Partitions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Partitions
{
    /// <summary>Maintains an immutable startup snapshot of SQL partition settings.</summary>
    public sealed class SqlPartitionManager : IPartitionManager
    {
        private readonly FrozenDictionary<string, IPartitionInfo> _partitions;

        /// <summary>Initializes the partition registry.</summary>
        public SqlPartitionManager(IOptions<DatabasePartitioningOptions> options)
        {
            _partitions = EnsureArg.IsNotNull(options?.Value, nameof(options)).Partitions.ToFrozenDictionary(
                p => p.Key,
                p => (IPartitionInfo)new SqlPartitionInfo { Database = p.Value.Database, Id = p.Key },
                StringComparer.Ordinal);
        }

        /// <inheritdoc />
        public bool IsEnabled => _partitions.Count > 0;

        /// <inheritdoc />
        public IReadOnlyCollection<IPartitionInfo> GetPartitions() => _partitions.Values;

        /// <inheritdoc />
        public bool TryGetPartition(string partitionId, out IPartitionInfo partitionInfo) =>
            _partitions.TryGetValue(partitionId, out partitionInfo);
    }
}
