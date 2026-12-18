// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Collections.Generic;
using EnsureThat;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    /// <summary>
    /// The SQL statistics that already exist on one partition's search parameter tables, so searches don't create them again.
    /// </summary>
    /// <remarks>
    /// Loaded once per partition and never reloaded; searches add the statistics they create, so the set is thread-safe.
    /// </remarks>
    internal sealed class ExistingResourceSearchParamStats
    {
        private readonly ConcurrentDictionary<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId), byte> _stats = new();

        public ExistingResourceSearchParamStats(IEnumerable<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)> stats)
        {
            foreach (var stat in EnsureArg.IsNotNull(stats, nameof(stats)))
            {
                Add(stat);
            }
        }

        /// <summary>
        /// Gets a snapshot of the statistics.
        /// </summary>
        public IReadOnlyCollection<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)> Stats => [.. _stats.Keys];

        public bool Contains((string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId) stat) => _stats.ContainsKey(stat);

        public void Add((string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId) stat) => _stats.TryAdd(stat, 0);
    }
}
