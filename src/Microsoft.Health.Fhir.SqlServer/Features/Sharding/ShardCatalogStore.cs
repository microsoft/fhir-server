// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Reads and initializes the shard map and dictionaries in the catalog database.
    /// </summary>
    public sealed class ShardCatalogStore : IShardCatalogStore
    {
        private readonly ISqlRetryService _sqlRetryService;
        private readonly ILogger<ShardCatalogStore> _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="ShardCatalogStore"/> class.
        /// </summary>
        /// <param name="sqlRetryService">The retry service of the catalog database.</param>
        /// <param name="logger">The logger.</param>
        public ShardCatalogStore(ISqlRetryService sqlRetryService, ILogger<ShardCatalogStore> logger)
        {
            _sqlRetryService = EnsureArg.IsNotNull(sqlRetryService, nameof(sqlRetryService));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        /// <inheritdoc />
        public async Task<ShardMapSnapshot> ReadShardMapAsync(CancellationToken cancellationToken)
        {
            ShardMapSnapshot result = null;

            using var cmd = new SqlCommand("dbo.GetShardMap") { CommandType = CommandType.StoredProcedure };
            await _sqlRetryService.ExecuteSql(
                cmd,
                async (sql, ct) =>
                {
                    result = null;
                    using SqlDataReader reader = await sql.ExecuteReaderAsync(ct);

                    if (!await reader.ReadAsync(ct))
                    {
                        return;
                    }

                    int version = reader.GetInt32(0);
                    int bucketCount = reader.GetInt16(1);

                    await reader.NextResultAsync(ct);

                    var map = new short[bucketCount];
                    var seen = new bool[bucketCount];
                    int rows = 0;
                    while (await reader.ReadAsync(ct))
                    {
                        int bucket = reader.GetInt16(0);
                        if (bucket < 0 || bucket >= bucketCount || seen[bucket])
                        {
                            throw new InvalidOperationException($"The catalog shard map has an invalid or duplicate bucket {bucket}.");
                        }

                        seen[bucket] = true;
                        map[bucket] = reader.GetInt16(1);
                        rows++;
                    }

                    if (rows != bucketCount)
                    {
                        throw new InvalidOperationException($"The catalog shard map has {rows} buckets; version {version} expects {bucketCount}.");
                    }

                    result = new ShardMapSnapshot(version, map);
                },
                _logger,
                null,
                cancellationToken,
                isReadOnly: false);

            return result;
        }

        /// <inheritdoc />
        public async Task InitializeShardMapAsync(int bucketCount, int shardCount, CancellationToken cancellationToken)
        {
            using var cmd = new SqlCommand("dbo.InitializeShardMap") { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@BucketCount", checked((short)bucketCount));
            cmd.Parameters.AddWithValue("@ShardCount", checked((short)shardCount));
            await cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken);
        }

        /// <inheritdoc />
        public async Task<string> GetDictionariesAsync(CancellationToken cancellationToken)
        {
            using var cmd = new SqlCommand("dbo.GetDictionaries") { CommandType = CommandType.StoredProcedure };
            IReadOnlyList<string> rows = await cmd.ExecuteReaderAsync(_sqlRetryService, reader => reader.IsDBNull(0) ? null : reader.GetString(0), _logger, cancellationToken);
            return rows.Count == 0 ? null : rows[0];
        }

        /// <inheritdoc />
        public async Task EnqueueReplicaRepairAsync(short resourceTypeId, string resourceId, short shardId, string error, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNullOrEmpty(resourceId, nameof(resourceId));

            using var cmd = new SqlCommand("dbo.EnqueueReplicaRepair") { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@ResourceTypeId", resourceTypeId);
            cmd.Parameters.AddWithValue("@ResourceId", resourceId);
            cmd.Parameters.AddWithValue("@ShardId", shardId);
            cmd.Parameters.AddWithValue("@Error", error == null ? DBNull.Value : (error.Length > 1000 ? error[..1000] : error));
            await cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken);
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<ReplicaRepairEntry>> DequeueReplicaRepairsAsync(int count, int leaseSeconds, CancellationToken cancellationToken)
        {
            using var cmd = new SqlCommand("dbo.DequeueReplicaRepairs") { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@Count", count);
            cmd.Parameters.AddWithValue("@LeaseSeconds", leaseSeconds);
            return await cmd.ExecuteReaderAsync(
                _sqlRetryService,
                reader => new ReplicaRepairEntry(reader.GetInt16(0), reader.GetString(1), reader.GetInt16(2), reader.GetInt32(3), DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc)),
                _logger,
                cancellationToken);
        }

        /// <inheritdoc />
        public async Task DeleteReplicaRepairAsync(short resourceTypeId, string resourceId, short shardId, CancellationToken cancellationToken)
        {
            using var cmd = new SqlCommand("dbo.DeleteReplicaRepair") { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@ResourceTypeId", resourceTypeId);
            cmd.Parameters.AddWithValue("@ResourceId", resourceId);
            cmd.Parameters.AddWithValue("@ShardId", shardId);
            await cmd.ExecuteNonQueryAsync(_sqlRetryService, _logger, cancellationToken);
        }

        /// <inheritdoc />
        public async Task<ReplicaRepairStats> GetReplicaRepairStatsAsync(CancellationToken cancellationToken)
        {
            using var cmd = new SqlCommand("dbo.GetReplicaRepairStats") { CommandType = CommandType.StoredProcedure };
            IReadOnlyList<ReplicaRepairStats> rows = await cmd.ExecuteReaderAsync(
                _sqlRetryService,
                reader => new ReplicaRepairStats(
                    reader.GetInt32(0),
                    reader.IsDBNull(1) ? null : DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                    reader.GetInt32(2)),
                _logger,
                cancellationToken,
                isReadOnly: true);
            return rows.Count == 0 ? ReplicaRepairStats.Empty : rows[0];
        }
    }
}
