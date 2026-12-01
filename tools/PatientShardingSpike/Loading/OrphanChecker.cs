// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading
{
    /// <summary>A locator or pointer row whose resource is not current on the shard its bucket maps to.</summary>
    internal sealed record OrphanCandidate(string Table, int RowShard, string Type, string Id, short Bucket, string PatientId)
    {
        /// <summary>Gets the shards that hold any version of the resource (empty: an orphan).</summary>
        public IReadOnlyList<int> FoundOn { get; init; } = [];
    }

    /// <summary>Totals for one routing table, and its rows that do not reach their resource.</summary>
    internal sealed record OrphanTableResult(string Table, long Rows, long DeletedTargets, long Unreached, IReadOnlyList<OrphanCandidate> Candidates)
    {
        public IEnumerable<OrphanCandidate> Orphans => Candidates.Where(c => c.FoundOn.Count == 0);

        public IEnumerable<OrphanCandidate> Elsewhere => Candidates.Where(c => c.FoundOn.Count > 0);
    }

    /// <summary>
    /// Set-based orphan check that scales to hundreds of millions of rows: every <c>ResourceLocator</c> and
    /// <c>CompartmentPointer</c> row must reach a current resource on the shard its bucket maps to. Rows are streamed from the
    /// shard that holds them into a temp table on the target shard (no client-side buffering) and joined there; only the rows
    /// that do not reach their resource come back, and those are then looked up on every shard to tell an orphan (on no
    /// shard) from a misplaced resource (on another shard).
    /// </summary>
    internal sealed class OrphanChecker
    {
        public const string Locator = "ResourceLocator";

        public const string Pointer = "CompartmentPointer";

        private const string CreateKeysSql = """
            DROP TABLE IF EXISTS #Routing;
            CREATE TABLE #Routing (
              Tbl tinyint NOT NULL, RowShard smallint NOT NULL,
              ResourceType varchar(64) COLLATE Latin1_General_100_CS_AS NOT NULL,
              ResourceId varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL,
              Bucket smallint NOT NULL,
              PatientId varchar(128) COLLATE Latin1_General_100_CS_AS NULL)
            """;

        // Tbl 0 = locator, 1 = pointer. @Lo/@Hi is the bucket range of the target shard.
        private const string SelectRoutingSql = """
            SELECT CAST(0 AS tinyint) AS Tbl, CAST(@RowShard AS smallint) AS RowShard, rt.Name AS ResourceType, l.ResourceId, l.Bucket, CAST(NULL AS varchar(128)) AS PatientId
            FROM dbo.ResourceLocator l JOIN dbo.ResourceType rt ON rt.ResourceTypeId = l.ResourceTypeId
            WHERE l.Bucket BETWEEN @Lo AND @Hi
            UNION ALL
            SELECT CAST(1 AS tinyint), CAST(@RowShard AS smallint), rt.Name, p.ResourceId, p.HomeBucket, p.PatientId
            FROM dbo.CompartmentPointer p JOIN dbo.ResourceType rt ON rt.ResourceTypeId = p.ResourceTypeId
            WHERE p.HomeBucket BETWEEN @Lo AND @Hi
            """;

        private const string TotalsSql = """
            SELECT k.Tbl, COUNT_BIG(*),
                   SUM(CASE WHEN r.IsDeleted = 1 THEN 1 ELSE 0 END),
                   SUM(CASE WHEN r.ResourceId IS NULL THEN 1 ELSE 0 END)
            FROM #Routing k
            LEFT JOIN dbo.ResourceType rt ON rt.Name = k.ResourceType
            LEFT JOIN dbo.Resource r ON r.ResourceTypeId = rt.ResourceTypeId AND r.ResourceId = k.ResourceId AND r.IsHistory = 0
            GROUP BY k.Tbl
            """;

        private const string UnreachedSql = """
            SELECT TOP (@Max) k.Tbl, k.RowShard, k.ResourceType, k.ResourceId, k.Bucket, k.PatientId
            FROM #Routing k
            LEFT JOIN dbo.ResourceType rt ON rt.Name = k.ResourceType
            LEFT JOIN dbo.Resource r ON r.ResourceTypeId = rt.ResourceTypeId AND r.ResourceId = k.ResourceId AND r.IsHistory = 0
            WHERE r.ResourceId IS NULL
            ORDER BY k.Tbl, k.ResourceType, k.ResourceId, k.PatientId
            """;

        private const string HoldersSql = """
            SELECT DISTINCT k.ResourceType, k.ResourceId
            FROM #Keys k JOIN dbo.ResourceType rt ON rt.Name = k.ResourceType
            JOIN dbo.Resource r ON r.ResourceTypeId = rt.ResourceTypeId AND r.ResourceId = k.ResourceId
            """;

        private readonly string _shardTemplate;
        private readonly int _shardCount;
        private readonly TextWriter _log;

        public OrphanChecker(string shardTemplate, int shardCount, TextWriter log)
        {
            _shardTemplate = shardTemplate ?? throw new ArgumentNullException(nameof(shardTemplate));
            ArgumentOutOfRangeException.ThrowIfLessThan(shardCount, 1);
            _shardCount = shardCount;
            _log = log ?? TextWriter.Null;
        }

        /// <summary>Gets how many target shards are checked at once.</summary>
        public int Parallelism { get; init; } = 4;

        /// <summary>Gets the maximum number of unreached rows read back per target shard.</summary>
        public int MaxCandidatesPerShard { get; init; } = 10_000;

        /// <summary>Gets the inclusive bucket range that the default map assigns to <paramref name="shard"/>.</summary>
        public static (short Lo, short Hi) BucketRange(int shard, int shardCount)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(shard);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(shard, shardCount);

            // shard = bucket * N / B, so the first bucket of shard s is ceil(s * B / N).
            static int First(int s, int n) => (int)((((long)s * PlacementHash.BucketCount) + n - 1) / n);
            return ((short)First(shard, shardCount), (short)(First(shard + 1, shardCount) - 1));
        }

        public async Task<IReadOnlyList<OrphanTableResult>> RunAsync(CancellationToken cancellationToken)
        {
            var totals = new ConcurrentDictionary<int, (long Rows, long Deleted, long Unreached)>();
            var candidates = new ConcurrentBag<OrphanCandidate>();
            await Parallel.ForEachAsync(
                Enumerable.Range(0, _shardCount),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Parallelism), CancellationToken = cancellationToken },
                async (target, ct) =>
                {
                    var started = DateTime.UtcNow;
                    foreach ((int table, long rows, long deleted, long unreached) in await CheckTargetAsync(target, candidates, ct))
                    {
                        totals.AddOrUpdate(table, (rows, deleted, unreached), (_, t) => (t.Rows + rows, t.Deleted + deleted, t.Unreached + unreached));
                    }

                    _log.WriteLine($"  orphan check: shard {target} done in {(DateTime.UtcNow - started).TotalMinutes:F1} min");
                });

            List<OrphanCandidate> located = await LocateAsync(candidates.ToList(), cancellationToken);
            return [Result(0, Locator), Result(1, Pointer)];

            OrphanTableResult Result(int table, string name)
            {
                (long rows, long deleted, long unreached) = totals.GetValueOrDefault(table);
                return new OrphanTableResult(name, rows, deleted, unreached, located.Where(c => c.Table == name).ToList());
            }
        }

        private async Task<List<(int Table, long Rows, long Deleted, long Unreached)>> CheckTargetAsync(int target, ConcurrentBag<OrphanCandidate> candidates, CancellationToken cancellationToken)
        {
            (short lo, short hi) = BucketRange(target, _shardCount);
            await using var connection = new SqlConnection(RoutingBackfill.ShardConnectionString(_shardTemplate, target));
            await connection.OpenAsync(cancellationToken);
            await RoutingBackfill.ExecuteAsync(connection, CreateKeysSql, cancellationToken);

            for (int source = 0; source < _shardCount; source++)
            {
                if (source == target)
                {
                    using SqlCommand local = Command(connection, "INSERT INTO #Routing WITH (TABLOCK) " + SelectRoutingSql, source, lo, hi);
                    await local.ExecuteNonQueryAsync(cancellationToken);
                    continue;
                }

                await using var sourceConnection = new SqlConnection(RoutingBackfill.ShardConnectionString(_shardTemplate, source));
                await sourceConnection.OpenAsync(cancellationToken);
                using SqlCommand select = Command(sourceConnection, SelectRoutingSql, source, lo, hi);
                await using SqlDataReader reader = await select.ExecuteReaderAsync(cancellationToken);
                using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.TableLock, null) { DestinationTableName = "#Routing", BulkCopyTimeout = 0, BatchSize = 100_000, EnableStreaming = true };
                await bulk.WriteToServerAsync(reader, cancellationToken);
            }

            var result = new List<(int, long, long, long)>();
            using (SqlCommand command = Command(connection, TotalsSql))
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    result.Add((reader.GetByte(0), reader.GetInt64(1), Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture)));
                }
            }

            if (result.Any(r => r.Item4 > 0))
            {
                using SqlCommand command = Command(connection, UnreachedSql);
                command.Parameters.AddWithValue("@Max", MaxCandidatesPerShard);
                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    candidates.Add(new OrphanCandidate(
                        reader.GetByte(0) == 0 ? Locator : Pointer,
                        reader.GetInt16(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetInt16(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5)));
                }
            }

            return result;
        }

        /// <summary>Finds every shard that holds any version of each unreached key.</summary>
        private async Task<List<OrphanCandidate>> LocateAsync(List<OrphanCandidate> candidates, CancellationToken cancellationToken)
        {
            if (candidates.Count == 0)
            {
                return candidates;
            }

            var keys = candidates.Select(c => (c.Type, c.Id)).Distinct().ToList();
            var holders = new Dictionary<(string, string), List<int>>();
            for (int shard = 0; shard < _shardCount; shard++)
            {
                await using var connection = new SqlConnection(RoutingBackfill.ShardConnectionString(_shardTemplate, shard));
                await connection.OpenAsync(cancellationToken);
                await RoutingBackfill.ExecuteAsync(connection, "DROP TABLE IF EXISTS #Keys; CREATE TABLE #Keys (ResourceType varchar(64) COLLATE Latin1_General_100_CS_AS NOT NULL, ResourceId varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL)", cancellationToken);
                using (var data = new DataTable { Locale = CultureInfo.InvariantCulture })
                {
                    data.Columns.Add("ResourceType", typeof(string));
                    data.Columns.Add("ResourceId", typeof(string));
                    foreach ((string type, string id) in keys)
                    {
                        data.Rows.Add(type, id);
                    }

                    using var bulk = new SqlBulkCopy(connection) { DestinationTableName = "#Keys", BulkCopyTimeout = 0 };
                    await bulk.WriteToServerAsync(data, cancellationToken);
                }

                using SqlCommand command = Command(connection, HoldersSql);
                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var key = (reader.GetString(0), reader.GetString(1));
                    if (!holders.TryGetValue(key, out List<int> list))
                    {
                        holders[key] = list = [];
                    }

                    list.Add(shard);
                }
            }

            return candidates
                .Select(c => c with { FoundOn = holders.GetValueOrDefault((c.Type, c.Id)) ?? [] })
                .OrderBy(c => c.Table, StringComparer.Ordinal).ThenBy(c => c.Type, StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal).ThenBy(c => c.RowShard)
                .ToList();
        }

        private static SqlCommand Command(SqlConnection connection, string sql, int rowShard = -1, short lo = 0, short hi = 0)
        {
            SqlCommand command = connection.CreateCommand();
#pragma warning disable CA2100 // Constant SQL.
            command.CommandText = sql;
#pragma warning restore CA2100
            command.CommandTimeout = 0;
            if (rowShard >= 0)
            {
                command.Parameters.AddWithValue("@RowShard", rowShard);
                command.Parameters.AddWithValue("@Lo", lo);
                command.Parameters.AddWithValue("@Hi", hi);
            }

            return command;
        }
    }
}
