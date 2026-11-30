// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Partitioning;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading
{
    /// <summary>
    /// Loads the routing rows emitted by the partitioner into each shard (<c>ResourceLocator</c>, <c>CompartmentPointer</c>)
    /// and the default bucket map into the catalog (<c>ShardMap</c>, <c>ShardMapVersion</c>).
    /// Rows are bulk copied into a heap staging table per file, then inserted into the target with resource type names
    /// resolved against the shard's own <c>dbo.ResourceType</c>.
    /// </summary>
    internal sealed class RoutingBackfill
    {
        private const int BatchRows = 100_000;

        private readonly IFileStore _partitioned;
        private readonly TextWriter _log;

        public RoutingBackfill(IFileStore partitioned, TextWriter log)
        {
            _partitioned = partitioned;
            _log = log ?? TextWriter.Null;
        }

        /// <summary>Reads one of the embedded SQL scripts.</summary>
        public static string ReadScript(string name)
        {
            Assembly assembly = typeof(RoutingBackfill).Assembly;
            using Stream stream = assembly.GetManifestResourceStream($"{typeof(Program).Namespace}.Sql.{name}")
                ?? throw new InvalidOperationException($"Embedded script {name} not found.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        /// <summary>Gets the shard connection string from a template where <c>{0}</c> is the shard number.</summary>
        public static string ShardConnectionString(string template, int shard) => string.Format(CultureInfo.InvariantCulture, template, shard);

        public async Task LoadCatalogAsync(string connectionString, int shardCount, int mapVersion, CancellationToken cancellationToken)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await ExecuteAsync(connection, ReadScript("CatalogTables.sql"), cancellationToken);
            await ExecuteAsync(connection, "TRUNCATE TABLE dbo.ShardMap; DELETE FROM dbo.ShardMapVersion;", cancellationToken);

            using var table = new DataTable();
            table.Locale = CultureInfo.InvariantCulture;
            table.Columns.Add("Bucket", typeof(short));
            table.Columns.Add("ShardId", typeof(short));
            for (int bucket = 0; bucket < PlacementHash.BucketCount; bucket++)
            {
                table.Rows.Add((short)bucket, PlacementHash.ShardForBucket(bucket, shardCount));
            }

            using (var bulk = new SqlBulkCopy(connection) { DestinationTableName = "dbo.ShardMap" })
            {
                await bulk.WriteToServerAsync(table, cancellationToken);
            }

            using SqlCommand command = connection.CreateCommand();
            command.CommandText = "INSERT INTO dbo.ShardMapVersion (MapVersion, BucketCount) VALUES (@v, @b)";
            command.Parameters.AddWithValue("@v", mapVersion);
            command.Parameters.AddWithValue("@b", PlacementHash.BucketCount);
            await command.ExecuteNonQueryAsync(cancellationToken);
            _log.WriteLine($"Catalog: {PlacementHash.BucketCount} buckets mapped to {shardCount} shards (map version {mapVersion}).");
        }

        public async Task<(long Locators, long Pointers)> LoadShardAsync(string connectionString, int shard, bool truncate, CancellationToken cancellationToken)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await ExecuteAsync(connection, ReadScript("RoutingTables.sql"), cancellationToken);
            if (truncate)
            {
                await ExecuteAsync(connection, "TRUNCATE TABLE dbo.ResourceLocator; TRUNCATE TABLE dbo.CompartmentPointer;", cancellationToken);
            }

            string folder = FileStore.Combine(Partitioner.ShardFolder(shard), Partitioner.RoutingFolder);
            long locators = 0;
            long pointers = 0;
            var stopwatch = Stopwatch.StartNew();
            await foreach (StoredFile file in _partitioned.ListAsync(folder, cancellationToken))
            {
                string name = file.Name[(file.Name.LastIndexOf('/', StringComparison.Ordinal) + 1)..];
                if (name.StartsWith(Partitioner.LocatorTable + "-", StringComparison.Ordinal))
                {
                    locators += await LoadFileAsync(connection, file.Name, isLocator: true, cancellationToken);
                }
                else if (name.StartsWith(Partitioner.PointerTable + "-", StringComparison.Ordinal))
                {
                    pointers += await LoadFileAsync(connection, file.Name, isLocator: false, cancellationToken);
                }
            }

            _log.WriteLine($"Shard {shard}: {locators:N0} locator rows, {pointers:N0} pointer rows in {stopwatch.Elapsed}.");
            return (locators, pointers);
        }

        private async Task<long> LoadFileAsync(SqlConnection connection, string name, bool isLocator, CancellationToken cancellationToken)
        {
            // ResourceType joins dbo.ResourceType.Name (Latin1_General_100_CS_AS), whatever the tempdb collation is.
            string stage = isLocator
                ? "DROP TABLE IF EXISTS #Stage; CREATE TABLE #Stage (ResourceType varchar(64) COLLATE Latin1_General_100_CS_AS NOT NULL, ResourceId varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL, Bucket smallint NOT NULL)"
                : "DROP TABLE IF EXISTS #Stage; CREATE TABLE #Stage (PatientId varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL, ResourceType varchar(64) COLLATE Latin1_General_100_CS_AS NOT NULL, ResourceId varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL, HomeBucket smallint NOT NULL)";
            await ExecuteAsync(connection, stage, cancellationToken);

            using var table = new DataTable();
            table.Locale = CultureInfo.InvariantCulture;
            if (!isLocator)
            {
                table.Columns.Add("PatientId", typeof(string));
            }

            table.Columns.Add("ResourceType", typeof(string));
            table.Columns.Add("ResourceId", typeof(string));
            table.Columns.Add(isLocator ? "Bucket" : "HomeBucket", typeof(short));

            using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.TableLock, null) { DestinationTableName = "#Stage", BulkCopyTimeout = 0 };
            long rows = 0;
            await using (Stream stream = await _partitioned.OpenReadAsync(name, cancellationToken))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                string line;
                while ((line = await reader.ReadLineAsync(cancellationToken)) != null)
                {
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    string[] parts = line.Split('\t');
                    object[] values = new object[parts.Length];
                    for (int i = 0; i < parts.Length - 1; i++)
                    {
                        values[i] = parts[i];
                    }

                    values[^1] = short.Parse(parts[^1], CultureInfo.InvariantCulture);
                    table.Rows.Add(values);
                    rows++;
                    if (table.Rows.Count >= BatchRows)
                    {
                        await bulk.WriteToServerAsync(table, cancellationToken);
                        table.Clear();
                    }
                }
            }

            if (table.Rows.Count > 0)
            {
                await bulk.WriteToServerAsync(table, cancellationToken);
            }

            string insert = isLocator
                ? "INSERT INTO dbo.ResourceLocator (ResourceTypeId, ResourceId, Bucket) SELECT rt.ResourceTypeId, s.ResourceId, s.Bucket FROM #Stage s JOIN dbo.ResourceType rt ON rt.Name = s.ResourceType"
                : "INSERT INTO dbo.CompartmentPointer (PatientId, ResourceTypeId, ResourceId, HomeBucket) SELECT s.PatientId, rt.ResourceTypeId, s.ResourceId, s.HomeBucket FROM #Stage s JOIN dbo.ResourceType rt ON rt.Name = s.ResourceType";
            long inserted = await ExecuteAsync(connection, insert, cancellationToken);
            if (inserted != rows)
            {
                throw new InvalidOperationException($"{name}: staged {rows} rows but inserted {inserted}; a resource type is missing from dbo.ResourceType.");
            }

            return rows;
        }

        private static async Task<int> ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
        {
            using SqlCommand command = connection.CreateCommand();
#pragma warning disable CA2100 // SQL text is embedded or constant.
            command.CommandText = sql;
#pragma warning restore CA2100
            command.CommandTimeout = 0;
            return await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>Reads per-type and per-table storage from a FHIR database.</summary>
    internal static class StorageMeasurement
    {
        public static async Task<IReadOnlyList<(string ResourceType, string Table, long Rows, long DataBytes, long IndexBytes)>> ByTypeAsync(string connectionString, CancellationToken cancellationToken)
        {
            var rows = new List<(string, string, long, long, long)>();
            await QueryAsync(connectionString, RoutingBackfill.ReadScript("MeasureByType.sql"), r => rows.Add((r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4))), cancellationToken);
            return rows;
        }

        public static async Task<IReadOnlyList<(string Table, long Rows, long DataBytes, long IndexBytes)>> ByTableAsync(string connectionString, CancellationToken cancellationToken)
        {
            var rows = new List<(string, long, long, long)>();
            await QueryAsync(connectionString, RoutingBackfill.ReadScript("MeasureByTable.sql"), r => rows.Add((r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3))), cancellationToken);
            return rows;
        }

        private static async Task QueryAsync(string connectionString, string sql, Action<SqlDataReader> read, CancellationToken cancellationToken)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            using SqlCommand command = connection.CreateCommand();
#pragma warning disable CA2100 // SQL text is embedded.
            command.CommandText = sql;
#pragma warning restore CA2100
            command.CommandTimeout = 0;
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                read(reader);
            }
        }
    }
}
