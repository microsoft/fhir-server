// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Configuration;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Microsoft.Health.Internal.Fhir.ShardsManager
{
    internal static class Program
    {
        private static readonly object OutputLock = new();

        private static async Task<int> Main(string[] args)
        {
            try
            {
                string connectionString = ConfigurationManager.ConnectionStrings["Database"]?.ConnectionString;
                if (string.IsNullOrWhiteSpace(connectionString))
                {
                    throw new InvalidOperationException("Configure the Database connection string in App.config.");
                }

                bool parallel = args.Length > 0 && string.Equals(args[0], "--parallel", StringComparison.Ordinal);
                string script = await LoadScriptAsync(parallel ? args[1..] : args);
                return await ExecuteAsync(connectionString, script, parallel);
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync($"ShardsManager failed: {ex.Message}");
                return 1;
            }
        }

        internal static async Task<string> LoadScriptAsync(string[] args)
        {
            if (args.Length == 2 && string.Equals(args[0], "--sql", StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(args[1]))
                {
                    throw new ArgumentException("The SQL statement must not be empty.");
                }

                return args[1];
            }

            if (args.Length == 1 && !string.IsNullOrWhiteSpace(args[0]) && !args[0].StartsWith("--", StringComparison.Ordinal))
            {
                return await File.ReadAllTextAsync(args[0]);
            }

            throw new ArgumentException("Usage: ShardsManager [--parallel] (<script.sql> | --sql \"<SQL>\").");
        }

        internal static async Task<int> ExecuteAsync(string connectionString, string script, bool parallel = false)
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            if (string.IsNullOrWhiteSpace(builder.InitialCatalog))
            {
                throw new InvalidOperationException("The connection string must specify the central database.");
            }

            IReadOnlyList<string> batches = SqlScriptBatches.Parse(script);
            int shardCount = await GetShardCountAsync(connectionString);
            if (parallel)
            {
                Task<bool>[] tasks = Enumerable.Range(0, shardCount)
                    .Select(shardId => ExecuteShardAsync(connectionString, builder.InitialCatalog, shardId, batches))
                    .ToArray();
                bool[] results = await Task.WhenAll(tasks);
                return results.All(success => success) ? 0 : 1;
            }

            bool allSucceeded = true;
            for (int shardId = 0; shardId < shardCount; shardId++)
            {
                bool success = await ExecuteShardAsync(connectionString, builder.InitialCatalog, shardId, batches);
                allSucceeded &= success;
            }

            return allSucceeded ? 0 : 1;
        }

        private static async Task<int> GetShardCountAsync(string connectionString)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Number FROM dbo.Parameters WHERE Id = @id";
            command.Parameters.AddWithValue("@id", "NumberOfShards");
            object value = await command.ExecuteScalarAsync();
            if (value == null || value == DBNull.Value)
            {
                throw new InvalidOperationException("NumberOfShards must be set in the central database.");
            }

            double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (!double.IsFinite(number) || number < 1 || number > byte.MaxValue || number != Math.Truncate(number))
            {
                throw new InvalidOperationException("NumberOfShards must be an integer between 1 and 255.");
            }

            return (int)number;
        }

        private static async Task<bool> ExecuteShardAsync(string centralConnectionString, string centralDatabase, int shardId, IReadOnlyList<string> batches)
        {
            var database = shardId == 0 ? centralDatabase : $"{centralDatabase}_{shardId:D3}";
            var databaseStr = shardId == 0 ? $"{database}    " : database;
            try
            {
                var builder = new SqlConnectionStringBuilder(centralConnectionString) { InitialCatalog = database };
                await using var connection = new SqlConnection(builder.ConnectionString);
                connection.InfoMessage += (_, e) => WriteLine(databaseStr, e.Message);
                await connection.OpenAsync();
                for (int i = 0; i < batches.Count; i++)
                {
                    await using var command = connection.CreateCommand();
                    command.CommandTimeout = 0;
#pragma warning disable CA2100 // The SQL script is explicitly supplied by the operator.
                    command.CommandText = batches[i];
#pragma warning restore CA2100
                    await using var reader = await command.ExecuteReaderAsync();
                    do
                    {
                        if (reader.FieldCount > 0)
                        {
                            ////WriteLine(databaseStr, string.Join("\t", Enumerable.Range(0, reader.FieldCount).Select(reader.GetName)));
                            while (await reader.ReadAsync())
                            {
                                WriteLine(databaseStr, string.Join("\t", Enumerable.Range(0, reader.FieldCount).Select(column => reader.IsDBNull(column) ? "NULL" : Convert.ToString(reader.GetValue(column), CultureInfo.InvariantCulture))));
                            }
                        }
                    }
                    while (await reader.NextResultAsync());
                }

                ////WriteLine(databaseStr, "Completed.");
                return true;
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync($"[{databaseStr}] Failed: {ex.Message}");
                return false;
            }
        }

        private static void WriteLine(string database, string message)
        {
            lock (OutputLock)
            {
                Console.WriteLine($"[{database}] {message}");
            }
        }
    }
}
