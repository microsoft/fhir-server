// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Medino;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Extensions.Xunit;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Extensions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Schema.Manager;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using Microsoft.SqlServer.Dac.Compare;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Tests.Integration.Persistence
{
    [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Schema)]
    public class SqlServerSchemaUpgradeTests
    {
        private const string MasterDatabaseName = "master";
        private readonly ITestOutputHelper _output;

        public SqlServerSchemaUpgradeTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public async Task GivenTwoSchemaInitializationMethods_WhenCreatingTwoDatabases_BothSchemasShouldBeEquivalent()
        {
            // previously test was skipped with (Skip = "Issue connecting with SQL workload identity & custom auth provider. AB#122858")
            if (!EnvironmentVariables.GetEnvironmentVariable(KnownEnvironmentVariableNames.SqlServerConnectionString).Contains("(local)", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var snapshotDatabaseName = SqlServerFhirStorageTestsFixture.GetDatabaseName($"Upgrade_Snapshot");
            var diffDatabaseName = SqlServerFhirStorageTestsFixture.GetDatabaseName($"Upgrade_Diff");

            SqlServerFhirStorageTestHelper snapshotHelper = null;
            SqlServerFhirStorageTestHelper diffHelper = null;
            SchemaUpgradeRunner diffRunner;
            try
            {
                // Create two databases, one where we apply the the maximum supported version's snapshot SQL schema file
                var sw = System.Diagnostics.Stopwatch.StartNew();
                (snapshotHelper, _) = await SetupTestHelperAndCreateDatabase(snapshotDatabaseName, SchemaVersionConstants.Max);
                _output.WriteLine($"Snapshot database setup completed in {sw.Elapsed.TotalSeconds:F2} sec");

                // And one where we apply .diff.sql files to upgrade the schema version to the maximum supported version starting from the minimum supported version for upgrade
                sw = System.Diagnostics.Stopwatch.StartNew();
                (diffHelper, diffRunner) = await SetupTestHelperAndCreateDatabase(diffDatabaseName, SchemaVersionConstants.MinForUpgrade);

                for (var version = SchemaVersionConstants.MinForUpgrade + 1; version <= SchemaVersionConstants.Max; version++)
                {
                    await diffRunner.ApplySchemaAsync(version, applyFullSchemaSnapshot: false, CancellationToken.None);

                    if (version == SchemaVersionConstants.Max)
                    {
                        // Apply the final schema second time to avoid separate test
                        await diffRunner.ApplySchemaAsync(version, applyFullSchemaSnapshot: false, CancellationToken.None);
                    }
                }

                _output.WriteLine($"Diff database setup completed in {sw.Elapsed.TotalSeconds:F2} sec");

                sw = System.Diagnostics.Stopwatch.StartNew();
                var diff = await CompareDatabaseSchemas(snapshotDatabaseName, diffDatabaseName);
                _output.WriteLine($"Schema comparison completed in {sw.Elapsed.TotalSeconds:F2} sec");

                Assert.True(string.IsNullOrEmpty(diff), diff);
            }
            finally
            {
                await (snapshotHelper?.DeleteDatabase(snapshotDatabaseName) ?? Task.CompletedTask);
                await (diffHelper?.DeleteDatabase(diffDatabaseName) ?? Task.CompletedTask);
            }
        }

        [Fact]
        public async Task GivenGeoReplicationReaderRole_WhenMemberExecutesGetGeoReplicationLastCommit_ThenSingleRowIsReturned()
        {
            // Same limitation as the schema comparison test: custom databases can't be created with SQL workload identity (AB#122858).
            if (!EnvironmentVariables.GetEnvironmentVariable(KnownEnvironmentVariableNames.SqlServerConnectionString).Contains("(local)", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Arrange
            var databaseName = SqlServerFhirStorageTestsFixture.GetDatabaseName("GeoReader");
            SqlServerFhirStorageTestHelper testHelper = null;
            try
            {
                (testHelper, _) = await SetupTestHelperAndCreateDatabase(databaseName, SchemaVersionConstants.Max);
                var connectionString = new SqlConnectionStringBuilder(EnvironmentVariables.GetEnvironmentVariable(KnownEnvironmentVariableNames.SqlServerConnectionString)) { InitialCatalog = databaseName }.ToString();

                using var conn = new SqlConnection(connectionString);
                await conn.OpenAsync();

                var userName = "GeoReaderTest_" + Guid.NewGuid().ToString("N");
                using (var cmd = new SqlCommand($"CREATE USER [{userName}] WITHOUT LOGIN; ALTER ROLE fhir_georeplication_reader ADD MEMBER [{userName}];", conn))
                {
                    await cmd.ExecuteNonQueryAsync();
                }

                var permissions = new List<string>();
                using (var cmd = new SqlCommand(
                    @"
SELECT P.permission_name, P.state_desc, O.name
  FROM sys.database_permissions P
       JOIN sys.database_principals R ON R.principal_id = P.grantee_principal_id
       LEFT OUTER JOIN sys.objects O ON O.object_id = P.major_id AND P.class = 1
  WHERE R.name = 'fhir_georeplication_reader'",
                    conn))
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        permissions.Add($"{reader.GetString(0)}|{reader.GetString(1)}|{(reader.IsDBNull(2) ? null : reader.GetString(2))}");
                    }
                }

                bool dmvExists;
                using (var cmd = new SqlCommand("SELECT CASE WHEN object_id('sys.dm_database_replica_states') IS NULL THEN 0 ELSE 1 END", conn))
                {
                    dmvExists = Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
                }

                // Act
                var rows = new List<object>();
                using (var cmd = new SqlCommand($"EXECUTE AS USER = '{userName}'; EXECUTE dbo.GetGeoReplicationLastCommit; REVERT;", conn))
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    Assert.Equal(1, reader.FieldCount);
                    Assert.Equal("LastCommitTime", reader.GetName(0));
                    while (await reader.ReadAsync())
                    {
                        rows.Add(reader.GetValue(0));
                    }
                }

                // Assert
                Assert.Equal(new[] { "EXECUTE|GRANT|GetGeoReplicationLastCommit" }, permissions);
                Assert.Single(rows);
                if (dmvExists)
                {
                    Assert.True(rows[0] == DBNull.Value || rows[0] is DateTime, $"Unexpected LastCommitTime value: {rows[0]}");
                }
                else
                {
                    Assert.Equal(DBNull.Value, rows[0]);
                }
            }
            finally
            {
                await (testHelper?.DeleteDatabase(databaseName) ?? Task.CompletedTask);
            }
        }

        private async Task<(SqlServerFhirStorageTestHelper testHelper, SchemaUpgradeRunner upgradeRunner)> SetupTestHelperAndCreateDatabase(string databaseName, int maxSchemaVersion)
        {
            var initialConnectionString = EnvironmentVariables.GetEnvironmentVariable(KnownEnvironmentVariableNames.SqlServerConnectionString);
            var searchService = Substitute.For<ISearchService>();
            var searchParameterComparer = Substitute.For<ISearchParameterComparer<SearchParameterInfo>>();
            var statusDataStore = Substitute.For<ISearchParameterStatusDataStore>();
            var fhirDataStore = Substitute.For<IFhirDataStore>();
            ISearchParameterDefinitionManager defManager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                searchParameterComparer,
                statusDataStore.CreateMockScopeProvider(),
                fhirDataStore.CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));
            FilebasedSearchParameterStatusDataStore statusStore = new FilebasedSearchParameterStatusDataStore(defManager, ModelInfoProvider.Instance);

            var schemaInformation = new SchemaInformation(SchemaVersionConstants.MinForUpgrade, maxSchemaVersion);

            var connectionString = new SqlConnectionStringBuilder(initialConnectionString) { InitialCatalog = databaseName }.ToString();

            var schemaOptions = new SqlServerSchemaOptions { AutomaticUpdatesEnabled = true };
            IOptions<SqlServerDataStoreConfiguration> config = Options.Create(new SqlServerDataStoreConfiguration { ConnectionString = connectionString, Initialize = true, SchemaOptions = schemaOptions, StatementTimeout = TimeSpan.FromMinutes(10) });
            var sqlRetryLogicBaseProvider = SqlConfigurableRetryFactory.CreateNoneRetryProvider();

            var defaultSqlConnectionBuilder = new DefaultSqlConnectionBuilder(config, sqlRetryLogicBaseProvider);
            var securityConfiguration = new SecurityConfiguration { PrincipalClaims = { "oid" } };

            var sqlTransactionHandler = new SqlTransactionHandler();
            var defaultSqlConnectionWrapperFactory = new SqlConnectionWrapperFactory(sqlTransactionHandler, defaultSqlConnectionBuilder, sqlRetryLogicBaseProvider, config);
            var sqlRetryService = new SqlRetryService(defaultSqlConnectionBuilder, config, Options.Create(new SqlRetryServiceOptions()), new SqlRetryServiceDelegateOptions(), Options.Create(new CoreFeatureConfiguration()));

            SqlServerFhirModel sqlServerFhirModel = new SqlServerFhirModel(
                schemaInformation,
                defManager,
                () => statusStore,
                Options.Create(securityConfiguration),
                defaultSqlConnectionWrapperFactory.CreateMockScopeProvider(),
                Substitute.For<IMediator>(),
                sqlRetryService,
                ResourceIdPolicy.Standard,
                NullLogger<SqlServerFhirModel>.Instance);

            var testHelper = new SqlServerFhirStorageTestHelper(
                initialConnectionString,
                MasterDatabaseName,
                sqlServerFhirModel,
                defaultSqlConnectionBuilder,
                null,
                schemaInformation);

            var scriptProvider = new ScriptProvider<SchemaVersion>();
            var baseScriptProvider = new BaseScriptProvider();
            var mediator = Substitute.For<IMediator>();

            var schemaManagerDataStore = new SchemaManagerDataStore(
                defaultSqlConnectionWrapperFactory,
                config,
                NullLogger<SchemaManagerDataStore>.Instance);
            var schemaUpgradeRunner = new SchemaUpgradeRunner(
                scriptProvider,
                baseScriptProvider,
                NullLogger<SchemaUpgradeRunner>.Instance,
                defaultSqlConnectionWrapperFactory,
                schemaManagerDataStore);

            await testHelper.CreateAndInitializeDatabase(
                databaseName,
                maxSchemaVersion);

            return (testHelper, schemaUpgradeRunner);
        }

        private async Task<string> CompareDatabaseSchemas(string databaseName1, string databaseName2)
        {
            var initialConnectionString = EnvironmentVariables.GetEnvironmentVariable(KnownEnvironmentVariableNames.SqlServerConnectionString);
            var testConnectionString1 = new SqlConnectionStringBuilder(initialConnectionString) { InitialCatalog = databaseName1 }.ToString();
            var testConnectionString2 = new SqlConnectionStringBuilder(initialConnectionString) { InitialCatalog = databaseName2 }.ToString();

            var source = new SchemaCompareDatabaseEndpoint(testConnectionString1);
            var target = new SchemaCompareDatabaseEndpoint(testConnectionString2);
            var comparison = new SchemaComparison(source, target)
            {
                Options = { IgnoreWhitespace = true, IgnoreComments = true },
            };

            SchemaComparisonResult result = comparison.Compare();

            // These types were introduced in earlier schema versions but are no longer used in newer versions.
            // They are not removed so as to no break compatibility with instances requiring an older schema version.
            // Exclude them from the schema comparison differences.
            (string type, string name)[] deprecatedObjectToIgnore =
            {
            };

            var remainingDifferences = result.Differences.Where(
                d => d != null && !deprecatedObjectToIgnore.Any(
                    i =>
                        (d.SourceObject?.ObjectType?.Name == i.type && d.SourceObject?.Name?.ToString() == i.name) ||
                        (d.TargetObject?.ObjectType?.Name == i.type && d.TargetObject?.Name?.ToString() == i.name)))
                .ToList();

            var unexpectedDifference = new StringBuilder();
            foreach (SchemaDifference schemaDifference in remainingDifferences)
            {
                var objectsToSkip = new[] { "PartitionFunction_ResourceChangeData_Timestamp" }; // definition is not predictable as it has start time component
                ////var objectsToSkip = new[] { "GetResourceSearchParamStats", "MergeResourcesAdvanceTransactionVisibility", "DequeueJob", "DisableIndexes", "GetResourceVersions", "CleanupEventLog", "InitDefrag", "EnqueueJobs", "GetResourcesByTypeAndSurrogateIdRange", "GetResourceSurrogateIdRanges", "GetCommandsForRebuildIndexes", "GetIndexCommands", "SwitchPartitionsIn", "SwitchPartitionsOut" }.ToList();
                if (schemaDifference.SourceObject != null && objectsToSkip.Any(_ => schemaDifference.SourceObject.Name.ToString().Contains(_)))
                {
                    continue;
                }

                if (schemaDifference.SourceObject != null
                    && schemaDifference.TargetObject != null
                    && schemaDifference.SourceObject.ObjectType.Name == "Procedure"
                    && await IsObjectTextEqual(testConnectionString1, testConnectionString2, schemaDifference.SourceObject.Name.ToString()))
                {
                    continue;
                }

                unexpectedDifference.AppendLine($"source={schemaDifference.SourceObject?.Name} target={schemaDifference.TargetObject?.Name}");
            }

            // if TransactionCheckWithInitialiScript(which has current version as x-1) is not updated with the new x version then x.sql will have a wrong version inserted into SchemaVersion table
            // this will cause an entry like (x-1, started) and (x, completed) at the end of of the transaction in fullsnapshot database (testConnectionString1)
            // If any schema version is in started state then there might be a problem
            if (await SchemaVersionInStartedState(testConnectionString1) || await SchemaVersionInStartedState(testConnectionString2))
            {
                // if the test hits below statement then there is a possibility that TransactionCheckWithInitialiScript is not updated with the new version
                unexpectedDifference.AppendLine("Different SchemaVersionInStartedState.Result");
            }

            return unexpectedDifference.ToString();
        }

        private async Task<bool> IsObjectTextEqual(string connStr1, string connStr2, string objectName)
        {
            var text1 = await GetObjectText(connStr1, objectName);
            var text2 = await GetObjectText(connStr2, objectName);

            text1 = Normalize(text1);
            text2 = Normalize(text2);

            try
            {
                Assert.Equal(text1, text2);
            }
            catch (Xunit.Sdk.EqualException e)
            {
                throw new Exception($"object={objectName} message={e.Message}");
            }

            return true;
        }

        private string Normalize(string text)
        {
            using var inputStream = new MemoryStream(Encoding.UTF8.GetBytes(text));
            using var reader = new StreamReader(inputStream);
            using var outputStream = new MemoryStream();
            using var writer = new StreamWriter(outputStream);
            new Sql150ScriptGenerator().GenerateScript(new TSql150Parser(true).Parse(reader, out var _), writer);
            writer.Flush();
            text = Encoding.UTF8.GetString(outputStream.ToArray());
            return text;
        }

        private async Task<string> GetObjectText(string connStr, string objectName)
        {
            using var conn = new SqlConnection(connStr);
            await conn.OpenAsync();
            using var cmd = new SqlCommand("dbo.sp_helptext", conn);
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.Parameters.AddWithValue("@objname", objectName);
            using var reader = cmd.ExecuteReader();
            var text = string.Empty;
            while (reader.Read())
            {
                text += reader.GetString(0);
            }

            return text;
        }

        public async Task<bool> SchemaVersionInStartedState(string connectionString)
        {
            using (SqlConnection sqlConnection = new SqlConnection(connectionString))
            using (SqlCommand checkSchemaVersionCommand = sqlConnection.CreateCommand())
            {
                if (sqlConnection.State != ConnectionState.Open)
                {
                    await sqlConnection.OpenAsync(CancellationToken.None);
                }

                checkSchemaVersionCommand.CommandText = "SELECT count(*) FROM SchemaVersion where Status = 'started'";
                if ((int?)await checkSchemaVersionCommand.ExecuteScalarAsync(CancellationToken.None) >= 1)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
