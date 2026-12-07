// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Checks <c>dbo.Parameters</c> once per database (cached in memory) for the Branch 2 AppLevelTx patch markers
    /// written by <c>docs/sharding-poc/sql/branch-2-app-tx-patch.sql</c>.
    /// </summary>
    internal sealed class AppLevelTxPatchVerifier : IAppLevelTxPatchVerifier
    {
        /// <summary>
        /// The <c>dbo.Parameters.Id</c> marker written by Part 1 (Control DB) of the patch script.
        /// </summary>
        public const string ControlDbMarkerId = "Sharding.AppLevelTxPatch.Control";

        /// <summary>
        /// The <c>dbo.Parameters.Id</c> marker written by Part 2 (Shard DB) of the patch script.
        /// </summary>
        public const string ShardDbMarkerId = "Sharding.AppLevelTxPatch.Shard";

        /// <summary>
        /// Minimum required patch marker version stored in <c>dbo.Parameters.Number</c>.
        /// </summary>
        public const int RequiredPatchVersion = 2;

        private readonly ISqlRetryService _controlSqlRetryService;
        private readonly IShardSqlClientFactory _shardSqlClientFactory;
        private readonly ILogger<AppLevelTxPatchVerifier> _logger;
        private readonly ConcurrentDictionary<int, bool> _verifiedShards = new ConcurrentDictionary<int, bool>();
        private volatile bool _controlDbVerified;

        /// <summary>
        /// Initializes a new instance of the <see cref="AppLevelTxPatchVerifier"/> class.
        /// </summary>
        /// <param name="controlSqlRetryService">The Control DB SQL retry service.</param>
        /// <param name="shardSqlClientFactory">The shard SQL client factory.</param>
        /// <param name="logger">The logger.</param>
        public AppLevelTxPatchVerifier(
            ISqlRetryService controlSqlRetryService,
            IShardSqlClientFactory shardSqlClientFactory,
            ILogger<AppLevelTxPatchVerifier> logger)
        {
            _controlSqlRetryService = EnsureArg.IsNotNull(controlSqlRetryService, nameof(controlSqlRetryService));
            _shardSqlClientFactory = EnsureArg.IsNotNull(shardSqlClientFactory, nameof(shardSqlClientFactory));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        /// <inheritdoc />
        public async Task EnsureControlDbPatchedAsync(CancellationToken cancellationToken)
        {
            if (_controlDbVerified)
            {
                return;
            }

            double? version = await ReadMarkerVersionAsync(_controlSqlRetryService, ControlDbMarkerId, cancellationToken);
            if (!version.HasValue || version.Value < RequiredPatchVersion)
            {
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "AppLevelTx Control DB patch marker '{0}' (version >= {1}) was not found in dbo.Parameters (found: {2}). Apply Part 1 of docs/sharding-poc/sql/branch-2-app-tx-patch.sql to the Control DB, or set {3}:StaticVisibilityBoundary for single-shard search-plan benchmarking.",
                        ControlDbMarkerId,
                        RequiredPatchVersion,
                        version?.ToString(CultureInfo.InvariantCulture) ?? "missing",
                        SqlServerShardingConfiguration.SectionName));
            }

            _controlDbVerified = true;
        }

        /// <inheritdoc />
        public async Task EnsureShardPatchedAsync(int shardId, CancellationToken cancellationToken)
        {
            EnsureArg.IsGte(shardId, 0, nameof(shardId));

            if (_verifiedShards.ContainsKey(shardId))
            {
                return;
            }

            ISqlRetryService shardRetryService = _shardSqlClientFactory.GetSqlRetryService(shardId);
            double? version = await ReadMarkerVersionAsync(shardRetryService, ShardDbMarkerId, cancellationToken);
            if (!version.HasValue || version.Value < RequiredPatchVersion)
            {
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "AppLevelTx Shard DB patch marker '{0}' (version >= {1}) was not found in dbo.Parameters on shard {2} (found: {3}). Apply Part 2 of docs/sharding-poc/sql/branch-2-app-tx-patch.sql to every shard DB before using AppLevelTx.",
                        ShardDbMarkerId,
                        RequiredPatchVersion,
                        shardId,
                        version?.ToString(CultureInfo.InvariantCulture) ?? "missing"));
            }

            _verifiedShards[shardId] = true;
        }

        private async Task<double?> ReadMarkerVersionAsync(ISqlRetryService sqlRetryService, string markerId, CancellationToken cancellationToken)
        {
            double? markerVersion = null;

            await sqlRetryService.ExecuteSql(
                async (connection, ct, _) =>
                {
                    markerVersion = null;

                    await using var cmd = connection.CreateCommand();
                    cmd.CommandText = "SELECT Number FROM dbo.Parameters WHERE Id = @MarkerId";
                    cmd.CommandType = CommandType.Text;
                    cmd.Parameters.Add(new SqlParameter("@MarkerId", SqlDbType.VarChar, 100) { Value = markerId });

                    object result = await cmd.ExecuteScalarAsync(ct);
                    if (result != null && result != DBNull.Value)
                    {
                        markerVersion = Convert.ToDouble(result, CultureInfo.InvariantCulture);
                    }
                },
                _logger,
                cancellationToken);

            return markerVersion;
        }
    }
}
