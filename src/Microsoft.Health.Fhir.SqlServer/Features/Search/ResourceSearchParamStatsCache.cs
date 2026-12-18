// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Features.Partitions;
using Microsoft.Health.Fhir.SqlServer.Features.Caching;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    /// <summary>
    /// Caches which SQL statistics already exist in each partition's database. Loaded once per partition; searches
    /// add the statistics they create.
    /// </summary>
    internal sealed class ResourceSearchParamStatsCache : SqlPartitionCache<ExistingResourceSearchParamStats>
    {
        public ResourceSearchParamStatsCache(ISqlConnectionBuilder connectionBuilder, ILogger<ResourceSearchParamStatsCache> logger, IOptions<SqlServerDataStoreConfiguration> sqlServerDataStoreConfiguration = null)
            : base(connectionBuilder, sqlServerDataStoreConfiguration, logger)
        {
        }

        /// <summary>
        /// Reads a row of <c>dbo.GetResourceSearchParamStats</c>, parsing the statistic name, for example
        /// <c>ST_Code_WHERE_ResourceTypeId_28_SearchParamId_202</c> or
        /// <c>ST_ReferenceResourceId_WHERE_ResourceTypeId_40_SearchParamId_1219_ReferenceResourceTypeId_2</c>.
        /// </summary>
        /// <param name="reader">The reader, positioned on a row.</param>
        /// <returns>The statistic.</returns>
        internal static (string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId) ReadStat(SqlDataReader reader)
        {
            string table = reader.GetString(0);
            string[] split = reader.GetString(1).Split("_");
            short? referenceResourceTypeId = split.Length > 8 ? short.Parse(split[8]) : null;
            return ("dbo." + table, split[1], short.Parse(split[4]), short.Parse(split[6]), referenceResourceTypeId);
        }

        /// <inheritdoc />
        protected override async ValueTask<ExistingResourceSearchParamStats> GetRemoteDataAsync(IPartitionInfo partition, bool async, CancellationToken cancellationToken)
        {
            IReadOnlyList<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)> stats = await QueryAsync(
                partition,
#pragma warning disable CA2100 // The procedure name is quoted by SqlObjectNameFormatter.
                names => new SqlCommand(names.GetStoredProcedureName("dbo.GetResourceSearchParamStats")) { CommandType = CommandType.StoredProcedure },
#pragma warning restore CA2100
                ReadStat,
                async,
                cancellationToken);

            return new ExistingResourceSearchParamStats(stats);
        }
    }
}
