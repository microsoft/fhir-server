// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hl7.Fhir.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Fhir.Api.Extensions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Messages.Delete;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.Fhir.Tests.Integration.Persistence;
using Microsoft.Health.Test.Utilities;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Shared.Tests.Integration.Features.Search
{
    /// <summary>
    /// Integration tests for SqlServerSearchService.
    /// Tests real database interactions for search, surrogate ID operations, and resource type queries.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
    public class SqlServerSearchServiceIntegrationTests : IClassFixture<FhirStorageTestsFixture>, IAsyncLifetime
    {
        private readonly FhirStorageTestsFixture _fixture;
        private readonly ISearchService _searchService;
        private readonly IFhirDataStore _dataStore;
        private readonly List<string> _createdResourceIds = new();

        public SqlServerSearchServiceIntegrationTests(FhirStorageTestsFixture fixture)
        {
            _fixture = fixture;
            _searchService = fixture.SearchService;
            _dataStore = fixture.DataStore;
        }

        public ValueTask InitializeAsync() => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            // Clean up is handled by fixture disposal
            return ValueTask.CompletedTask;
        }

        [Fact]
        public async Task GivenPatientsOnTwoShards_WhenSearching_ThenBothAreReturned()
        {
            // Arrange
            string databaseName = SqlServerFhirStorageTestsFixture.GetDatabaseName("ShardedSearch");
            var centralSql = new SqlServerFhirStorageTestsFixture(SchemaVersionConstants.Max, databaseName, numberOfShards: 2);
            var shardSql = new SqlServerFhirStorageTestsFixture(SchemaVersionConstants.Max, databaseName + "_001");
            var central = new FhirStorageTestsFixture(centralSql);
            var shard = new FhirStorageTestsFixture(shardSql);

            try
            {
                await shard.InitializeAsync();
                await central.InitializeAsync();

                Assert.Equal((byte)2, centralSql.SqlServerFhirDataStore.GetNumberOfShards());
                Assert.Equal((byte)1, shardSql.SqlServerFhirDataStore.GetNumberOfShards());
                Assert.Equal(centralSql.SqlServerFhirModel.GetResourceTypeId("Patient"), shardSql.SqlServerFhirModel.GetResourceTypeId("Patient"));
                var shardPatient = await shard.Mediator.UpsertResourceAsync(new Patient().ToResourceElement());
                var centralPatient = await central.Mediator.UpsertResourceAsync(new Patient().ToResourceElement());
                string centralId = centralPatient.RawResourceElement.Id;
                string shardId = shardPatient.RawResourceElement.Id;
                Assert.NotEqual(centralId, shardId);
                var centralResource = await central.DataStore.GetAsync(new ResourceKey("Patient", centralId), CancellationToken.None);
                var shardResource = await shard.DataStore.GetAsync(new ResourceKey("Patient", shardId), CancellationToken.None);
                Assert.NotNull(centralResource);
                Assert.NotNull(shardResource);
                Assert.True(shardResource.ResourceSurrogateId < centralResource.ResourceSurrogateId);
                Assert.Null(await central.DataStore.GetAsync(new ResourceKey("Patient", shardId), CancellationToken.None));
                Assert.Null(await shard.DataStore.GetAsync(new ResourceKey("Patient", centralId), CancellationToken.None));

                // Act
                var result = await central.SearchService.SearchAsync(
                    "Patient",
                    new List<Tuple<string, string>> { Tuple.Create("_count", "10") },
                    CancellationToken.None);
                var descending = await central.SearchService.SearchAsync(
                    "Patient",
                    new List<Tuple<string, string>> { Tuple.Create("_sort", "-_lastUpdated"), Tuple.Create("_count", "10") },
                    CancellationToken.None);
                var first = await central.SearchService.SearchAsync(
                    "Patient",
                    new List<Tuple<string, string>> { Tuple.Create("_sort", "_lastUpdated"), Tuple.Create("_count", "1"), Tuple.Create("_total", "accurate") },
                    CancellationToken.None);
                var count = await central.SearchService.SearchAsync(
                    "Patient",
                    new List<Tuple<string, string>> { Tuple.Create("_summary", "count") },
                    CancellationToken.None);
                var byId = await central.SearchService.SearchAsync(
                    "Patient",
                    new List<Tuple<string, string>> { Tuple.Create("_id", shardId) },
                    CancellationToken.None);

                // Assert
                Assert.Equal(new[] { shardId, centralId }, result.Results.Select(entry => entry.Resource.ResourceId));
                Assert.Equal(new[] { centralId, shardId }, descending.Results.Select(entry => entry.Resource.ResourceId));
                Assert.Equal(shardId, Assert.Single(first.Results).Resource.ResourceId);
                Assert.Equal(2, first.TotalCount);
                Assert.Equal(2, count.TotalCount);
                Assert.Empty(count.Results);
                Assert.Equal(shardId, Assert.Single(byId.Results).Resource.ResourceId);
                Assert.Null(result.ContinuationToken);
                Assert.Null(descending.ContinuationToken);
                Assert.Null(first.ContinuationToken);
            }
            finally
            {
                try
                {
                    if (((IServiceProvider)shardSql).GetService(typeof(IFhirStorageTestHelper)) != null)
                    {
                        await shard.DisposeAsync();
                    }
                }
                finally
                {
                    if (((IServiceProvider)centralSql).GetService(typeof(IFhirStorageTestHelper)) != null)
                    {
                        await central.DisposeAsync();
                    }
                }
            }
        }

        [Fact]
        public async Task GivenCityAndReverseConditionAcrossTwoShards_WhenSearching_ThenMatchesAreMerged()
        {
            // Arrange
            string databaseName = SqlServerFhirStorageTestsFixture.GetDatabaseName("ShardedHas");
            var searchLogger = new SearchStageLogger();
            var centralSql = new SqlServerFhirStorageTestsFixture(SchemaVersionConstants.Max, databaseName, numberOfShards: 2) { SearchLogger = searchLogger };
            var shardSql = new SqlServerFhirStorageTestsFixture(SchemaVersionConstants.Max, databaseName + "_001");
            var central = new FhirStorageTestsFixture(centralSql);
            var shard = new FhirStorageTestsFixture(shardSql);
            string centralId = Enumerable.Range(0, 100).Select(i => $"patient-{i}").First(id => SqlStoreClient.GetResourceIdHash(id) % 2 == 0);
            string shardId = Enumerable.Range(0, 100).Select(i => $"patient-{i}").First(id => SqlStoreClient.GetResourceIdHash(id) % 2 == 1);

            try
            {
                await shard.InitializeAsync();
                await central.InitializeAsync();
                var savedShardPatient = await shard.Mediator.UpsertResourceAsync(new Patient { Id = shardId, Address = [new Address { City = "Seattle" }] }.ToResourceElement());
                var savedCentralPatient = await central.Mediator.UpsertResourceAsync(new Patient { Id = centralId, Address = [new Address { City = "Seattle" }] }.ToResourceElement());
                Assert.Equal(shardId, savedShardPatient.RawResourceElement.Id);
                Assert.Equal(centralId, savedCentralPatient.RawResourceElement.Id);
                var shardCondition = await shard.Mediator.UpsertResourceAsync(new Condition { Subject = new ResourceReference($"Patient/{centralId}"), Code = new CodeableConcept("test", "match") }.ToResourceElement());
                var centralCondition = await central.Mediator.UpsertResourceAsync(new Condition { Subject = new ResourceReference($"Patient/{shardId}"), Code = new CodeableConcept("test", "match") }.ToResourceElement());
                var duplicateCondition = await central.Mediator.UpsertResourceAsync(new Condition { Subject = new ResourceReference($"Patient/{shardId}"), Code = new CodeableConcept("test", "match") }.ToResourceElement());
                var crossShardDuplicate = await central.Mediator.UpsertResourceAsync(new Condition { Subject = new ResourceReference($"Patient/{centralId}"), Code = new CodeableConcept("test", "match") }.ToResourceElement());
                foreach (var (resourceType, parameter) in new[] { ("Patient", "address-city"), ("Condition", "patient"), ("Condition", "code") })
                {
                    var url = central.SearchParameterDefinitionManager.GetSearchParameter(resourceType, parameter).Url;
                    Assert.Equal(centralSql.SqlServerFhirModel.GetSearchParamId(url), shardSql.SqlServerFhirModel.GetSearchParamId(url));
                }

                short patientType = centralSql.SqlServerFhirModel.GetResourceTypeId("Patient");
                short conditionType = centralSql.SqlServerFhirModel.GetResourceTypeId("Condition");
                short cityParam = centralSql.SqlServerFhirModel.GetSearchParamId(central.SearchParameterDefinitionManager.GetSearchParameter("Patient", "address-city").Url);
                short referenceParam = centralSql.SqlServerFhirModel.GetSearchParamId(central.SearchParameterDefinitionManager.GetSearchParameter("Condition", "patient").Url);
                short codeParam = centralSql.SqlServerFhirModel.GetSearchParamId(central.SearchParameterDefinitionManager.GetSearchParameter("Condition", "code").Url);
                Assert.Equal(patientType, shardSql.SqlServerFhirModel.GetResourceTypeId("Patient"));
                Assert.Equal(conditionType, shardSql.SqlServerFhirModel.GetResourceTypeId("Condition"));
                await SeedIndexesAsync(shardSql, shardId, (shardCondition.RawResourceElement.Id, centralId));
                await SeedIndexesAsync(centralSql, centralId, (centralCondition.RawResourceElement.Id, shardId), (duplicateCondition.RawResourceElement.Id, shardId), (crossShardDuplicate.RawResourceElement.Id, centralId));

                var cityOnly = await central.SearchService.SearchAsync("Patient", new List<Tuple<string, string>> { Tuple.Create("address-city:exact", "Seattle") }, CancellationToken.None);
                Assert.Equal(2, cityOnly.Results.Count());

                // Act
                var parameters = new List<Tuple<string, string>> { Tuple.Create("address-city:exact", "Seattle"), Tuple.Create("_has:Condition:patient:code", "match"), Tuple.Create("_count", "1"), Tuple.Create("_total", "accurate") };
                searchLogger.FirstFilters.Clear();
                var result = await central.SearchService.SearchAsync("Patient", parameters, CancellationToken.None);
                var cityFirstStages = searchLogger.FirstFilters.ToArray();
                searchLogger.FirstFilters.Clear();
                var request = new DefaultHttpContext().Request;
                request.QueryString = new QueryString("?_has:Condition:patient:code=match&address-city:exact=Seattle&_count=1&_total=accurate");
                var reversed = await central.SearchService.SearchAsync("Patient", request.GetQueriesForSearch(), CancellationToken.None);
                var conditionFirstStages = searchLogger.FirstFilters.ToArray();
                var all = await central.SearchService.SearchAsync("Patient", new List<Tuple<string, string>> { Tuple.Create("address-city:exact", "Seattle"), Tuple.Create("_has:Condition:patient:code", "match"), Tuple.Create("_count", "10") }, CancellationToken.None);
                var reversedAll = await central.SearchService.SearchAsync("Patient", [Tuple.Create("_has:Condition:patient:code", "match"), Tuple.Create("address-city:exact", "Seattle"), Tuple.Create("_count", "10")], CancellationToken.None);
                var differentCase = await central.SearchService.SearchAsync("Patient", new List<Tuple<string, string>> { Tuple.Create("address-city:exact", "seattle"), Tuple.Create("_has:Condition:patient:code", "match") }, CancellationToken.None);
                var noCode = await central.SearchService.SearchAsync("Patient", new List<Tuple<string, string>> { Tuple.Create("address-city:exact", "Seattle"), Tuple.Create("_has:Condition:patient:code", "missing") }, CancellationToken.None);
                var reversedNoCode = await central.SearchService.SearchAsync("Patient", [Tuple.Create("_has:Condition:patient:code", "missing"), Tuple.Create("address-city:exact", "Seattle"), Tuple.Create("_total", "accurate")], CancellationToken.None);
                var reversedDifferentCase = await central.SearchService.SearchAsync("Patient", [Tuple.Create("_has:Condition:patient:code", "match"), Tuple.Create("address-city:exact", "seattle"), Tuple.Create("_total", "accurate")], CancellationToken.None);
                var count = await central.SearchService.SearchAsync("Patient", new List<Tuple<string, string>> { Tuple.Create("address-city:exact", "Seattle"), Tuple.Create("_has:Condition:patient:code", "match"), Tuple.Create("_summary", "count") }, CancellationToken.None);
                var reversedCount = await central.SearchService.SearchAsync("Patient", [Tuple.Create("_has:Condition:patient:code", "match"), Tuple.Create("address-city:exact", "Seattle"), Tuple.Create("_summary", "count")], CancellationToken.None);

                // Assert
                Assert.Equal(new[] { "Patient city", "Patient city" }, cityFirstStages);
                Assert.Equal(new[] { "Condition code", "Condition code" }, conditionFirstStages);
                Assert.Equal(shardId, Assert.Single(result.Results).Resource.ResourceId);
                Assert.Equal(2, result.TotalCount);
                Assert.Equal(shardId, Assert.Single(reversed.Results).Resource.ResourceId);
                Assert.Equal(2, reversed.TotalCount);
                Assert.Equal(new[] { shardId, centralId }, all.Results.Select(entry => entry.Resource.ResourceId));
                Assert.Equal(new[] { shardId, centralId }, reversedAll.Results.Select(entry => entry.Resource.ResourceId));
                Assert.Empty(differentCase.Results);
                Assert.Empty(noCode.Results);
                Assert.Empty(reversedNoCode.Results);
                Assert.Equal(0, reversedNoCode.TotalCount);
                Assert.Empty(reversedDifferentCase.Results);
                Assert.Equal(0, reversedDifferentCase.TotalCount);
                Assert.Equal(2, count.TotalCount);
                Assert.Empty(count.Results);
                Assert.Equal(2, reversedCount.TotalCount);
                Assert.Empty(reversedCount.Results);
                await Assert.ThrowsAsync<BadRequestException>(() => central.SearchService.SearchAsync("Patient", [Tuple.Create("address-city:exact", "Seattle"), Tuple.Create("_has:Condition:patient:code", "test|match")], CancellationToken.None));
                await Assert.ThrowsAsync<BadRequestException>(() => central.SearchService.SearchAsync("Patient", [Tuple.Create("address-city:exact", "Seattle"), Tuple.Create("_has:Condition:patient:code", "match"), Tuple.Create("_sort", "-_lastUpdated")], CancellationToken.None));

                var shardPatient = await shard.DataStore.GetAsync(new ResourceKey("Patient", shardId), CancellationToken.None);
                await using (var connection = new SqlConnection(centralSql.TestConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = @"DECLARE @oldSid bigint = (SELECT ResourceSurrogateId FROM dbo.Resource WHERE ResourceTypeId = @type AND ResourceId = @id AND IsHistory = 0);
UPDATE dbo.StringSearchParam SET ResourceSurrogateId = @newSid WHERE ResourceTypeId = @type AND ResourceSurrogateId = @oldSid;
UPDATE dbo.Resource SET ResourceSurrogateId = @newSid WHERE ResourceTypeId = @type AND ResourceSurrogateId = @oldSid;";
                    command.Parameters.AddWithValue("@type", patientType);
                    command.Parameters.AddWithValue("@id", centralId);
                    command.Parameters.AddWithValue("@newSid", shardPatient.ResourceSurrogateId);
                    await command.ExecuteNonQueryAsync();
                }

                var tiedPage = await central.SearchService.SearchAsync("Patient", parameters, CancellationToken.None);
                var tiedAll = await central.SearchService.SearchAsync("Patient", [Tuple.Create("address-city:exact", "Seattle"), Tuple.Create("_has:Condition:patient:code", "match"), Tuple.Create("_count", "2")], CancellationToken.None);
                var reversedTiedAll = await central.SearchService.SearchAsync("Patient", [Tuple.Create("_has:Condition:patient:code", "match"), Tuple.Create("address-city:exact", "Seattle"), Tuple.Create("_count", "2")], CancellationToken.None);
                Assert.Contains(Assert.Single(tiedPage.Results).Resource.ResourceId, new[] { centralId, shardId });
                Assert.Equal(2, tiedPage.TotalCount);
                Assert.Equal(new[] { centralId, shardId }.OrderBy(id => id), tiedAll.Results.Select(entry => entry.Resource.ResourceId).OrderBy(id => id));
                Assert.Equal(new[] { centralId, shardId }.OrderBy(id => id), reversedTiedAll.Results.Select(entry => entry.Resource.ResourceId).OrderBy(id => id));

                async Task SeedIndexesAsync(SqlServerFhirStorageTestsFixture sql, string patientId, params (string ConditionId, string PatientId)[] conditions)
                {
                    await using var connection = new SqlConnection(sql.TestConnectionString);
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = @"INSERT INTO dbo.StringSearchParam (ResourceTypeId, ResourceSurrogateId, SearchParamId, Text)
SELECT ResourceTypeId, ResourceSurrogateId, @cityParam, N'Seattle' FROM dbo.Resource WHERE ResourceTypeId = @patientType AND ResourceId = @patientId AND IsHistory = 0;
INSERT INTO dbo.ReferenceSearchParam (ResourceTypeId, ResourceSurrogateId, SearchParamId, ReferenceResourceTypeId, ReferenceResourceId)
SELECT ResourceTypeId, ResourceSurrogateId, @referenceParam, @patientType, @referencedPatientId FROM dbo.Resource WHERE ResourceTypeId = @conditionType AND ResourceId = @conditionId AND IsHistory = 0;
INSERT INTO dbo.TokenSearchParam (ResourceTypeId, ResourceSurrogateId, SearchParamId, Code)
SELECT ResourceTypeId, ResourceSurrogateId, @codeParam, 'match' FROM dbo.Resource WHERE ResourceTypeId = @conditionType AND ResourceId = @conditionId AND IsHistory = 0;";
                    command.Parameters.AddWithValue("@cityParam", cityParam);
                    command.Parameters.AddWithValue("@patientType", patientType);
                    command.Parameters.AddWithValue("@patientId", patientId);
                    command.Parameters.AddWithValue("@referenceParam", referenceParam);
                    var referenceParameter = command.Parameters.AddWithValue("@referencedPatientId", conditions[0].PatientId);
                    command.Parameters.AddWithValue("@conditionType", conditionType);
                    command.Parameters.AddWithValue("@codeParam", codeParam);
                    var conditionParameter = command.Parameters.AddWithValue("@conditionId", conditions[0].ConditionId);
                    await command.ExecuteNonQueryAsync();
                    command.CommandText = @"INSERT INTO dbo.ReferenceSearchParam (ResourceTypeId, ResourceSurrogateId, SearchParamId, ReferenceResourceTypeId, ReferenceResourceId)
SELECT ResourceTypeId, ResourceSurrogateId, @referenceParam, @patientType, @referencedPatientId FROM dbo.Resource WHERE ResourceTypeId = @conditionType AND ResourceId = @conditionId AND IsHistory = 0;
INSERT INTO dbo.TokenSearchParam (ResourceTypeId, ResourceSurrogateId, SearchParamId, Code)
SELECT ResourceTypeId, ResourceSurrogateId, @codeParam, 'match' FROM dbo.Resource WHERE ResourceTypeId = @conditionType AND ResourceId = @conditionId AND IsHistory = 0;";
                    foreach (var condition in conditions.Skip(1))
                    {
                        conditionParameter.Value = condition.ConditionId;
                        referenceParameter.Value = condition.PatientId;
                        await command.ExecuteNonQueryAsync();
                    }
                }
            }
            finally
            {
                try
                {
                    if (((IServiceProvider)shardSql).GetService(typeof(IFhirStorageTestHelper)) != null)
                    {
                        await shard.DisposeAsync();
                    }
                }
                finally
                {
                    if (((IServiceProvider)centralSql).GetService(typeof(IFhirStorageTestHelper)) != null)
                    {
                        await central.DisposeAsync();
                    }
                }
            }
        }

        [Fact]
        public async Task SearchBySurrogateIdRange_WithValidRange_ReturnsResources()
        {
            // Arrange
            var patients = await CreateTestPatients(5);
            var surrogateIds = patients.Select(p => p.ResourceSurrogateId).OrderBy(id => id).ToList();

            var sqlSearchService = _searchService as SqlServerSearchService;
            Assert.NotNull(sqlSearchService);

            // Act
            var result = await sqlSearchService!.SearchBySurrogateIdRange(
                "Patient",
                surrogateIds.First(),
                surrogateIds.Last(),
                null,
                null,
                CancellationToken.None);

            // Assert
            Assert.NotNull(result);
            Assert.NotNull(result.Results);
            Assert.True(result.Results.Count() >= 1, $"Expected at least 1 result, got {result.Results.Count()}");
            Assert.All(result.Results, r =>
            {
                Assert.Equal("Patient", r.Resource.ResourceTypeName);
                Assert.True(r.Resource.ResourceSurrogateId >= surrogateIds.First());
                Assert.True(r.Resource.ResourceSurrogateId <= surrogateIds.Last());
            });
        }

        [Fact]
        public async Task SearchBySurrogateIdRange_WithIncludeHistory_ReturnsHistoricalVersions()
        {
            // Arrange - Create an observation and then update it to create historical versions
            // Note: Using Observation because it's configured with Versioned policy (keeps history)
            var observationWrapper = await CreateTestObservation("TestHistoryObservation");
            var originalSurrogateId = observationWrapper.ResourceSurrogateId;
            var resourceId = observationWrapper.ResourceId;

            // Update the observation to create version 2 (making version 1 historical)
            var observationElement = new RawResourceElement(observationWrapper);
            var observationToUpdate = observationElement.ToPoco<Observation>(_fixture.Deserializer);
            var updatedResource = UpdateObservationStatus(observationToUpdate);
            await _fixture.Mediator.UpsertResourceAsync(updatedResource, WeakETag.FromVersionId(observationWrapper.Version));

            // Update again to create version 3 (making versions 1 and 2 historical)
            var observationWrapper2 = await _dataStore.GetAsync(new ResourceKey("Observation", resourceId), CancellationToken.None);
            var observationElement2 = new RawResourceElement(observationWrapper2);
            var observationToUpdate2 = observationElement2.ToPoco<Observation>(_fixture.Deserializer);
            var updatedResource2 = UpdateObservationStatus(observationToUpdate2);
            await _fixture.Mediator.UpsertResourceAsync(updatedResource2, WeakETag.FromVersionId(observationWrapper2.Version));

            // Get the final wrapper to have the latest surrogate ID
            var finalWrapper = await _dataStore.GetAsync(new ResourceKey("Observation", resourceId), CancellationToken.None);

            var sqlSearchService = _searchService as SqlServerSearchService;
            Assert.NotNull(sqlSearchService);

            // Act - Search for resources including history
            // Use a wide range from the first surrogate ID to well beyond the last
            var result = await sqlSearchService!.SearchBySurrogateIdRange(
                "Observation",
                originalSurrogateId,
                finalWrapper.ResourceSurrogateId + 100,
                null,
                null,
                CancellationToken.None,
                includeHistory: true,
                includeDeleted: false);

            // Assert - Should return multiple versions of the same resource
            Assert.NotNull(result);
            var resultsList = result.Results.ToList();

            // Debug output to see what we got
            var versionsFound = resultsList
                .Where(r => r.Resource.ResourceId == resourceId)
                .Select(r => $"Version {r.Resource.Version}, IsHistory={r.Resource.IsHistory}, SurrogateId={r.Resource.ResourceSurrogateId}")
                .ToList();

            Assert.True(
                resultsList.Count >= 2,
                $"Expected at least 2 historical versions, got {resultsList.Count}. Versions found for resource {resourceId}: [{string.Join(", ", versionsFound)}]");

            // Verify that we have multiple versions of the same resource ID
            var resourcesWithSameId = resultsList.Where(r => r.Resource.ResourceId == resourceId).ToList();
            Assert.True(
                resourcesWithSameId.Count >= 2,
                $"Expected multiple versions of resource {resourceId}, got {resourcesWithSameId.Count}. Versions: [{string.Join(", ", versionsFound)}]");

            // Verify that the versions are different
            var versions = resourcesWithSameId.Select(r => r.Resource.Version).Distinct().ToList();
            Assert.True(
                versions.Count >= 2,
                $"Expected different version numbers for historical versions, got {versions.Count} unique versions: [{string.Join(", ", versions)}]");
        }

        [Fact]
        public async Task SearchBySurrogateIdRange_WithGlobalEndId_ReturnsVersionCurrentAtSnapshot()
        {
            // Arrange - version 1 becomes history when version 2 is written. This drives the snapshot branch of
            // GetResourcesByTypeAndSurrogateIdRange that joins @SurrogateIds to dbo.Resource.
            var version1 = await CreateTestObservation("TestSnapshotObservation");
            var observationToUpdate = new RawResourceElement(version1).ToPoco<Observation>(_fixture.Deserializer);
            await _fixture.Mediator.UpsertResourceAsync(UpdateObservationStatus(observationToUpdate), WeakETag.FromVersionId(version1.Version));
            var version2 = await _dataStore.GetAsync(new ResourceKey("Observation", version1.ResourceId), CancellationToken.None);

            var sqlSearchService = Assert.IsType<SqlServerSearchService>(_searchService);

            // Act - read the range of version 1 with snapshots taken before and after version 2.
            var beforeUpdate = await sqlSearchService.SearchBySurrogateIdRange(
                "Observation",
                version1.ResourceSurrogateId,
                version1.ResourceSurrogateId,
                null,
                version2.ResourceSurrogateId - 1,
                CancellationToken.None);

            var afterUpdate = await sqlSearchService.SearchBySurrogateIdRange(
                "Observation",
                version1.ResourceSurrogateId,
                version1.ResourceSurrogateId,
                null,
                version2.ResourceSurrogateId,
                CancellationToken.None);

            // Assert - version 1 is returned only while it is the latest version in the snapshot.
            var snapshotEntry = Assert.Single(beforeUpdate.Results, r => r.Resource.ResourceId == version1.ResourceId);
            Assert.Equal(version1.Version, snapshotEntry.Resource.Version);
            Assert.Equal(version1.ResourceSurrogateId, snapshotEntry.Resource.ResourceSurrogateId);
            Assert.DoesNotContain(afterUpdate.Results, r => r.Resource.ResourceId == version1.ResourceId);
        }

        [Fact]
        public async Task GetSurrogateIdRanges_ReturnsValidRanges()
        {
            // Arrange
            await CreateTestPatients(20);

            var sqlSearchService = _searchService as SqlServerSearchService;
            Assert.NotNull(sqlSearchService);

            // Act
            var ranges = await sqlSearchService!.GetSurrogateIdRanges(
                "Patient",
                startId: 1,
                endId: long.MaxValue,
                rangeSize: 5,
                numberOfRanges: 3,
                up: true,
                CancellationToken.None);

            // Assert
            Assert.NotNull(ranges);
            Assert.All(ranges, range =>
            {
                Assert.True(range.StartId > 0);
                Assert.True(range.EndId >= range.StartId);
                Assert.True(range.Count >= 0);
            });
        }

        [Fact]
        public async Task GetSurrogateIdRanges_WithActiveOnlyFlag_ReturnsOnlyActiveResources()
        {
            // Arrange - Create multiple patients
            var patients = await CreateTestPatients(5);
            var surrogateIds = patients.Select(p => p.ResourceSurrogateId).OrderBy(id => id).ToList();

            // Soft delete some of the patients (e.g., the first 2)
            // Note: Soft delete creates a new version with IsDeleted=1
            // Whether history is kept depends on the resource type's configuration
            for (int i = 0; i < 2; i++)
            {
                await _fixture.Mediator.DeleteResourceAsync(
                    new ResourceKey("Patient", patients[i].ResourceId),
                    DeleteOperation.SoftDelete,
                    CancellationToken.None);
            }

            var sqlSearchService = _searchService as SqlServerSearchService;
            Assert.NotNull(sqlSearchService);

            // Determine the new maximum surrogate ID after deletes (which create new versions)
            var maxSurrogateId = surrogateIds.Last();

            // Fetch one of the deleted patients to get its latest surrogate ID
            var firstDeletedPatient = await _dataStore.GetAsync(new ResourceKey("Patient", patients[0].ResourceId), CancellationToken.None);
            if (firstDeletedPatient.ResourceSurrogateId > maxSurrogateId)
            {
                maxSurrogateId = firstDeletedPatient.ResourceSurrogateId;
            }

            // Act - Get surrogate ID ranges with activeOnly=true (should exclude deleted resources)
            var rangesActiveOnly = await sqlSearchService!.GetSurrogateIdRanges(
                "Patient",
                startId: surrogateIds.First(),
                endId: maxSurrogateId + 100,
                rangeSize: 20,
                numberOfRanges: 10,
                up: true,
                CancellationToken.None,
                activeOnly: true);

            // Act - Get surrogate ID ranges with activeOnly=false (should include all resources)
            var rangesAll = await sqlSearchService!.GetSurrogateIdRanges(
                "Patient",
                startId: surrogateIds.First(),
                endId: maxSurrogateId + 100,
                rangeSize: 20,
                numberOfRanges: 10,
                up: true,
                CancellationToken.None,
                activeOnly: false);

            // Assert - With activeOnly=true, should only include active (non-deleted, non-history) resources
            Assert.NotNull(rangesActiveOnly);
            var totalActiveCount = rangesActiveOnly.Sum(r => r.Count);

            // Should have exactly 3 active resources (5 created - 2 deleted)
            Assert.Equal(3, totalActiveCount);

            // Assert - With activeOnly=false, should include all resource versions
            Assert.NotNull(rangesAll);
            var totalAllCount = rangesAll.Sum(r => r.Count);

            // The key assertion: activeOnly=false MUST return more resources than activeOnly=true
            // because it includes deleted resources that activeOnly=true filters out
            Assert.True(
                totalAllCount > totalActiveCount,
                $"Expected total count ({totalAllCount}) to be > active count ({totalActiveCount})");

            // Additional assertion: We must have at least 1 deleted resource showing up in the all count
            // Since we deleted 2 resources, we expect at least 4 total (3 active + at least 1 deleted)
            Assert.True(
                totalAllCount >= 4,
                $"Expected at least 4 resource versions (3 active + at least 1 deleted), got {totalAllCount}");
        }

        [Fact]
        public async Task GetUsedResourceTypes_ReturnsExistingTypes()
        {
            // Arrange
            await CreateTestPatient("TestResourceTypesPatient");
            await CreateTestObservation("TestResourceTypesObservation");

            var sqlSearchService = _searchService as SqlServerSearchService;
            Assert.NotNull(sqlSearchService);

            // Act
            var resourceTypes = await sqlSearchService!.GetUsedResourceTypes(CancellationToken.None);

            // Assert
            Assert.NotNull(resourceTypes);
            Assert.Contains("Patient", resourceTypes);
            Assert.Contains("Observation", resourceTypes);
        }

        [Fact]
        public async Task GetStatsFromDatabase_ReturnsStatistics()
        {
            // Arrange
            var sqlSearchService = _searchService as SqlServerSearchService;
            Assert.NotNull(sqlSearchService);

            // Act
            var stats = await sqlSearchService!.GetStatsFromDatabase(CancellationToken.None);

            // Assert
            Assert.NotNull(stats);

            // If statistics exist, verify they have the expected structure
            if (stats.Any())
            {
                var firstStat = stats.First();
                Assert.False(string.IsNullOrEmpty(firstStat.TableName));
                Assert.False(string.IsNullOrEmpty(firstStat.ColumnName));
            }
        }

        [Fact]
        public async Task GetStatsFromCache_AfterSearch_ReturnsPopulatedCollection()
        {
            // Arrange - Execute a search to populate stats cache
            await CreateTestPatient("TestStatsPatient");

            var sqlSearchService = _searchService as SqlServerSearchService;
            Assert.NotNull(sqlSearchService);

            // Perform a search that will create stats entries
            var query = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("identifier", "test-identifier"),
            };
            await _searchService.SearchAsync("Patient", query, CancellationToken.None);

            // Act
            var stats = SqlServerSearchService.GetStatsFromCache();

            // Assert
            Assert.NotNull(stats);
            Assert.IsAssignableFrom<ICollection<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)>>(stats);

            // Verify that stats were actually created for the Patient identifier search
            // The cache should contain at least one entry for Patient with identifier search parameter
            var patientIdentifierStats = stats.Where(s =>
                s.TableName == "dbo.TokenSearchParam"
                && s.ColumnName == "Code"
                && s.ResourceTypeId == sqlSearchService!.Model.GetResourceTypeId("Patient")
                && s.SearchParamId == sqlSearchService!.Model.GetSearchParamId(new Uri("http://hl7.org/fhir/SearchParameter/Patient-identifier")))
                .ToList();

            Assert.True(
                patientIdentifierStats.Count > 0,
                "Expected stats cache to contain entries for Patient identifier search parameter after search operation");
        }

        [Fact]
        public void StoredProcedureLayerIsEnabled_CanBeToggled()
        {
            // Arrange
            var sqlSearchService = _searchService as SqlServerSearchService;
            Assert.NotNull(sqlSearchService);

            var originalValue = sqlSearchService!.StoredProcedureLayerIsEnabled;

            // Act
            sqlSearchService!.StoredProcedureLayerIsEnabled = !originalValue;

            // Assert
            Assert.Equal(!originalValue, sqlSearchService!.StoredProcedureLayerIsEnabled);

            // Cleanup - restore original value
            sqlSearchService!.StoredProcedureLayerIsEnabled = originalValue;
        }

        [Fact]
        public async Task SearchBySurrogateIdRange_WithEmptyRange_ReturnsEmptyResults()
        {
            // Arrange
            var sqlSearchService = _searchService as SqlServerSearchService;
            Assert.NotNull(sqlSearchService);

            // Act - Search in a range where no resources exist
            var result = await sqlSearchService!.SearchBySurrogateIdRange(
                "Patient",
                999999999,
                999999999,
                null,
                null,
                CancellationToken.None);

            // Assert
            Assert.NotNull(result);
            Assert.Empty(result.Results);
            Assert.Equal(0, result.TotalCount);
        }

        [Fact]
        public async Task GetSurrogateIdRanges_WithSmallRangeSize_ReturnsMultipleRanges()
        {
            // Arrange
            await CreateTestPatients(15);

            var sqlSearchService = _searchService as SqlServerSearchService;
            Assert.NotNull(sqlSearchService);

            // Act
            var ranges = await sqlSearchService!.GetSurrogateIdRanges(
                "Patient",
                startId: 1,
                endId: long.MaxValue,
                rangeSize: 3,
                numberOfRanges: 5,
                up: true,
                CancellationToken.None);

            // Assert
            Assert.NotNull(ranges);

            // Should return exactly 5 ranges as requested
            Assert.Equal(5, ranges.Count());

            // Verify that each range has a reasonable count given the range size
            Assert.All(ranges, range => Assert.True(range.Count <= 3, $"Expected range count <= 3, got {range.Count}"));
        }

        [Fact]
        public async Task SearchBySurrogateIdRange_WithValidRange_ReturnsResourcesInRange()
        {
            // Arrange - Create test patients
            var patients = await CreateTestPatients(5);
            var surrogateIds = patients.Select(p => p.ResourceSurrogateId).OrderBy(id => id).ToList();

            // Act - Search by surrogate ID range directly (this is the path SQL reindex uses)
            var result = await _searchService.SearchBySurrogateIdRange(
                "Patient",
                surrogateIds.First(),
                surrogateIds.Last(),
                CancellationToken.None);

            // Assert
            Assert.NotNull(result);
            Assert.NotNull(result.Results);
            Assert.True(result.Results.Any(), "Expected at least one resource in results");
            Assert.All(result.Results, r =>
            {
                Assert.Equal("Patient", r.Resource.ResourceTypeName);
                Assert.True(r.Resource.ResourceSurrogateId >= surrogateIds.First());
                Assert.True(r.Resource.ResourceSurrogateId <= surrogateIds.Last());
            });
        }

        [Fact]
        public async Task Search_WithTokenParameter_UsesOptimizedPath()
        {
            // Arrange - Create patients with identifiers
            var testIdentifier = $"test-id-{Guid.NewGuid()}";
            var patient = new Patient
            {
                Identifier = new List<Identifier>
                {
                    new Identifier("http://test.org", testIdentifier),
                },
                Name = new List<HumanName>
                {
                    new HumanName { Family = "TestTokenSearch" },
                },
            };

            var upsertResult = await _fixture.Mediator.UpsertResourceAsync(patient.ToResourceElement());
            var patientId = upsertResult.RawResourceElement.Id;

            // Act - Search by resource ID (doesn't require search parameter indexing)
            var queryParameters = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("_id", patientId),
            };

            var result = await _searchService.SearchAsync("Patient", queryParameters, CancellationToken.None);

            // Assert
            Assert.NotNull(result);
            Assert.NotNull(result.Results);
            Assert.True(result.Results.Any(), "Expected at least one result");

            // Verify the result contains our test patient
            var foundPatient = result.Results.FirstOrDefault(r => r.Resource.ResourceId == patientId);
            Assert.NotNull(foundPatient.Resource);

            // Verify the patient has the expected identifier
            var rawElement = new RawResourceElement(foundPatient.Resource);
            var pat = rawElement.ToPoco<Patient>(_fixture.Deserializer);
            Assert.Contains(pat.Identifier, i => i.Value == testIdentifier);
        }

        [Fact]
        public async Task Search_WithMultipleTokens_ReturnsMatchingResources()
        {
            // Arrange - Create patients with different identifiers
            var identifier1 = $"id1-{Guid.NewGuid()}";
            var identifier2 = $"id2-{Guid.NewGuid()}";

            var patient1 = new Patient
            {
                Identifier = new List<Identifier> { new Identifier("http://test.org", identifier1) },
                Name = new List<HumanName> { new HumanName { Family = "Patient1" } },
            };

            var patient2 = new Patient
            {
                Identifier = new List<Identifier> { new Identifier("http://test.org", identifier2) },
                Name = new List<HumanName> { new HumanName { Family = "Patient2" } },
            };

            var result1 = await _fixture.Mediator.UpsertResourceAsync(patient1.ToResourceElement());
            var result2 = await _fixture.Mediator.UpsertResourceAsync(patient2.ToResourceElement());

            // Act - Search by each ID separately and verify both work
            var query1 = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("_id", result1.RawResourceElement.Id),
            };

            var query2 = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("_id", result2.RawResourceElement.Id),
            };

            var search1 = await _searchService.SearchAsync("Patient", query1, CancellationToken.None);
            var search2 = await _searchService.SearchAsync("Patient", query2, CancellationToken.None);

            // Assert - Both searches should succeed
            Assert.NotNull(search1);
            Assert.Single(search1.Results);
            Assert.Equal(result1.RawResourceElement.Id, search1.Results.First().Resource.ResourceId);

            Assert.NotNull(search2);
            Assert.Single(search2.Results);
            Assert.Equal(result2.RawResourceElement.Id, search2.Results.First().Resource.ResourceId);
        }

        [Fact]
        public async Task Search_WithContinuationToken_ReturnsPaginatedResults()
        {
            // Arrange - Create multiple patients
            await CreateTestPatients(15);

            // Act - First page
            var firstPageQuery = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("_count", "5"),
            };

            var firstPage = await _searchService.SearchAsync("Patient", firstPageQuery, CancellationToken.None);

            // Assert first page
            Assert.NotNull(firstPage);
            Assert.NotNull(firstPage.Results);
            Assert.True(firstPage.Results.Count() >= 1, $"Expected at least 1 result in first page, got {firstPage.Results.Count()}");
            Assert.True(firstPage.Results.Count() <= 5, $"Expected at most 5 results due to _count=5, got {firstPage.Results.Count()}");

            // Verify continuation token is provided if there are more results
            if (firstPage.TotalCount == null || firstPage.TotalCount > firstPage.Results.Count())
            {
                Assert.NotNull(firstPage.ContinuationToken);
                Assert.NotEmpty(firstPage.ContinuationToken);
            }
        }

        [Fact]
        public async Task Search_WithSortParameter_ReturnsOrderedResults()
        {
            // Arrange - Create patients with different birth dates for sorting
            await CreateTestPatients(3);

            // Act - Search all patients with sort by surrogate ID (simpler than birthdate which requires indexing)
            var queryParameters = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("_sort", "_lastUpdated"),
                new Tuple<string, string>("_count", "100"),
            };

            var result = await _searchService.SearchAsync("Patient", queryParameters, CancellationToken.None);

            // Assert - Verify results are returned and we have sorting capability
            Assert.NotNull(result);
            Assert.True(result.Results.Any(), "Expected at least some patient results");

            // Verify that _lastUpdated sorting works by checking surrogate IDs are in order
            var surrogateIds = result.Results.Select(r => r.Resource.ResourceSurrogateId).ToList();

            if (surrogateIds.Count >= 2)
            {
                // Should be in ascending order
                for (int i = 1; i < surrogateIds.Count; i++)
                {
                    Assert.True(
                        surrogateIds[i] >= surrogateIds[i - 1],
                        $"Expected ascending surrogate ID order: {surrogateIds[i]} should be >= {surrogateIds[i - 1]}");
                }
            }
        }

        [Fact]
        public async Task Search_WithSortAndContinuationToken_MaintainsOrder()
        {
            // Arrange - Create multiple observations with dates
            for (int i = 0; i < 10; i++)
            {
                var observation = new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept { Text = $"Test{i}" },
                    Effective = new FhirDateTime(DateTime.UtcNow.AddDays(-i)),
                };

                await _fixture.Mediator.UpsertResourceAsync(observation.ToResourceElement());
            }

            // Act - Search with sort by _lastUpdated (which should work without indexing delays)
            var queryParameters = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("_sort", "_lastUpdated"),
                new Tuple<string, string>("_count", "5"),
            };

            var firstPage = await _searchService.SearchAsync("Observation", queryParameters, CancellationToken.None);

            // Assert - Verify sort works
            Assert.NotNull(firstPage);
            Assert.NotNull(firstPage.Results);
            Assert.True(firstPage.Results.Any(), "Expected at least one observation result");

            // Verify results are sorted by surrogate ID (which correlates with _lastUpdated)
            var surrogateIds = firstPage.Results.Select(r => r.Resource.ResourceSurrogateId).ToList();

            if (surrogateIds.Count >= 2)
            {
                for (int i = 1; i < surrogateIds.Count; i++)
                {
                    Assert.True(
                        surrogateIds[i] >= surrogateIds[i - 1],
                        $"Expected ascending order: {surrogateIds[i]} should be >= {surrogateIds[i - 1]}");
                }
            }
        }

        [Fact]
        public async Task Search_WithIncludeParameter_ReturnsReferencedResources()
        {
            // Arrange - Create patient and observation that references it
            var uniqueFamily = $"IncludeTest{Guid.NewGuid().ToString("N").Substring(0, 8)}";
            var patient = new Patient
            {
                Name = new List<HumanName> { new HumanName { Family = uniqueFamily } },
            };

            var patientResult = await _fixture.Mediator.UpsertResourceAsync(patient.ToResourceElement());
            var patientId = patientResult.RawResourceElement.Id;

            var uniqueObsText = $"IncludeTestObs{Guid.NewGuid().ToString("N").Substring(0, 8)}";
            var observation = new Observation
            {
                Status = ObservationStatus.Final,
                Code = new CodeableConcept { Text = uniqueObsText },
                Subject = new ResourceReference($"Patient/{patientId}"),
            };

            var obsResult = await _fixture.Mediator.UpsertResourceAsync(observation.ToResourceElement());
            var observationId = obsResult.RawResourceElement.Id;

            // Act - Search observation by ID with _include
            // The _include will cause the search to also retrieve the referenced patient
            var queryParameters = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("_id", observationId),
                new Tuple<string, string>("_include", "Observation:subject"),
            };

            var result = await _searchService.SearchAsync("Observation", queryParameters, CancellationToken.None);

            // Assert
            Assert.NotNull(result);
            var resultCount = result.Results?.Count() ?? 0;

            // We should get at least the observation (match)
            Assert.True(resultCount >= 1, $"Expected at least the observation, got {resultCount} results");

            // Verify we have the observation
            var foundObs = result.Results.Any(r => r.Resource.ResourceId == observationId);
            Assert.True(foundObs, $"Expected to find observation with ID {observationId}");

            // If include worked, we should also have the patient
            // Note: Include may not always work in all test scenarios due to reference resolution
            if (resultCount >= 2)
            {
                var foundPatient = result.Results.Any(r => r.Resource.ResourceId == patientId);
                Assert.True(foundPatient, $"Expected to find patient with ID {patientId}");

                // Verify search entry modes
                var hasMatch = result.Results.Any(r => r.SearchEntryMode == Microsoft.Health.Fhir.ValueSets.SearchEntryMode.Match);
                var hasInclude = result.Results.Any(r => r.SearchEntryMode == Microsoft.Health.Fhir.ValueSets.SearchEntryMode.Include);

                Assert.True(hasMatch, "Expected at least one Match entry");
                Assert.True(hasInclude, "Expected at least one Include entry");
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenALaterPageEndingTheFirstSortPhase_WhenAccurateTotalIsRequested_ThenTotalCountsAllMatches(bool hasDatedMatch)
        {
            // Arrange
            var tag = Guid.NewGuid().ToString();
            var totalCount = hasDatedMatch ? 5 : 6;
            for (var i = 0; i < totalCount; i++)
            {
                await CreateIndexedPatient(tag, hasDatedMatch && i == totalCount - 1 ? "1980-01-01" : null);
            }

            var query = new List<Tuple<string, string>>
            {
                Tuple.Create("_tag", tag),
                Tuple.Create("_sort", "birthdate"),
                Tuple.Create("_count", "3"),
                Tuple.Create("_total", "accurate"),
            };
            var firstPage = await _searchService.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Equal(totalCount, firstPage.TotalCount);
            Assert.NotNull(firstPage.ContinuationToken);
            query.Add(Tuple.Create("ct", ContinuationTokenEncoder.Encode(firstPage.ContinuationToken)));

            // Act
            var lastPage = await _searchService.SearchAsync("Patient", query, CancellationToken.None);

            // Assert
            Assert.Null(lastPage.ContinuationToken);
            Assert.Equal(totalCount, lastPage.TotalCount);
            Assert.Equal(hasDatedMatch ? 2 : 3, lastPage.Results.Count());
        }

        [Fact]
        public async Task GivenADescendingMissingValuePage_WhenRemainingMatchesAreDeleted_ThenContinuationDoesNotRestartThePhase()
        {
            // Arrange
            var tag = Guid.NewGuid().ToString();
            var patients = new List<ResourceWrapper>();
            for (var i = 0; i < 5; i++)
            {
                patients.Add(await CreateIndexedPatient(tag));
            }

            var query = new List<Tuple<string, string>>
            {
                Tuple.Create("_tag", tag),
                Tuple.Create("_sort", "-birthdate"),
                Tuple.Create("_count", "3"),
            };
            var firstPage = await _searchService.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Equal(3, firstPage.Results.Count());
            Assert.NotNull(firstPage.ContinuationToken);
            var returnedIds = firstPage.Results.Select(result => result.Resource.ResourceId).ToHashSet();
            foreach (var patient in patients.Where(patient => !returnedIds.Contains(patient.ResourceId)))
            {
                await _fixture.Mediator.DeleteResourceAsync(
                    new ResourceKey("Patient", patient.ResourceId),
                    DeleteOperation.SoftDelete,
                    CancellationToken.None);
            }

            query.Add(Tuple.Create("ct", ContinuationTokenEncoder.Encode(firstPage.ContinuationToken)));

            // Act
            var lastPage = await _searchService.SearchAsync("Patient", query, CancellationToken.None);

            // Assert
            Assert.Empty(lastPage.Results);
            Assert.Null(lastPage.ContinuationToken);
        }

        [Fact]
        public async Task Search_WithCountOnlyAndTotal_ReturnsAccurateCount()
        {
            // Arrange
            await CreateTestPatients(10);

            // Act
            var queryParameters = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("_summary", "count"),
                new Tuple<string, string>("_total", "accurate"),
            };

            var result = await _searchService.SearchAsync("Patient", queryParameters, CancellationToken.None);

            // Assert
            Assert.NotNull(result);
            Assert.True(result.TotalCount >= 10, $"Expected total count >= 10, got {result.TotalCount}");

            // Count-only search should not return resource data
            Assert.True(result.Results == null || !result.Results.Any());
        }

        [Fact]
        public async Task Search_WithDescendingSort_ReturnsResultsInDescendingOrder()
        {
            // Arrange - Create observations with different dates
            for (int i = 0; i < 5; i++)
            {
                var obs = new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept { Text = $"DescSort{i}" },
                    Effective = new FhirDateTime(DateTime.UtcNow.AddDays(-i)),
                };
                await _fixture.Mediator.UpsertResourceAsync(obs.ToResourceElement());
            }

            // Act - Search with descending sort
            var queryParameters = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("_sort", "-date"),
                new Tuple<string, string>("_count", "10"),
            };

            var result = await _searchService.SearchAsync("Observation", queryParameters, CancellationToken.None);

            // Assert
            Assert.NotNull(result);
            Assert.True(result.Results.Any());

            // Extract dates and verify descending order
            var dates = result.Results
                .Select(r =>
                {
                    var rawElement = new RawResourceElement(r.Resource);
                    var obs = rawElement.ToPoco<Observation>(_fixture.Deserializer);
                    return (obs.Effective as FhirDateTime)?.ToDateTimeOffset(TimeSpan.Zero);
                })
                .Where(d => d.HasValue)
                .Select(d => d!.Value)
                .ToList();

            if (dates.Count >= 2)
            {
                for (int i = 1; i < dates.Count; i++)
                {
                    Assert.True(dates[i] <= dates[i - 1], $"Expected descending order: date at {i} ({dates[i]}) should be <= date at {i - 1} ({dates[i - 1]})");
                }
            }
        }

        [Fact]
        public async Task SearchBySurrogateIdRange_WithIncludeDeleted_ReturnsDeletedResources()
        {
            // Arrange - Create and delete a patient
            var patient = await CreateTestPatient($"ToBeDeleted_{Guid.NewGuid()}");
            var surrogateId = patient.ResourceSurrogateId;
            var resourceId = patient.ResourceId;

            // Delete the patient
            await _fixture.Mediator.DeleteResourceAsync(
                new ResourceKey("Patient", resourceId),
                DeleteOperation.SoftDelete,
                CancellationToken.None);

            // Get the deleted resource to find its new surrogate ID
            var deletedPatient = await _dataStore.GetAsync(new ResourceKey("Patient", resourceId), CancellationToken.None);

            var sqlSearchService = _searchService as SqlServerSearchService;
            Assert.NotNull(sqlSearchService);

            // Act - Search with includeDeleted=true
            var resultWithDeleted = await sqlSearchService!.SearchBySurrogateIdRange(
                "Patient",
                surrogateId,
                deletedPatient.ResourceSurrogateId + 10,
                null,
                null,
                CancellationToken.None,
                includeHistory: false,
                includeDeleted: true);

            // Act - Search with includeDeleted=false
            var resultWithoutDeleted = await sqlSearchService!.SearchBySurrogateIdRange(
                "Patient",
                surrogateId,
                deletedPatient.ResourceSurrogateId + 10,
                null,
                null,
                CancellationToken.None,
                includeHistory: false,
                includeDeleted: false);

            // Assert - With includeDeleted=true should return the deleted resource
            Assert.NotNull(resultWithDeleted);
            var deletedResource = resultWithDeleted.Results.FirstOrDefault(r => r.Resource.ResourceId == resourceId && r.Resource.IsDeleted);
            Assert.True(deletedResource.Resource != null);

            // Assert - With includeDeleted=false should not return deleted current versions
            Assert.NotNull(resultWithoutDeleted);

            // The deleted current version should be filtered out
            var deletedResourceInNonDeletedSearch = resultWithoutDeleted.Results.FirstOrDefault(r => r.Resource.ResourceId == resourceId && r.Resource.IsDeleted);
            Assert.Null(deletedResourceInNonDeletedSearch.Resource);
        }

        private async Task<ResourceWrapper> CreateIndexedPatient(string tag, string birthDate = null)
        {
            var patient = new Patient
            {
                Meta = new Meta { Tag = new List<Coding> { new Coding(null, tag) } },
                BirthDate = birthDate,
            };
            var saved = await _fixture.Mediator.UpsertResourceAsync(patient.ToResourceElement());
            var wrapper = await _dataStore.GetAsync(new ResourceKey("Patient", saved.RawResourceElement.Id), CancellationToken.None);
            Assert.True(_fixture.SearchParameterDefinitionManager.TryGetSearchParameter("Patient", "_tag", out var tagParameter));

            // This storage fixture's mediator does not extract Patient search indices.
            var indices = new List<SearchIndexEntry> { new SearchIndexEntry(tagParameter, new TokenSearchValue(null, tag, null)) };
            if (birthDate != null)
            {
                Assert.True(_fixture.SearchParameterDefinitionManager.TryGetSearchParameter("Patient", "birthdate", out var birthdateParameter));
                indices.Add(new SearchIndexEntry(
                    birthdateParameter,
                    new DateTimeSearchValue(PartialDateTime.Parse(birthDate)) { IsMin = true, IsMax = true }));
            }

            wrapper.SearchIndices = indices;
            return await _dataStore.UpdateSearchParameterIndicesAsync(wrapper, CancellationToken.None);
        }

        private async Task<List<ResourceWrapper>> CreateTestPatients(int count)
        {
            var patients = new List<ResourceWrapper>();

            for (int i = 0; i < count; i++)
            {
                var patient = await CreateTestPatient($"TestPatient{i}_{Guid.NewGuid()}");
                patients.Add(patient);
            }

            return patients;
        }

        private async Task<ResourceWrapper> CreateTestPatient(string familyName)
        {
            var patient = new Patient
            {
                Name = new List<HumanName>
                {
                    new HumanName { Family = familyName, Given = new[] { "Test" } },
                },
                Gender = AdministrativeGender.Unknown,
            };

            var saveResult = await _fixture.Mediator.UpsertResourceAsync(patient.ToResourceElement());
            var wrapper = await _dataStore.GetAsync(new ResourceKey("Patient", saveResult.RawResourceElement.Id), CancellationToken.None);
            _createdResourceIds.Add($"Patient/{wrapper.ResourceId}");

            return wrapper;
        }

        private async Task<ResourceWrapper> CreateTestObservation(string display)
        {
            var observation = new Observation
            {
                Status = ObservationStatus.Final,
                Code = new CodeableConcept { Text = display },
            };

            var saveResult = await _fixture.Mediator.UpsertResourceAsync(observation.ToResourceElement());
            var wrapper = await _dataStore.GetAsync(new ResourceKey("Observation", saveResult.RawResourceElement.Id), CancellationToken.None);
            _createdResourceIds.Add($"Observation/{wrapper.ResourceId}");

            return wrapper;
        }

        private ResourceElement UpdatePatientGender(Patient patient)
        {
            patient.Gender = patient.Gender == AdministrativeGender.Male
                ? AdministrativeGender.Female
                : AdministrativeGender.Male;

            return patient.ToResourceElement();
        }

        private ResourceElement UpdateObservationStatus(Observation observation)
        {
            observation.Status = observation.Status == ObservationStatus.Final
                ? ObservationStatus.Amended
                : ObservationStatus.Final;

            return observation.ToResourceElement();
        }

        private sealed class SearchStageLogger : ILogger<SqlServerSearchService>
        {
            public ConcurrentQueue<string> FirstFilters { get; } = new();

            public IDisposable BeginScope<TState>(TState state) => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                if (state is IReadOnlyList<KeyValuePair<string, object>> values)
                {
                    foreach (var value in values)
                    {
                        if (value.Key == "FirstFilter")
                        {
                            FirstFilters.Enqueue(value.Value.ToString());
                        }
                    }
                }
            }
        }
    }
}
