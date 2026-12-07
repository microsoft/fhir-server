// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Features.Partitions;
using Microsoft.Health.Fhir.SqlServer.Features.Caching;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    /// <summary>
    /// Caches each partition's skewed search parameters, reloaded every <see cref="FhirSqlServerConfiguration.QueryPlanReuseCheckerRefreshPeriod"/>
    /// seconds. Loads nothing while <see cref="FhirSqlServerConfiguration.EnableQueryPlanReuseChecker"/> is off.
    /// </summary>
    /// <remarks>
    /// The statistics procedure reads every statistic's histogram, so it can take seconds. The cache therefore refreshes
    /// in the background: searches keep using the current list while it reloads, and a failed load keeps it until the
    /// next attempt. Until a partition's first load succeeds, searches see no list and reuse query plans.
    /// </remarks>
    internal sealed class SkewedSearchParameterCache : SqlPartitionCache<SkewedSearchParameters>
    {
        private static readonly Regex StatNamePattern = new(@"^ST_.*_WHERE_ResourceTypeId_(\d+)_SearchParamId_(\d+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly FhirSqlServerConfiguration _configuration;
        private readonly int _commandTimeoutSeconds;
        private readonly ILogger<SkewedSearchParameterCache> _logger;

        public SkewedSearchParameterCache(
            ISqlConnectionBuilder connectionBuilder,
            FhirSqlServerConfiguration configuration,
            IOptions<SqlServerDataStoreConfiguration> sqlServerDataStoreConfiguration,
            ILogger<SkewedSearchParameterCache> logger,
            TimeProvider timeProvider = null)
            : base(connectionBuilder, logger, TimeSpan.FromSeconds(EnsureArg.IsNotNull(configuration, nameof(configuration)).QueryPlanReuseCheckerRefreshPeriod), timeProvider, refreshInBackground: true)
        {
            _configuration = configuration;
            _commandTimeoutSeconds = (int)EnsureArg.IsNotNull(sqlServerDataStoreConfiguration?.Value, nameof(sqlServerDataStoreConfiguration)).CommandTimeout.TotalSeconds;
            _logger = logger;
        }

        /// <summary>
        /// Gets the IDs of the search parameters whose statistic (<c>ST_&lt;column&gt;_WHERE_ResourceTypeId_&lt;id&gt;_SearchParamId_&lt;id&gt;</c>)
        /// has a skew above the threshold.
        /// </summary>
        /// <param name="stats">The statistic names and skews from <c>dbo.GetResourceSearchParamStatsProperties</c>.</param>
        /// <param name="skewThreshold">The skew above which a search parameter is skewed.</param>
        /// <returns>The distinct search parameter IDs.</returns>
        internal static IReadOnlyCollection<short> GetSkewedSearchParamIds(IEnumerable<(string StatName, double? Skew)> stats, double skewThreshold) =>
            stats
                .Where(stat => stat.Skew > skewThreshold)
                .Select(stat => StatNamePattern.Match(stat.StatName))
                .Where(match => match.Success)
                .Select(match => short.Parse(match.Groups[2].Value))
                .ToHashSet();

        /// <inheritdoc />
        protected override async ValueTask<SkewedSearchParameters> GetRemoteDataAsync(IPartitionInfo partition, bool async, CancellationToken cancellationToken)
        {
            if (!_configuration.EnableQueryPlanReuseChecker)
            {
                return SkewedSearchParameters.None;
            }

            IReadOnlyList<(string StatName, double? Skew)> stats = await QueryAsync<(string StatName, double? Skew)>(
                partition,
#pragma warning disable CA2100 // The procedure name is quoted by SqlObjectNameFormatter.
                names => new SqlCommand(names.GetStoredProcedureName("dbo.GetResourceSearchParamStatsProperties"))
                {
                    CommandType = CommandType.StoredProcedure,
                    CommandTimeout = _commandTimeoutSeconds,
                },
#pragma warning restore CA2100
                reader => (reader.GetString(0), reader.IsDBNull(2) ? null : Convert.ToDouble(reader.GetValue(2))),
                async,
                cancellationToken);

            IReadOnlyCollection<short> searchParamIds = GetSkewedSearchParamIds(stats, _configuration.QueryPlanReuseCheckerSkewThreshold);
            if (searchParamIds.Count == 0)
            {
                return SkewedSearchParameters.None;
            }

            IReadOnlyList<string> urls = await QueryAsync(
                partition,
#pragma warning disable CA2100 // Only a quoted object name and parsed numeric IDs are interpolated.
                names => new SqlCommand($"SELECT Uri FROM {names.GetObjectName("dbo.SearchParam")} WHERE SearchParamId IN ({string.Join(",", searchParamIds)})"),
#pragma warning restore CA2100
                reader => reader.GetString(0),
                async,
                cancellationToken);

            _logger.LogInformation("Found {Count} skewed search parameters in partition '{PartitionId}'. Their query plans aren't reused.", urls.Count, partition?.Id);
            return new SkewedSearchParameters(urls);
        }
    }
}
