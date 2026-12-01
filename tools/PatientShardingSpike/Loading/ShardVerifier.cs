// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Partitioning;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading
{
    /// <summary>Outcome of verifying one database.</summary>
    internal sealed record VerifyResult(string Target, int Problems, IReadOnlyList<string> Lines);

    /// <summary>
    /// Compares what the server wrote (sharded <c>$import</c> or the baseline) with what the partitioner predicts from the same
    /// input (<c>partition --routing-only</c>): per-type current resource counts, <c>Resource.BucketId</c> versus the shard,
    /// and an exact diff of <c>ResourceLocator</c> and <c>CompartmentPointer</c> rows. Run it before <c>_postload</c> changes.
    /// </summary>
    internal sealed class ShardVerifier
    {
        private const string CountsSql = """
            SELECT rt.Name, CASE WHEN r.BucketId IS NULL THEN -1 ELSE r.BucketId * @ShardCount / @BucketCount END, COUNT_BIG(*)
            FROM dbo.Resource r JOIN dbo.ResourceType rt ON rt.ResourceTypeId = r.ResourceTypeId
            WHERE r.IsHistory = 0 AND r.IsDeleted = 0
            GROUP BY rt.Name, CASE WHEN r.BucketId IS NULL THEN -1 ELSE r.BucketId * @ShardCount / @BucketCount END
            """;

        private const string LocatorDiffSql = """
            SELECT
              (SELECT COUNT_BIG(*) FROM (SELECT ResourceType, ResourceId, Bucket FROM #ExpectedLocator
                EXCEPT SELECT rt.Name, l.ResourceId, l.Bucket FROM dbo.ResourceLocator l JOIN dbo.ResourceType rt ON rt.ResourceTypeId = l.ResourceTypeId) m),
              (SELECT COUNT_BIG(*) FROM (SELECT rt.Name, l.ResourceId, l.Bucket FROM dbo.ResourceLocator l JOIN dbo.ResourceType rt ON rt.ResourceTypeId = l.ResourceTypeId
                EXCEPT SELECT ResourceType, ResourceId, Bucket FROM #ExpectedLocator) e)
            """;

        // Expected pointers follow the bucket-granularity contract (skipped only when hash(PatientId) is the home bucket).
        // Pointers ⊇ memberships: a missing pointer is a failure; a spare one is allowed (pointer adds precede the resource
        // write and are compensated later), split by age against the grace period.
        private const string PointerDiffSql = """
            SELECT COUNT_BIG(*), CAST(0 AS bigint) FROM (SELECT PatientId, ResourceType, ResourceId, HomeBucket FROM #ExpectedPointer
              EXCEPT SELECT p.PatientId, rt.Name, p.ResourceId, p.HomeBucket FROM dbo.CompartmentPointer p JOIN dbo.ResourceType rt ON rt.ResourceTypeId = p.ResourceTypeId) m
            """;

        private const string SparePointerSql = """
            SELECT TOP (@Max) p.PatientId, rt.Name, p.ResourceId, p.HomeBucket, {0}, getUTCdate()
            FROM dbo.CompartmentPointer p JOIN dbo.ResourceType rt ON rt.ResourceTypeId = p.ResourceTypeId
            WHERE NOT EXISTS (SELECT 1 FROM #ExpectedPointer e WHERE e.PatientId = p.PatientId AND e.ResourceType = rt.Name AND e.ResourceId = p.ResourceId AND e.HomeBucket = p.HomeBucket)
            """;

        private const string SpareCountSql = """
            SELECT COUNT_BIG(*), SUM(CASE WHEN {0} >= dateadd(second, -@GraceSeconds, getUTCdate()) THEN 1 ELSE 0 END)
            FROM dbo.CompartmentPointer p JOIN dbo.ResourceType rt ON rt.ResourceTypeId = p.ResourceTypeId
            WHERE NOT EXISTS (SELECT 1 FROM #ExpectedPointer e WHERE e.PatientId = p.PatientId AND e.ResourceType = rt.Name AND e.ResourceId = p.ResourceId AND e.HomeBucket = p.HomeBucket)
            """;

        private const int SampleRows = 20;

        private readonly IFileStore _partitioned;
        private readonly TextWriter _log;

        public ShardVerifier(IFileStore partitioned, TextWriter log)
        {
            _partitioned = partitioned ?? throw new ArgumentNullException(nameof(partitioned));
            _log = log ?? TextWriter.Null;
        }

        /// <summary>Gets how long a spare pointer (one the partitioner does not predict) is expected to live before cleanup.</summary>
        public TimeSpan PointerGrace { get; init; } = TimeSpan.FromHours(1);

        /// <summary>Reads and merges every <c>_manifests/partition-*.json</c> (one per copy range).</summary>
        public async Task<IReadOnlyList<PartitionManifest>> ReadManifestsAsync(CancellationToken cancellationToken)
        {
            var manifests = new List<PartitionManifest>();
            await foreach (StoredFile file in _partitioned.ListAsync("_manifests", cancellationToken))
            {
                if (file.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    await using Stream stream = await _partitioned.OpenReadAsync(file.Name, cancellationToken);
                    manifests.Add(await JsonSerializer.DeserializeAsync<PartitionManifest>(stream, PartitionManifest.SerializerOptions, cancellationToken));
                }
            }

            if (manifests.Count == 0)
            {
                throw new InvalidOperationException("No _manifests/partition-*.json found; run partition (--routing-only is enough) on the same input first.");
            }

            if (manifests.Select(m => m.ShardCount).Distinct().Count() > 1)
            {
                throw new InvalidOperationException("Manifests were written with different shard counts.");
            }

            return manifests;
        }

        /// <summary>Expected current resources per type for a target: its shard folder plus every replicated type, or everything for the baseline.</summary>
        public static Dictionary<string, long> ExpectedTypes(IEnumerable<PartitionManifest> manifests, string target)
        {
            var expected = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (PartitionManifest manifest in manifests)
            {
                foreach ((string name, TargetManifest folder) in manifest.Targets)
                {
                    bool include = string.Equals(name, Partitioner.SharedFolder, StringComparison.Ordinal)
                        || (string.Equals(target, ImportRunner.Baseline, StringComparison.Ordinal) ? name.StartsWith("shard-", StringComparison.Ordinal) : string.Equals(name, target, StringComparison.Ordinal));
                    if (!include)
                    {
                        continue;
                    }

                    foreach ((string type, TypeManifest counts) in folder.Types)
                    {
                        expected[type] = expected.GetValueOrDefault(type) + counts.Resources;
                    }
                }
            }

            return expected;
        }

        public async Task<VerifyResult> VerifyShardAsync(string connectionString, int shard, IReadOnlyList<PartitionManifest> manifests, CancellationToken cancellationToken)
        {
            int shardCount = manifests[0].ShardCount;
            string target = Partitioner.ShardFolder(shard);
            var lines = new List<string>();
            int problems = 0;

            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await RoutingBackfill.RequireObjectsAsync(connection, ["dbo.ResourceLocator", "dbo.CompartmentPointer"], cancellationToken);

            List<(string Type, int Shard, long Count)> actual = await ReadCountsAsync(connection, shardCount, cancellationToken);
            problems += CompareCounts(ExpectedTypes(manifests, target), actual, lines);

            long nullBucket = actual.Where(a => a.Shard < 0).Sum(a => a.Count);
            long misplaced = actual.Where(a => a.Shard >= 0 && a.Shard != shard && !PlacementRules.ReplicatedTypes.Contains(a.Type)).Sum(a => a.Count);
            lines.Add($"Resource.BucketId: {nullBucket:N0} null, {misplaced:N0} non-replicated rows whose bucket maps to another shard.");
            problems += (nullBucket > 0 ? 1 : 0) + (misplaced > 0 ? 1 : 0);

            // Exact routing diff against the partitioner's TSVs for this shard.
            string folder = FileStore.Combine(target, Partitioner.RoutingFolder);
            var stager = new RoutingBackfill(_partitioned, TextWriter.Null);
            await RoutingBackfill.ExecuteAsync(connection, RoutingBackfill.CreateStageSql("#ExpectedLocator", isLocator: true), cancellationToken);
            await RoutingBackfill.ExecuteAsync(connection, RoutingBackfill.CreateStageSql("#ExpectedPointer", isLocator: false), cancellationToken);
            long expectedLocators = 0;
            long expectedPointers = 0;
            await foreach (StoredFile file in _partitioned.ListAsync(folder, cancellationToken))
            {
                string name = file.Name[(file.Name.LastIndexOf('/', StringComparison.Ordinal) + 1)..];
                if (name.StartsWith(Partitioner.LocatorTable + "-", StringComparison.Ordinal))
                {
                    expectedLocators += await stager.StageAsync(connection, file.Name, isLocator: true, "#ExpectedLocator", cancellationToken);
                }
                else if (name.StartsWith(Partitioner.PointerTable + "-", StringComparison.Ordinal))
                {
                    expectedPointers += await stager.StageAsync(connection, file.Name, isLocator: false, "#ExpectedPointer", cancellationToken);
                }
            }

            (long missingLocators, long extraLocators) = await ReadPairAsync(connection, LocatorDiffSql, cancellationToken);
            lines.Add($"ResourceLocator: expected {expectedLocators:N0}, missing {missingLocators:N0}, unexpected {extraLocators:N0}.");
            problems += (missingLocators > 0 ? 1 : 0) + (extraLocators > 0 ? 1 : 0);

            problems += await DiffPointersAsync(connection, expectedPointers, lines, cancellationToken);

            return new VerifyResult(target, problems, lines);
        }

        public static async Task<VerifyResult> VerifyBaselineAsync(string connectionString, IReadOnlyList<PartitionManifest> manifests, CancellationToken cancellationToken)
        {
            var lines = new List<string>();
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            List<(string Type, int Shard, long Count)> actual = await ReadCountsAsync(connection, manifests[0].ShardCount, cancellationToken);
            int problems = CompareCounts(ExpectedTypes(manifests, ImportRunner.Baseline), actual, lines);
            return new VerifyResult(ImportRunner.Baseline, problems, lines);
        }

        public void Print(VerifyResult result)
        {
            _log.WriteLine($"{result.Target}: {(result.Problems == 0 ? "OK" : $"{result.Problems} problem(s)")}");
            foreach (string line in result.Lines)
            {
                _log.WriteLine("  " + line);
            }
        }

        internal static int CompareCounts(Dictionary<string, long> expected, List<(string Type, int Shard, long Count)> actual, List<string> lines)
        {
            Dictionary<string, long> byType = actual.GroupBy(a => a.Type, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Sum(a => a.Count), StringComparer.Ordinal);
            int problems = 0;
            foreach (string type in expected.Keys.Union(byType.Keys).OrderBy(t => t, StringComparer.Ordinal))
            {
                long e = expected.GetValueOrDefault(type);
                long a = byType.GetValueOrDefault(type);
                if (e != a)
                {
                    problems++;
                    lines.Add($"{type}: expected {e:N0}, found {a:N0} ({a - e:+#,0;-#,0}).");
                }
            }

            lines.Add($"Resources: expected {expected.Values.Sum():N0}, found {byType.Values.Sum():N0} across {byType.Count} types; {problems} type(s) differ.");
            return problems;
        }

        internal static async Task<List<(string Type, int Shard, long Count)>> ReadCountsAsync(SqlConnection connection, int shardCount, CancellationToken cancellationToken)
        {
            using SqlCommand command = connection.CreateCommand();
            command.CommandText = CountsSql;
            command.CommandTimeout = 0;
            command.Parameters.AddWithValue("@ShardCount", shardCount);
            command.Parameters.AddWithValue("@BucketCount", PlacementHash.BucketCount);
            var rows = new List<(string, int, long)>();
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((reader.GetString(0), Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture), reader.GetInt64(2)));
            }

            return rows;
        }

        private async Task<int> DiffPointersAsync(SqlConnection connection, long expectedPointers, List<string> lines, CancellationToken cancellationToken)
        {
            (long missing, _) = await ReadPairAsync(connection, PointerDiffSql, cancellationToken);
            bool hasLastWrite = (await ReadPairAsync(connection, "SELECT CAST(CASE WHEN col_length('dbo.CompartmentPointer','LastWriteDate') IS NULL THEN 0 ELSE 1 END AS bigint), CAST(0 AS bigint)", cancellationToken)).First == 1;
            string lastWrite = hasLastWrite ? "p.LastWriteDate" : "CAST(NULL AS datetime)";
            (long spare, long young) = await ReadPairAsync(connection, string.Format(CultureInfo.InvariantCulture, SpareCountSql, lastWrite), cancellationToken, ("@GraceSeconds", (long)PointerGrace.TotalSeconds));
            lines.Add($"CompartmentPointer: expected {expectedPointers:N0}, missing {missing:N0}; spare (allowed) {spare:N0}: {young:N0} younger than the {PointerGrace.TotalMinutes:F0} min grace, {spare - young:N0} older (the watchdog should remove them; not a failure).");
            if (spare > 0)
            {
                using SqlCommand command = connection.CreateCommand();
#pragma warning disable CA2100 // SQL text is a constant of this class.
                command.CommandText = string.Format(CultureInfo.InvariantCulture, SparePointerSql, lastWrite);
#pragma warning restore CA2100
                command.CommandTimeout = 0;
                command.Parameters.AddWithValue("@Max", SampleRows);
                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    string written = reader.IsDBNull(4) ? "(no LastWriteDate)" : reader.GetDateTime(4).ToString("u", CultureInfo.InvariantCulture);
                    string age = reader.IsDBNull(4) ? string.Empty : $", age {(reader.GetDateTime(5) - reader.GetDateTime(4)).TotalMinutes:F0} min";
                    lines.Add($"    spare {reader.GetString(0)} {reader.GetString(1)} {reader.GetString(2)} {reader.GetInt16(3)} written {written}{age}");
                }
            }

            return missing > 0 ? 1 : 0;
        }

        private static async Task<(long First, long Second)> ReadPairAsync(SqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
        {
            using SqlCommand command = connection.CreateCommand();
#pragma warning disable CA2100 // SQL text is a constant of this class.
            command.CommandText = sql;
#pragma warning restore CA2100
            command.CommandTimeout = 0;
            foreach ((string name, object value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            return (reader.IsDBNull(0) ? 0 : reader.GetInt64(0), reader.IsDBNull(1) ? 0 : Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture));
        }
    }
}
