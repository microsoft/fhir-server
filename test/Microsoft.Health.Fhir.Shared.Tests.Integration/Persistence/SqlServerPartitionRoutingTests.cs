// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Partitions;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Partitions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.JobManagement;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Tests.Integration.Persistence
{
    /// <summary>
    /// Exercises partition routing with one application connection string and independent databases.
    /// </summary>
    [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class SqlServerPartitionRoutingTests : IAsyncLifetime
    {
        private readonly SqlServerFhirStorageTestsFixture _firstPartition;
        private readonly SqlServerFhirStorageTestsFixture _secondPartition;
        private readonly SqlServerFhirStorageTestsFixture _application;

        /// <summary>
        /// Initializes a new instance of the <see cref="SqlServerPartitionRoutingTests"/> class.
        /// </summary>
        public SqlServerPartitionRoutingTests()
        {
            string firstDatabase = SqlServerFhirStorageTestsFixture.GetDatabaseName();
            string secondDatabase = SqlServerFhirStorageTestsFixture.GetDatabaseName();
            _firstPartition = new SqlServerFhirStorageTestsFixture(SchemaVersionConstants.Max, firstDatabase);
            _secondPartition = new SqlServerFhirStorageTestsFixture(SchemaVersionConstants.Max, secondDatabase);
            _application = new SqlServerFhirStorageTestsFixture(
                SchemaVersionConstants.Max,
                SqlServerFhirStorageTestsFixture.GetDatabaseName(),
                partitionConfiguration: new DatabasePartitioningOptions
                {
                    Partitions = new Dictionary<string, PartitionOptions>
                    {
                        ["alpha"] = new PartitionOptions { Database = firstDatabase },
                        ["beta"] = new PartitionOptions { Database = secondDatabase },
                    },
                });
        }

        /// <inheritdoc />
        public async ValueTask InitializeAsync()
        {
            await _firstPartition.InitializeAsync();
            await _secondPartition.InitializeAsync();
            await _application.InitializeAsync();
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            await Task.WhenAll(
                _application.DisposeAsync().AsTask(),
                _secondPartition.DisposeAsync().AsTask(),
                _firstPartition.DisposeAsync().AsTask());
        }

        /// <summary>
        /// Exercises the queue lifecycle across two physical partition databases.
        /// </summary>
        [Fact]
        public async Task GivenPartitionedQueues_WhenJobsAreProcessed_ThenEachDatabaseKeepsItsOwnJob()
        {
            // Arrange
            var applicationConnection = new SqlConnection(_application.TestConnectionString);
            await using (applicationConnection)
            {
                await applicationConnection.OpenAsync();
                await using var probe = applicationConnection.CreateCommand();
                string database = new SqlConnectionStringBuilder(_firstPartition.TestConnectionString).InitialCatalog.Replace("]", "]]", StringComparison.Ordinal);
                probe.CommandText = $"SELECT TOP (0) name FROM [{database}].sys.objects";
                try
                {
                    await probe.ExecuteNonQueryAsync();
                }
                catch (SqlException ex) when (ex.Number == 40515)
                {
                    Assert.Skip("Cross-database queries are unavailable on this SQL server.");
                }
            }

            var queue = new SqlQueueClient(_application.SchemaInformation, _application.SqlRetryService, NullLogger<SqlQueueClient>.Instance, _application.FhirRequestContextAccessor);
            const byte queueType = 97;
            var alpha = Assert.Single(await RunInPartitionAsync("alpha", () => queue.EnqueueAsync(queueType, new[] { "alpha-job" }, null, false, CancellationToken.None)));
            var beta = Assert.Single(await RunInPartitionAsync("beta", () => queue.EnqueueAsync(queueType, new[] { "beta-job" }, null, false, CancellationToken.None)));
            Assert.Equal(alpha.Id, beta.Id);

            // Act
            var alphaRunning = await RunInPartitionAsync("alpha", () => queue.DequeueAsync(queueType, "worker", 60, CancellationToken.None));
            var betaRunning = await RunInPartitionAsync("beta", () => queue.DequeueAsync(queueType, "worker", 60, CancellationToken.None));
            Assert.Equal("alpha-job", alphaRunning.Definition);
            Assert.Equal("beta-job", betaRunning.Definition);
            Assert.Equal("alpha", alphaRunning.PartitionId);
            Assert.Equal("beta", betaRunning.PartitionId);
            await RunInPartitionAsync("alpha", async () =>
            {
                await queue.CancelJobByIdAsync(queueType, alpha.Id, CancellationToken.None);
                return true;
            });
            Assert.True(await RunInPartitionAsync("alpha", () => queue.PutJobHeartbeatAsync(alphaRunning, CancellationToken.None)));
            Assert.False(await RunInPartitionAsync("beta", () => queue.PutJobHeartbeatAsync(betaRunning, CancellationToken.None)));

            alphaRunning.Status = JobStatus.Failed;
            alphaRunning.Result = "alpha-result";
            betaRunning.Status = JobStatus.Completed;
            betaRunning.Result = "beta-result";
            await RunInPartitionAsync("alpha", async () =>
            {
                await queue.CompleteJobAsync(alphaRunning, false, CancellationToken.None);
                return true;
            });
            await RunInPartitionAsync("beta", async () =>
            {
                await queue.CompleteJobAsync(betaRunning, false, CancellationToken.None);
                return true;
            });

            // Assert against each database directly, independent of partition routing.
            var alphaStored = await _firstPartition.GetRequiredService<IQueueClient>().GetJobByIdAsync(queueType, alpha.Id, true, CancellationToken.None);
            var betaStored = await _secondPartition.GetRequiredService<IQueueClient>().GetJobByIdAsync(queueType, beta.Id, true, CancellationToken.None);
            Assert.Equal(JobStatus.Failed, alphaStored.Status);
            Assert.Equal("alpha-result", alphaStored.Result);
            Assert.Equal(JobStatus.Completed, betaStored.Status);
            Assert.Equal("beta-result", betaStored.Result);
            Assert.Null(await queue.GetJobByIdAsync(queueType, alpha.Id, true, CancellationToken.None));
        }

        /// <summary>
        /// Writes, reads, and updates the same resource ID without crossing partition databases.
        /// </summary>
        [Fact(Skip = "Test won't run in PR until cross DB queries are a selectable setting when making a SQL Server")]
        public async Task GivenMultiplePartitions_WhenDataStoreWritesReadsAndUpdates_ThenOnlySelectedDatabaseIsUsed()
        {
            // Arrange
            string id = Guid.NewGuid().ToString();
            var store = _application.SqlServerFhirDataStore;
            var key = new ResourceKey("Patient", id);

            // Act
            var firstCreate = await RunInPartitionAsync("alpha", () => store.UpsertAsync(CreatePatient(_application, id, "Alpha"), CancellationToken.None));
            var secondCreate = await RunInPartitionAsync("beta", () => store.UpsertAsync(CreatePatient(_application, id, "Beta"), CancellationToken.None));

            // Assert
            Assert.Equal(SaveOutcomeType.Created, firstCreate.OutcomeType);
            Assert.Equal(SaveOutcomeType.Created, secondCreate.OutcomeType);
            AssertPatient(await RunInPartitionAsync("beta", () => store.GetAsync(key, CancellationToken.None)), id, "Beta", "1");
            AssertPatient(await RunInPartitionAsync("alpha", () => store.GetAsync(key, CancellationToken.None)), id, "Alpha", "1");

            var update = await RunInPartitionAsync("alpha", () => store.UpsertAsync(CreatePatient(_application, id, "AlphaUpdated"), CancellationToken.None));
            Assert.Equal(SaveOutcomeType.Updated, update.OutcomeType);
            AssertPatient(await RunInPartitionAsync("alpha", () => store.GetAsync(key, CancellationToken.None)), id, "AlphaUpdated", "2");
            AssertPatient(await RunInPartitionAsync("beta", () => store.GetAsync(key, CancellationToken.None)), id, "Beta", "1");

            // Verify physical destinations independently of the application's partition resolver.
            AssertPatient(await _firstPartition.SqlServerFhirDataStore.GetAsync(key, CancellationToken.None), id, "AlphaUpdated", "2");
            AssertPatient(await _secondPartition.SqlServerFhirDataStore.GetAsync(key, CancellationToken.None), id, "Beta", "1");
            Assert.Null(await store.GetAsync(key, CancellationToken.None));
        }

        /// <summary>
        /// Searches independently seeded databases through generated SQL and the ID lookup shortcut.
        /// </summary>
        [Theory(Skip = "Test won't run in PR until cross DB queries are a selectable setting when making a SQL Server")]
        [InlineData("family")]
        [InlineData("_id")]
        public async Task GivenMultiplePartitions_WhenSearchServiceSwitchesPartition_ThenOnlySelectedDatabaseIsSearched(string parameter)
        {
            // Arrange
            string id = Guid.NewGuid().ToString();
            await _firstPartition.SqlServerFhirDataStore.UpsertAsync(CreatePatient(_firstPartition, id, "Alpha"), CancellationToken.None);
            await _secondPartition.SqlServerFhirDataStore.UpsertAsync(CreatePatient(_secondPartition, id, "Beta"), CancellationToken.None);
            var searchService = _application.GetRequiredService<ISearchService>();
            var query = new[] { Tuple.Create(parameter, parameter == "_id" ? id : "Alpha,Beta") };

            // Act / Assert
            foreach (var (partition, family) in new[] { ("alpha", "Alpha"), ("beta", "Beta"), ("alpha", "Alpha") })
            {
                SearchResult result = await RunInPartitionAsync(partition, () => searchService.SearchAsync("Patient", query, CancellationToken.None));
                Assert.Empty(result.UnsupportedSearchParameters);
                AssertPatient(Assert.Single(result.Results).Resource, id, family, "1");
            }

            SearchResult defaultResult = await searchService.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(defaultResult.Results);
        }

        private static ResourceWrapperOperation CreatePatient(SqlServerFhirStorageTestsFixture fixture, string id, string family)
        {
            var patient = new Patient
            {
                Id = id,
                Meta = new Meta { VersionId = "1", LastUpdated = DateTimeOffset.UtcNow },
                Name = { new HumanName { Family = family } },
            };
            var searchParameter = fixture.GetRequiredService<SearchParameterDefinitionManager>().GetSearchParameter("Patient", "family");
            var wrapper = new ResourceWrapper(
                patient.ToResourceElement(),
                new RawResource(new FhirJsonSerializer().SerializeToString(patient), FhirResourceFormat.Json, isMetaSet: true),
                new ResourceRequest("PUT"),
                deleted: false,
                new[] { new SearchIndexEntry(searchParameter, new StringSearchValue(family)) },
                compartmentIndices: null,
                lastModifiedClaims: null,
                searchParameterHash: "hash");
            return new ResourceWrapperOperation(wrapper, true, true, null, false, false, bundleResourceContext: null);
        }

        private static void AssertPatient(ResourceWrapper wrapper, string id, string family, string version)
        {
            Assert.NotNull(wrapper);
            Assert.Equal(id, wrapper.ResourceId);
            Assert.Equal(version, wrapper.Version);
            var patient = new FhirJsonParser().Parse<Patient>(wrapper.RawResource.Data);
            Assert.Equal(family, Assert.Single(patient.Name).Family);
        }

        private Task<T> RunInPartitionAsync<T>(string partition, Func<Task<T>> operation)
        {
            var context = new FhirRequestContext(
                "GET",
                "https://localhost/Patient",
                "https://localhost/",
                Guid.NewGuid().ToString(),
                new Dictionary<string, StringValues>(),
                new Dictionary<string, StringValues>())
            {
                Partition = _application.GetPartition(partition),
                Principal = new ClaimsPrincipal(new ClaimsIdentity()),
            };
            return _application.RunInRequestScopeAsync(context, operation);
        }
    }
}
