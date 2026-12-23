// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Fhir.SqlServer.Features.Partitions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Tests.Integration.Persistence
{
    /// <summary>
    /// Loads SQL partition caches from real databases through one application connection string. Tests reading partition
    /// databases use database-qualified names and are skipped when the server doesn't allow cross-database queries (as on
    /// Azure SQL Database in CI); tests reading the application database always run.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Caching)]
    public class SqlServerPartitionCacheTests : IClassFixture<SqlServerPartitionCacheTests.PartitionDatabases>
    {
        private const string ParameterId = "Test.Partition.Value";
        private const string TextParameterId = "Test.Partition.Text";
        private const string CrossDatabaseQueriesUnavailable = "Cross-database queries aren't enabled on this SQL server.";

        private readonly PartitionDatabases _databases;
        private readonly ISqlConnectionBuilder _connectionBuilder;
        private readonly SqlPartitionInfo _alpha;
        private readonly SqlPartitionInfo _beta;
        private readonly bool _crossDatabaseQueriesUnavailable;

        public SqlServerPartitionCacheTests(PartitionDatabases databases)
        {
            _databases = databases;
            _connectionBuilder = databases.ConnectionBuilder;
            _alpha = databases.Alpha;
            _beta = databases.Beta;
            _crossDatabaseQueriesUnavailable = databases.CrossDatabaseQueriesUnavailable;
        }

        [Fact]
        public async Task GivenProceduresInEachPartitionDatabase_WhenLoaded_ThenEachPartitionSeesOnlyItsOwnProcedures()
        {
            Assert.SkipWhen(_crossDatabaseQueriesUnavailable, CrossDatabaseQueriesUnavailable);
            var cache = new CustomQueryCache(_connectionBuilder, NullLogger<CustomQueryCache>.Instance);

            CustomQueryProcedures alpha = await cache.GetAsync(_alpha);
            CustomQueryProcedures beta = cache.Get(_beta);
            CustomQueryProcedures application = await cache.GetAsync(null);

            Assert.True(alpha.TryGetProcedureName("alpha", out _));
            Assert.False(alpha.TryGetProcedureName("beta", out _));
            Assert.False(alpha.TryGetProcedureName("app", out _));

            Assert.True(beta.TryGetProcedureName("beta", out _));
            Assert.False(beta.TryGetProcedureName("alpha", out _));

            Assert.True(application.TryGetProcedureName("app", out _));
            Assert.False(application.TryGetProcedureName("alpha", out _));
        }

        [Fact]
        public async Task GivenParametersInEachPartitionDatabase_WhenLoaded_ThenEachPartitionSeesOnlyItsOwnValues()
        {
            Assert.SkipWhen(_crossDatabaseQueriesUnavailable, CrossDatabaseQueriesUnavailable);
            var cache = new DatabaseParameterCache(_connectionBuilder, NullLogger<DatabaseParameterCache>.Instance);

            DatabaseParameters alpha = await cache.GetAsync(_alpha);
            DatabaseParameters beta = cache.Get(_beta);
            DatabaseParameters application = await cache.GetAsync(null);

            Assert.Equal(1, alpha.GetNumber(ParameterId, defaultValue: -1));
            Assert.Equal("text-1", alpha.GetString(TextParameterId));
            Assert.Equal(2, beta.GetNumber(ParameterId, defaultValue: -1));
            Assert.Equal("text-2", beta.GetString(TextParameterId));

            // A text-only row has no number.
            Assert.Equal(-1, alpha.GetNumber(TextParameterId, defaultValue: -1));

            // The application database has no dbo.Parameters table, so every parameter takes its default.
            Assert.Equal(-1, application.GetNumber(ParameterId, defaultValue: -1));
            Assert.Null(application.GetString(TextParameterId));
        }

        [Fact]
        public async Task GivenStatisticsInEachPartitionDatabase_WhenLoaded_ThenEachPartitionSeesOnlyItsOwnStatistics()
        {
            Assert.SkipWhen(_crossDatabaseQueriesUnavailable, CrossDatabaseQueriesUnavailable);
            var cache = new ResourceSearchParamStatsCache(_connectionBuilder, NullLogger<ResourceSearchParamStatsCache>.Instance);

            ExistingResourceSearchParamStats alpha = await cache.GetAsync(_alpha);
            ExistingResourceSearchParamStats beta = cache.Get(_beta);

            Assert.Equal([("dbo.TokenSearchParam", "Code", (short)10, (short)1, null)], alpha.Stats);
            Assert.Equal([("dbo.ReferenceSearchParam", "ReferenceResourceId", (short)20, (short)2, (short?)3)], beta.Stats);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GivenTheCheckIsOn_WhenLoaded_ThenOnlySearchParametersSkewedAboveTheThresholdAreFound(bool async)
        {
            SkewedSearchParameterCache cache = CreateSkewedSearchParameterCache(skewThreshold: 30);

            SkewedSearchParameters skewed = async ? await cache.GetAsync(partition: null) : cache.Get(partition: null);

            // Parameter 1 is skewed above 30, for two resource types. Skews at the threshold or unknown don't count, nor do a
            // reference-type filtered statistic or a statistic that isn't on a search parameter.
            Assert.True(skewed.Contains("http://app/skewed"));
            Assert.False(skewed.Contains("http://app/even"));
            Assert.False(skewed.Contains("http://app/at-threshold"));
            Assert.False(skewed.Contains("http://app/no-skew"));
            Assert.False(skewed.Contains("http://app/reference-type-filtered"));
        }

        [Fact]
        public async Task GivenTheCheckIsOnAndNoStatisticIsAboveTheThreshold_WhenLoaded_ThenNothingIsSkewed()
        {
            SkewedSearchParameterCache cache = CreateSkewedSearchParameterCache(skewThreshold: 1000);

            Assert.Same(SkewedSearchParameters.None, await cache.GetAsync(partition: null));
        }

        [Fact]
        public async Task GivenSkewedStatisticsInEachPartitionDatabase_WhenLoaded_ThenEachPartitionSeesOnlyItsOwnSkewedSearchParameters()
        {
            Assert.SkipWhen(_crossDatabaseQueriesUnavailable, CrossDatabaseQueriesUnavailable);
            SkewedSearchParameterCache cache = CreateSkewedSearchParameterCache(skewThreshold: 30);

            SkewedSearchParameters alpha = await cache.GetAsync(_alpha);
            SkewedSearchParameters beta = cache.Get(_beta);

            // Each database has the same search parameter IDs; the URLs come from the partition's own database.
            Assert.True(alpha.Contains("http://alpha/skewed"));
            Assert.False(alpha.Contains("http://beta/skewed"));
            Assert.True(beta.Contains("http://beta/skewed"));
            Assert.False(beta.Contains("http://alpha/skewed"));
        }

        [Fact]
        public async Task GivenTheApplicationDatabaseAsAPartition_WhenItsSchemaVersionChanges_ThenTheSupportedCompletedVersionIsReportedAndRefreshedAfterThePollingInterval()
        {
            // Uses the application database through a database-qualified name, which is allowed without cross-database queries.
            var time = new FakeTimeProvider();
            var options = new SqlServerDataStoreConfiguration();
            var cache = new SchemaVersionCache(_connectionBuilder, Options.Create(options), new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max), NullLogger<SchemaVersionCache>.Instance, time);

            // A version that can't be read (no dbo.SchemaVersion yet) fails, and the failure isn't cached.
            Assert.Throws<ServiceUnavailableException>(() => cache.Get(_databases.Application));

            // No completed version yet means the partition isn't initialized, which also fails without being cached.
            await _databases.ExecuteInApplicationDatabaseAsync("CREATE TABLE dbo.SchemaVersion (Version int PRIMARY KEY, Status varchar(10))");
            await Assert.ThrowsAsync<ServiceUnavailableException>(async () => await cache.GetAsync(_databases.Application));

            // Only completed versions this build supports count; one below the minimum is reported, not refused.
            await _databases.ExecuteInApplicationDatabaseAsync(
                $"INSERT INTO dbo.SchemaVersion VALUES ({SchemaVersionConstants.Min - 1}, 'complete'), ({SchemaVersionConstants.Max}, 'started'), ({SchemaVersionConstants.Max + 1}, 'completed')");
            Assert.Equal(SchemaVersionConstants.Min - 1, (await cache.GetAsync(_databases.Application)).Current);

            // An upgrade is picked up once the shared schema job's polling interval has passed.
            await _databases.ExecuteInApplicationDatabaseAsync($"UPDATE dbo.SchemaVersion SET Status = 'completed' WHERE Version = {SchemaVersionConstants.Max}");
            Assert.Equal(SchemaVersionConstants.Min - 1, cache.Get(_databases.Application).Current);
            time.Advance(TimeSpan.FromSeconds(options.SchemaOptions.JobPollingFrequencyInSeconds));
            Assert.Equal(SchemaVersionConstants.Max, cache.Get(_databases.Application).Current);
        }

        [Fact]
        public async Task GivenPartitionsOnDifferentSchemaVersions_WhenLoaded_ThenEachPartitionsOwnVersionIsReportedEvenBelowTheMinimum()
        {
            Assert.SkipWhen(_crossDatabaseQueriesUnavailable, CrossDatabaseQueriesUnavailable);
            var applicationSchema = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max) { Current = SchemaVersionConstants.Max };
            var cache = new SchemaVersionCache(_connectionBuilder, Options.Create(new SqlServerDataStoreConfiguration()), applicationSchema, NullLogger<SchemaVersionCache>.Instance);

            Assert.Equal(SchemaVersionConstants.Min, (await cache.GetAsync(_alpha)).Current);
            Assert.Equal(SchemaVersionConstants.Min - 1, (await cache.GetAsync(_beta)).Current);
            Assert.Same(applicationSchema, cache.Get(null));
        }

        private SkewedSearchParameterCache CreateSkewedSearchParameterCache(double skewThreshold) =>
            new(
                _connectionBuilder,
                new FhirSqlServerConfiguration { EnableQueryPlanReuseChecker = true, QueryPlanReuseCheckerSkewThreshold = skewThreshold },
                Options.Create(new SqlServerDataStoreConfiguration()),
                NullLogger<SkewedSearchParameterCache>.Instance);

        /// <summary>
        /// Creates an application database and two partition databases once for the class (tests only read them, except one that changes the application database's dbo.SchemaVersion),
        /// keeping the number of databases low on Azure SQL in CI.
        /// </summary>
        public sealed class PartitionDatabases : IAsyncLifetime
        {
            private readonly string _serverConnectionString = EnvironmentVariables.GetEnvironmentVariable(KnownEnvironmentVariableNames.SqlServerConnectionString);
            private readonly string _applicationDatabase = NewDatabaseName("app");
            private readonly string _alphaDatabase = NewDatabaseName("alpha");
            private readonly string _betaDatabase = NewDatabaseName("beta");

            public ISqlConnectionBuilder ConnectionBuilder { get; private set; }

            /// <summary>
            /// The application database as a partition, read through database-qualified names without a cross-database query.
            /// </summary>
            public SqlPartitionInfo Application { get; private set; }

            public SqlPartitionInfo Alpha { get; private set; }

            public SqlPartitionInfo Beta { get; private set; }

            public bool CrossDatabaseQueriesUnavailable { get; private set; }

            public async ValueTask InitializeAsync()
            {
                await CreateDatabaseAsync(_applicationDatabase, "CustomQuery_app", parameterValue: null);
                ConnectionBuilder = new DefaultSqlConnectionBuilder(
                    Options.Create(new SqlServerDataStoreConfiguration { ConnectionString = GetConnectionString(_applicationDatabase) }),
                    SqlConfigurableRetryFactory.CreateNoneRetryProvider());
                Application = new SqlPartitionInfo { Id = "application", Database = _applicationDatabase };

                try
                {
                    await ExecuteAsync(null, $"SELECT TOP (0) name FROM [{_applicationDatabase}].sys.objects");
                }
                catch (SqlException)
                {
                    CrossDatabaseQueriesUnavailable = true;
                    return;
                }

                await CreateDatabaseAsync(_alphaDatabase, "CustomQuery_alpha", parameterValue: 1);
                await CreateDatabaseAsync(_betaDatabase, "CustomQuery_beta", parameterValue: 2);

                Alpha = new SqlPartitionInfo { Id = "alpha", Database = _alphaDatabase };
                Beta = new SqlPartitionInfo { Id = "beta", Database = _betaDatabase };
            }

            public async ValueTask DisposeAsync()
            {
                SqlConnection.ClearAllPools();
                foreach (string database in new[] { _applicationDatabase, _alphaDatabase, _betaDatabase })
                {
                    // Standalone batch from master: Azure SQL Database (used in CI) requires DROP DATABASE alone in its batch.
                    await ExecuteAsync(null, $"DROP DATABASE IF EXISTS [{database}]");
                }
            }

            /// <summary>
            /// Changes the application database's <c>dbo.SchemaVersion</c>, which only the schema version test reads.
            /// </summary>
            /// <param name="sql">The statement to run.</param>
            /// <returns>A task that completes when the statement has run.</returns>
            public Task ExecuteInApplicationDatabaseAsync(string sql) => ExecuteAsync(_applicationDatabase, sql);

            private static string NewDatabaseName(string partition) => $"PartitionCache_{partition}_{Guid.NewGuid():N}";

            private string GetConnectionString(string database) =>
                new SqlConnectionStringBuilder(_serverConnectionString) { InitialCatalog = database ?? "master" }.ToString();

            private async Task CreateDatabaseAsync(string database, string procedureName, int? parameterValue)
            {
                await ExecuteAsync(null, $"CREATE DATABASE [{database}]");
                await ExecuteAsync(database, $"CREATE PROCEDURE dbo.[{procedureName}] AS SELECT 1");

                // Stand-ins for the schema's skewed statistics procedure (same columns) and search parameter table.
                string name = parameterValue switch { 1 => "alpha", 2 => "beta", _ => "app" };
                const string statsProperties =
                    "CREATE PROCEDURE dbo.GetResourceSearchParamStatsProperties AS SELECT stat_name, table_name, skew FROM (VALUES " +
                    "('ST_Code_WHERE_ResourceTypeId_10_SearchParamId_1', 'TokenSearchParam', 100), " +
                    "('ST_Code_WHERE_ResourceTypeId_11_SearchParamId_1', 'TokenSearchParam', 50), " +
                    "('ST_Code_WHERE_ResourceTypeId_10_SearchParamId_2', 'TokenSearchParam', 2), " +
                    "('ST_Code_WHERE_ResourceTypeId_10_SearchParamId_3', 'TokenSearchParam', 30), " +
                    "('ST_Code_WHERE_ResourceTypeId_10_SearchParamId_4', 'TokenSearchParam', NULL), " +
                    "('ST_ReferenceResourceId_WHERE_ResourceTypeId_20_SearchParamId_5_ReferenceResourceTypeId_3', 'ReferenceSearchParam', 100), " +
                    "('_WA_Sys_00000002_12345678', 'TokenSearchParam', 100)) AS s (stat_name, table_name, skew)";
                string searchParams =
                    "CREATE TABLE dbo.SearchParam (SearchParamId smallint NOT NULL, Uri varchar(128) NOT NULL); " +
                    $"INSERT INTO dbo.SearchParam VALUES (1, 'http://{name}/skewed'), (2, 'http://{name}/even'), (3, 'http://{name}/at-threshold'), " +
                    $"(4, 'http://{name}/no-skew'), (5, 'http://{name}/reference-type-filtered')";
                await ExecuteAsync(database, statsProperties);
                await ExecuteAsync(database, searchParams);

                // Alpha is on the minimum supported version with an upgrade in progress; beta is below it. The application's table is created by its test.
                if (parameterValue.HasValue)
                {
                    string schemaVersions = parameterValue == 1
                        ? $"({SchemaVersionConstants.Min}, 'completed'), ({SchemaVersionConstants.Max}, 'started')"
                        : $"({SchemaVersionConstants.Min - 1}, 'completed')";
                    await ExecuteAsync(database, $"CREATE TABLE dbo.SchemaVersion (Version int PRIMARY KEY, Status varchar(10)); INSERT INTO dbo.SchemaVersion VALUES {schemaVersions}");
                }

                if (parameterValue.HasValue)
                {
                    string stat = parameterValue == 1
                        ? "ST_Code_WHERE_ResourceTypeId_10_SearchParamId_1"
                        : "ST_ReferenceResourceId_WHERE_ResourceTypeId_20_SearchParamId_2_ReferenceResourceTypeId_3";
                    string table = parameterValue == 1 ? "TokenSearchParam" : "ReferenceSearchParam";

                    // Stand-in for the schema's statistics procedure, returning the same columns.
                    await ExecuteAsync(database, $"CREATE PROCEDURE dbo.GetResourceSearchParamStats AS SELECT TableName = '{table}', StatsName = '{stat}', DatabaseName = db_name()");
                    string parameters =
                        "CREATE TABLE dbo.Parameters (Id varchar(100) NOT NULL PRIMARY KEY, Number float NULL, Char varchar(4000) NULL); " +
                        $"INSERT INTO dbo.Parameters (Id, Number, Char) VALUES ('{ParameterId}', {parameterValue.Value}, NULL), ('{TextParameterId}', NULL, 'text-{parameterValue.Value}')";
                    await ExecuteAsync(database, parameters);
                }
            }

            private async Task ExecuteAsync(string database, string sql)
            {
                await using var connection = new SqlConnection(GetConnectionString(database));
                await connection.OpenAsync();
                await using var command = new SqlCommand(sql, connection) { CommandTimeout = 300 };
                await command.ExecuteNonQueryAsync();
            }
        }
    }
}
