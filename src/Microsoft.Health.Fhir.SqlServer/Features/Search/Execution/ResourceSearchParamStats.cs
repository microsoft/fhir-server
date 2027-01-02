// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution
{
    /// <summary>
    /// Creates the filtered statistics a search needs and remembers which ones exist, so each is created once per process.
    /// </summary>
    internal sealed class ResourceSearchParamStats
    {
        private static readonly object Locker = new object();
        private static CachedParameter<SqlServerSearchService> _referenceResourceTypeFilteredStats;

        private readonly ConcurrentDictionary<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId), bool> _stats = new();

        public ResourceSearchParamStats(ISqlRetryService sqlRetryService, ILogger<SqlServerSearchService> logger, CancellationToken cancel)
        {
            lock (Locker)
            {
                // Off unless an operator adds a row to the Parameters table with this Id enabled.
                _referenceResourceTypeFilteredStats ??= new CachedParameter<SqlServerSearchService>(SqlServerSearchService.ReferenceResourceTypeFilteredStatsParameterId, 0, logger);
            }

            Init(sqlRetryService, logger, cancel).Wait(cancel);
        }

        /// <summary>
        /// Forces the next read of the reference-resource-type filtered statistics feature flag to re-query the Parameters table.
        /// </summary>
        internal static void ResetReferenceResourceTypeFilter()
        {
            _referenceResourceTypeFilteredStats?.Reset();
        }

        public ICollection<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)> GetStatsFromCache()
        {
            return _stats.Keys;
        }

        public Task Create(SearchStatisticKey key, ISqlRetryService sqlRetryService, ILogger<SqlServerSearchService> logger, CancellationToken cancel) =>
            Create(key.TableName, key.ColumnName, key.ResourceTypeId, key.SearchParamId, key.ReferenceResourceTypeId, sqlRetryService, logger, cancel);

        private async Task Create(string tableName, string columnName, short resourceTypeId, short searchParamId, short? referenceResourceTypeId, ISqlRetryService sqlRetryService, ILogger<SqlServerSearchService> logger, CancellationToken cancel)
        {
            // The 3-column reference-type filtered stat (which additionally filters on ReferenceResourceTypeId)
            // is gated behind a feature flag that is OFF by default. When disabled, fall back to the broader
            // 2-column filtered stat (ResourceTypeId + SearchParamId) so reference searches still get a stat.
            if (referenceResourceTypeId.HasValue && !_referenceResourceTypeFilteredStats.IsEnabled(sqlRetryService))
            {
                referenceResourceTypeId = null;
            }

            if (_stats.ContainsKey((tableName, columnName, resourceTypeId, searchParamId, referenceResourceTypeId)))
            {
                logger.LogInformation("ResourceSearchParamStats.FoundInCache Table={Table} Column={Column} Type={ResourceType} Param={SearchParam} RefType={ReferenceResourceType}", tableName, columnName, resourceTypeId, searchParamId, referenceResourceTypeId);
                return;
            }

            try
            {
                using var cmd = new SqlCommand() { CommandText = "dbo.CreateResourceSearchParamStats", CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("@Table", tableName[4..]); // remove dbo.
                cmd.Parameters.AddWithValue("@Column", columnName);
                cmd.Parameters.AddWithValue("@ResourceTypeId", resourceTypeId);
                cmd.Parameters.AddWithValue("@SearchParamId", searchParamId);
                cmd.Parameters.AddWithValue("@ReferenceResourceTypeId", (object)referenceResourceTypeId ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync(sqlRetryService, logger, cancel);

                _stats.TryAdd((tableName, columnName, resourceTypeId, searchParamId, referenceResourceTypeId), true);

                logger.LogInformation("ResourceSearchParamStats.CreateStats.Completed Table={Table} Column={Column} Type={ResourceType} Param={SearchParam} RefType={ReferenceResourceType}", tableName, columnName, resourceTypeId, searchParamId, referenceResourceTypeId);
            }
            catch (SqlException ex)
            {
                logger.LogWarning(ex, "ResourceSearchParamStats.CreateStats: Exception={Exception}", ex.Message);
            }
        }

        private async Task Init(ISqlRetryService sqlRetryService, ILogger<SqlServerSearchService> logger, CancellationToken cancel)
        {
            try
            {
                var stats = await GetStatsFromDatabase(sqlRetryService, logger, cancel);

                foreach (var stat in stats)
                {
                    _stats.TryAdd(stat, true);
                }

                logger.LogInformation("ResourceSearchParamStats.Init: Stats={Stats}", stats.Count);
            }
            catch (SqlException ex)
            {
                logger.LogWarning(ex, "ResourceSearchParamStats.Init: Exception={Exception}", ex.Message);
            }
        }

        internal static async Task<IReadOnlyList<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)>> GetStatsFromDatabase(ISqlRetryService sqlRetryService, ILogger<SqlServerSearchService> logger, CancellationToken cancel)
        {
            using var cmd = new SqlCommand() { CommandText = "dbo.GetResourceSearchParamStats", CommandType = CommandType.StoredProcedure };
            return await cmd.ExecuteReaderAsync(
                            sqlRetryService,
                            (reader) =>
                            {
                                // ST_Code_WHERE_ResourceTypeId_28_SearchParamId_202
                                // ST_ReferenceResourceId_WHERE_ResourceTypeId_40_SearchParamId_1219_ReferenceResourceTypeId_2
                                var table = reader.GetString(0);
                                var stats = reader.GetString(1);
                                var split = stats.Split("_");
                                var column = split[1];
                                var resourceTypeId = short.Parse(split[4]);
                                var searchParamId = short.Parse(split[6]);
                                short? referenceResourceTypeId = split.Length > 8 ? short.Parse(split[8]) : null;
                                return ("dbo." + table, column, resourceTypeId, searchParamId, referenceResourceTypeId);
                            },
                            logger,
                            cancel);
        }
    }
}
