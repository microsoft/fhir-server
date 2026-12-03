// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Medino;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Search.SemanticSearch;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Extensions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration.Merge;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    [Collection(Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.ModelInfoProviderSerialCollection.Name)]
    public class SqlServerFhirDataStoreUnitTests : IClassFixture<ModelInfoProviderFixture>
    {
        public static IEnumerable<object[]> RemoveTrailingZerosTestCases()
        {
            // All zero milliseconds - should remove dot and milliseconds
            yield return new object[] { new DateTimeOffset(2022, 3, 9, 1, 40, 52, 0, TimeSpan.FromHours(2)), "2022-03-09T01:40:52+02:00" };

            // Trailing zeros - should remove only trailing zeros
            yield return new object[] { new DateTimeOffset(2022, 3, 9, 1, 40, 52, 69, TimeSpan.FromHours(2)), "2022-03-09T01:40:52.069+02:00" };

            // No trailing zeros - should return unchanged
            yield return new object[] { new DateTimeOffset(2022, 3, 9, 1, 40, 52, 123, TimeSpan.FromHours(2)).AddTicks(4567), "2022-03-09T01:40:52.1234567+02:00" };

            // Single non-zero digit - should return single digit
            yield return new object[] { new DateTimeOffset(2022, 3, 9, 1, 40, 52, 100, TimeSpan.FromHours(2)), "2022-03-09T01:40:52.1+02:00" };

            // Multiple trailing zeros - should remove all
            yield return new object[] { new DateTimeOffset(2022, 3, 9, 1, 40, 52, 10, TimeSpan.FromHours(2)), "2022-03-09T01:40:52.01+02:00" };

            // Middle non-zero digit - should preserve pattern
            yield return new object[] { new DateTimeOffset(2022, 3, 9, 1, 40, 52, 101, TimeSpan.FromHours(2)), "2022-03-09T01:40:52.101+02:00" };

            // Negative offset - should handle correctly
            yield return new object[] { new DateTimeOffset(2022, 3, 9, 1, 40, 52, 18, TimeSpan.FromHours(-5)), "2022-03-09T01:40:52.018-05:00" };
        }

        [Theory]
        [MemberData(nameof(RemoveTrailingZerosTestCases))]
        public void RemoveTrailingZerosFromMillisecondsForAGivenDate_ShouldFormatCorrectly(DateTimeOffset date, string expected)
        {
            var result = InvokeRemoveTrailingZerosFromMillisecondsForAGivenDate(date);
            Assert.Equal(expected, result);
        }

        [Fact]
        public void ChangesAreOnlyInMetadata_WithNoMetaInEither_ShouldReturnTrue()
        {
            var inputWrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"123\",\"active\":true}");
            var existingWrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"123\",\"active\":true}");

            var result = InvokeChangesAreOnlyInMetadata(inputWrapper, existingWrapper);

            Assert.True(result);
        }

        [Fact]
        public void ChangesAreOnlyInMetadata_WithMetaInInputOnly_ShouldReturnFalse()
        {
            var inputWrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"meta\":{\"versionId\":\"2\"},\"id\":\"123\",\"active\":true}");
            var existingWrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"123\",\"active\":true}");

            var result = InvokeChangesAreOnlyInMetadata(inputWrapper, existingWrapper);

            Assert.False(result);
        }

        [Fact]
        public void ChangesAreOnlyInMetadata_WithMetaInExistingOnly_ShouldReturnFalse()
        {
            var inputWrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"123\",\"active\":true}");
            var existingWrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"meta\":{\"versionId\":\"1\"},\"id\":\"123\",\"active\":true}");

            var result = InvokeChangesAreOnlyInMetadata(inputWrapper, existingWrapper);

            Assert.False(result);
        }

        [Fact]
        public void ChangesAreOnlyInMetadata_WithDifferentMetaInBoth_ShouldReturnTrue()
        {
            var inputWrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"meta\":{\"versionId\":\"2\",\"lastUpdated\":\"2023-01-02T00:00:00Z\"},\"id\":\"123\",\"active\":true}");
            var existingWrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"meta\":{\"versionId\":\"1\",\"lastUpdated\":\"2023-01-01T00:00:00Z\"},\"id\":\"123\",\"active\":true}");

            var result = InvokeChangesAreOnlyInMetadata(inputWrapper, existingWrapper);

            Assert.True(result);
        }

        [Fact]
        public void ChangesAreOnlyInMetadata_WithContentChangeOutsideMeta_ShouldReturnFalse()
        {
            var inputWrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"meta\":{\"versionId\":\"2\"},\"id\":\"123\",\"active\":false}");
            var existingWrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"meta\":{\"versionId\":\"1\"},\"id\":\"123\",\"active\":true}");

            var result = InvokeChangesAreOnlyInMetadata(inputWrapper, existingWrapper);

            Assert.False(result);
        }

        [Fact]
        public void ChangesAreOnlyInMetadata_WithComplexMetaContent_ShouldReturnTrue()
        {
            var inputWrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"meta\":{\"versionId\":\"2\",\"lastUpdated\":\"2023-01-02T00:00:00Z\",\"profile\":[\"http://example.com/profile\"],\"tag\":[{\"system\":\"http://example.com\",\"code\":\"test\"}]},\"id\":\"123\",\"active\":true}");
            var existingWrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"meta\":{\"versionId\":\"1\"},\"id\":\"123\",\"active\":true}");

            var result = InvokeChangesAreOnlyInMetadata(inputWrapper, existingWrapper);

            Assert.True(result);
        }

        // Note: GetJsonValue tests require instance creation which has complex dependencies
        // This method is indirectly tested through integration tests (UpdateTests, FhirPathPatchTests)

        private static ResourceWrapper CreateResourceWrapper(string rawResourceData, long resourceSurrogateId = 0)
        {
            return new ResourceWrapper(
                "123",
                "1",
                "Patient",
                new RawResource(rawResourceData, FhirResourceFormat.Json, isMetaSet: true),
                null,
                DateTimeOffset.UtcNow,
                false,
                null,
                null,
                null,
                null,
                resourceSurrogateId);
        }

        private static string InvokeRemoveTrailingZerosFromMillisecondsForAGivenDate(DateTimeOffset date)
        {
            var method = typeof(SqlServerFhirDataStore).GetMethod(
                "RemoveTrailingZerosFromMillisecondsForAGivenDate",
                BindingFlags.NonPublic | BindingFlags.Static);

            if (method == null)
            {
                throw new InvalidOperationException("Method 'RemoveTrailingZerosFromMillisecondsForAGivenDate' not found");
            }

            return (string)method.Invoke(null, new object[] { date });
        }

        private static bool InvokeChangesAreOnlyInMetadata(ResourceWrapper inputWrapper, ResourceWrapper existingWrapper)
        {
            var method = typeof(SqlServerFhirDataStore).GetMethod(
                "ChangesAreOnlyInMetadata",
                BindingFlags.NonPublic | BindingFlags.Static);

            if (method == null)
            {
                throw new InvalidOperationException("Method 'ChangesAreOnlyInMetadata' not found");
            }

            return (bool)method.Invoke(null, new object[] { inputWrapper, existingWrapper });
        }

        // Note: GetJsonValue tests require instance creation which has complex dependencies
        // This method is indirectly tested through integration tests (UpdateTests, FhirPathPatchTests)

        [Fact]
        public async Task MergeAsync_OnSqlConflict_WhenEnlistedInAmbientTransaction_ThrowsResourceConflictExceptionWithoutRetry()
        {
            // Arrange
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var sqlException = SqlExceptionFactory.GetSqlException(SqlErrorCodes.Conflict, "SQL Conflict");
            using var cts = new CancellationTokenSource();

            sqlRetryService.ExecuteReaderAsync(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
            .Throws(sqlException);

            sqlRetryService
                .TryLogEvent(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
                .Returns(async callInfo =>
                {
                    // Tripwire: if the retry loop is incorrectly entered, cancellation makes the test fail fast rather than hang.
                    cts.Cancel();
                    await Task.CompletedTask;
                });

            // An ambient C# transaction (as opened by a sequential transaction bundle) is the condition that
            // zombies on a SQL conflict, so the data store must fail fast rather than retry within it.
            var transactionHandler = new SqlTransactionHandler();
            using var transactionScope = transactionHandler.BeginTransaction();

            var dataStore = CreateSqlServerFhirDataStore(sqlRetryService, transactionHandler);
            var resources = CreateResourceWrapperOperations();

            // Act & Assert
            await Assert.ThrowsAsync<ResourceConflictException>(
                () => dataStore.MergeAsync(resources, new MergeOptions(enlistTransaction: true, isBundleTransaction: true), cts.Token));

            await sqlRetryService.DidNotReceive()
                .TryLogEvent("MergeAsync", "Warn", Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task MergeAsync_OnDeadlock_WhenEnlistedInAmbientTransaction_ThrowsResourceConflictExceptionWithoutRetry()
        {
            // Arrange - SQL rolls back the whole transaction of a deadlock victim, so a sequential transaction bundle can't
            // continue and must fail with a 409 that lets the client retry the bundle, rather than a 500.
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var sqlException = SqlExceptionFactory.GetSqlException(FhirSqlErrorCodes.DeadlockVictim, "Transaction was deadlocked and has been chosen as the deadlock victim.");
            using var cts = new CancellationTokenSource();

            sqlRetryService.ExecuteReaderAsync(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
            .Throws(sqlException);

            sqlRetryService
                .TryLogEvent(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
                .Returns(async callInfo =>
                {
                    cts.Cancel();
                    await Task.CompletedTask;
                });

            var transactionHandler = new SqlTransactionHandler();
            using var transactionScope = transactionHandler.BeginTransaction();

            var dataStore = CreateSqlServerFhirDataStore(sqlRetryService, transactionHandler);
            var resources = CreateResourceWrapperOperations();

            // Act & Assert
            await Assert.ThrowsAsync<ResourceConflictException>(
                () => dataStore.MergeAsync(resources, new MergeOptions(enlistTransaction: true, isBundleTransaction: true), cts.Token));

            await sqlRetryService.DidNotReceive()
                .TryLogEvent(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task MergeAsync_OnDeadlock_WithoutAmbientTransaction_IsNotConvertedToConflict()
        {
            // Arrange - outside a caller's transaction a deadlock stays a SqlException, so the existing transient-error
            // handling still applies to it.
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var sqlException = SqlExceptionFactory.GetSqlException(FhirSqlErrorCodes.DeadlockVictim, "Transaction was deadlocked and has been chosen as the deadlock victim.");

            sqlRetryService.ExecuteReaderAsync(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
            .Throws(sqlException);

            var dataStore = CreateSqlServerFhirDataStore(sqlRetryService);
            var resources = CreateResourceWrapperOperations();

            // Act & Assert
            SqlException thrown = await Assert.ThrowsAsync<SqlException>(
                () => dataStore.MergeAsync(resources, new MergeOptions(enlistTransaction: true, isBundleTransaction: false), CancellationToken.None));

            Assert.Equal(FhirSqlErrorCodes.DeadlockVictim, thrown.Number);
        }

        [Fact]
        public async Task MergeAsync_OnSqlConflict_WhenEnlistTransactionWithoutAmbientScope_RetriesBeforeThrowing()
        {
            // Arrange - a regular (non-bundle) upsert sets enlistTransaction: true but runs without an ambient
            // C# transaction scope. There is nothing to zombie, so a SQL conflict must still be retried
            // (last-write-wins), not converted into a fail-fast 409.
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var sqlException = SqlExceptionFactory.GetSqlException(SqlErrorCodes.Conflict, "SQL Conflict");
            using var cts = new CancellationTokenSource();

            sqlRetryService.ExecuteReaderAsync(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
            .Throws(sqlException);

            sqlRetryService
                .TryLogEvent(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
                .Returns(async callInfo =>
                {
                    cts.Cancel();
                    await Task.CompletedTask;
                });

            var dataStore = CreateSqlServerFhirDataStore(sqlRetryService);
            var resources = CreateResourceWrapperOperations();

            // Act & Assert
            await Assert.ThrowsAsync<TaskCanceledException>(
                () => dataStore.MergeAsync(resources, new MergeOptions(enlistTransaction: true, isBundleTransaction: false), cts.Token));

            await sqlRetryService.Received(1)
                .TryLogEvent("MergeAsync", "Warn", Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task MergeAsync_OnSqlConflict_WithDefaultOptions_RetriesBeforeThrowing()
        {
            // Arrange
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var sqlException = SqlExceptionFactory.GetSqlException(SqlErrorCodes.Conflict, "SQL Conflict");
            using var cts = new CancellationTokenSource();

            sqlRetryService.ExecuteReaderAsync(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
            .Throws(sqlException);

            // When trying to log events, a TaskCanceledException will be thrown.
            sqlRetryService
                .TryLogEvent(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
                .Returns(async callInfo =>
                {
                    cts.Cancel();
                    await Task.CompletedTask;
                });

            var dataStore = CreateSqlServerFhirDataStore(sqlRetryService);
            var resources = CreateResourceWrapperOperations();

            // Act & Assert
            await Assert.ThrowsAsync<TaskCanceledException>(
                () => dataStore.MergeAsync(resources, MergeOptions.Default, cts.Token));

            await sqlRetryService.Received(1)
                .TryLogEvent("MergeAsync", "Warn", Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task MergeAsync_OnSqlSurrogateIdCollision_RetryBeforeThrowing()
        {
            // Arrange
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var sqlException = SqlExceptionFactory.GetSqlException(FhirSqlErrorCodes.SurrogateIdCollision, "Surrogate Id Collision.");
            using var cts = new CancellationTokenSource();

            sqlRetryService.ExecuteReaderAsync(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
            .Throws(sqlException);

            sqlRetryService
                .TryLogEvent(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
                .Returns(async callInfo =>
                {
                    cts.Cancel();
                    await Task.CompletedTask;
                });

            var dataStore = CreateSqlServerFhirDataStore(sqlRetryService);
            var resources = CreateResourceWrapperOperations();

            // Act & Assert
            await Assert.ThrowsAsync<TaskCanceledException>(
                () => dataStore.MergeAsync(resources, MergeOptions.Default, cts.Token));

            await sqlRetryService.Received(1)
                .TryLogEvent("MergeAsync", "Warn", Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task MergeAsync_WhenCreateOnlyConflicts_DoesNotPersistPendingSearchParameterStatus()
        {
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var existingResource = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"123\"}");
            var executedProcedures = new List<string>();

            sqlRetryService.ExecuteReaderAsync(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
            .Returns(Task.FromResult<IReadOnlyList<ResourceWrapper>>(new[] { existingResource }));

            sqlRetryService.ExecuteSql(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>())
            .Returns(callInfo =>
            {
                var command = callInfo.Arg<SqlCommand>();
                executedProcedures.Add(command.CommandText);
                if (command.CommandText == "dbo.MergeResourcesBeginTransaction")
                {
                    command.Parameters["@TransactionId"].Value = 1L;
                    command.Parameters["@SequenceRangeFirstValue"].Value = 1;
                }

                return Task.CompletedTask;
            });

            var operation = new ResourceWrapperOperation(
                CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"123\",\"active\":true}"),
                allowCreate: true,
                keepHistory: false,
                weakETag: null,
                requireETagOnUpdate: false,
                keepVersion: false,
                bundleResourceContext: null,
                createOnly: true)
            {
                PendingSearchParameterStatus = new ResourceSearchParameterStatus
                {
                    Uri = new Uri("http://example.org/SearchParameter/test"),
                    Status = SearchParameterStatus.Enabled,
                },
            };

            var dataStore = CreateSqlServerFhirDataStore(sqlRetryService);

            var outcome = await dataStore.MergeAsync(new[] { operation }, CancellationToken.None);

            Assert.False(outcome.Results[operation.GetIdentifier()].IsOperationSuccessful);
            Assert.DoesNotContain("dbo.MergeResourcesAndSearchParams", executedProcedures);
        }

        [Fact]
        public void GivenKnownResourceType_WhenGettingResourceTypeId_ThenResourceTypeIdIsReturned()
        {
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var model = GetModel(CreateSqlServerFhirDataStore(sqlRetryService));

            short resourceTypeId = model.GetResourceTypeId("Patient");

            Assert.Equal(1, resourceTypeId);
        }

        [Fact]
        public void GivenUnknownResourceType_WhenGettingResourceTypeId_ThenResourceNotFoundExceptionIsThrown()
        {
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var model = GetModel(CreateSqlServerFhirDataStore(sqlRetryService));

            ResourceNotFoundException exception = Assert.Throws<ResourceNotFoundException>(() => model.GetResourceTypeId("patient"));

            Assert.Contains("is not a known resource type", exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenNoVectorIndexer_WhenGeneratingVectorSearchParameters_ThenNoRowsAreReturned()
        {
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            SqlServerFhirModel model = GetModel(CreateSqlServerFhirDataStore(sqlRetryService));
            var generator = new VectorSearchParamListRowGenerator(model, Substitute.For<ICompressedRawResourceConverter>());

            var rows = generator.GenerateRows(Array.Empty<MergeResourceWrapper>());

            Assert.Empty(rows);
        }

        [Fact]
        public void GivenBulkReindex_WhenCreatingCommand_ThenExistingProcedureIsUsed()
        {
            // Arrange and Act
            using SqlCommand command = SqlServerFhirDataStore.CreateBulkUpdateSearchParameterIndicesCommand(resourceCount: 1);

            // Assert
            Assert.Equal("dbo.UpdateResourceSearchParams", command.CommandText);
        }

        [Fact]
        public void GivenEvaluatedVectorResourceAndSchema119_WhenCheckingVectorReindex_ThenVectorTvpsAreEnabled()
        {
            // Arrange
            ResourceWrapper resource = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"123\"}");
            resource.UpdateVectorSearchIndices(Array.Empty<VectorSearchIndexEntry>());

            // Act
            bool schema118Result = SqlServerFhirDataStore.ShouldUpdateVectorSearchIndices(new[] { resource }, currentSchemaVersion: 118);
            bool schema119Result = SqlServerFhirDataStore.ShouldUpdateVectorSearchIndices(new[] { resource }, currentSchemaVersion: 119);
            bool unevaluatedResult = SqlServerFhirDataStore.ShouldUpdateVectorSearchIndices(
                new[] { CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"456\"}") },
                currentSchemaVersion: 119);

            // Assert
            Assert.False(schema118Result);
            Assert.True(schema119Result);
            Assert.False(unevaluatedResult);
        }

        [Fact]
        public void GivenVectorPassages_WhenGeneratingRows_ThenTextIsCompressedAndOnlyDuplicatePrimaryKeysAreRemoved()
        {
            // Arrange
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            SqlServerFhirModel model = GetModel(CreateSqlServerFhirDataStore(sqlRetryService));
            var searchParameterUri = new Uri("https://example.org/fhir/SearchParameter/patient-semantic-text");
            typeof(SqlServerFhirModel)
                .GetField("_searchParamUriToId", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(model, new Dictionary<Uri, short> { { searchParameterUri, 11 } });

            var searchParameter = new SearchParameterInfo(
                "PatientSemanticText",
                "semantic-text",
                SearchParamType.Special,
                searchParameterUri,
                expression: "Patient.text.div",
                baseResourceTypes: new[] { "Patient" },
                vectorConfig: new VectorSearchParameterConfig());
            const string unicodePassage = "Résumé 東京";
            ResourceWrapper firstResource = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"123\"}", resourceSurrogateId: 41);
            firstResource.UpdateVectorSearchIndices(
                new[]
                {
                    new VectorSearchIndexEntry(
                        searchParameter,
                        embeddingModelId: 7,
                        new[]
                        {
                            CreateChunk(0, unicodePassage, 0.25f),
                            CreateChunk(1, string.Empty, 0.5f),
                        }),
                    new VectorSearchIndexEntry(
                        searchParameter,
                        embeddingModelId: 7,
                        new[] { CreateChunk(0, "duplicate key with different payload", 0.75f) }),
                    new VectorSearchIndexEntry(
                        searchParameter,
                        embeddingModelId: 8,
                        new[] { CreateChunk(0, unicodePassage, 0.75f) }),
                });
            ResourceWrapper secondResource = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"456\"}", resourceSurrogateId: 42);
            secondResource.UpdateVectorSearchIndices(
                new[]
                {
                    new VectorSearchIndexEntry(
                        searchParameter,
                        embeddingModelId: 7,
                        new[] { CreateChunk(0, "second resource", 1.0f) }),
                });
            var converter = new CompressedRawResourceConverter();
            var generator = new VectorSearchParamListRowGenerator(model, converter);
            var passages = new List<(long ResourceSurrogateId, short ChunkOrdinal, short EmbeddingModelId, byte[] Hash, string Text)>();

            // Act
            foreach (var row in generator.GenerateRows(
                new[]
                {
                    new MergeResourceWrapper(firstResource, false, false),
                    new MergeResourceWrapper(secondResource, false, false),
                }))
            {
                passages.Add((
                    row.ResourceSurrogateId,
                    row.ChunkOrdinal,
                    row.EmbeddingModelId,
                    row.SourceTextHash,
                    converter.ReadCompressedRawResource(row.SourceTextCompressed)));
            }

            // Assert
            Assert.Collection(
                passages,
                passage =>
                {
                    Assert.Equal((41, (short)0, (short)7), (passage.ResourceSurrogateId, passage.ChunkOrdinal, passage.EmbeddingModelId));
                    Assert.Equal(unicodePassage, passage.Text);
                    Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(unicodePassage)), passage.Hash);
                },
                passage =>
                {
                    Assert.Equal((41, (short)1, (short)7), (passage.ResourceSurrogateId, passage.ChunkOrdinal, passage.EmbeddingModelId));
                    Assert.Equal(string.Empty, passage.Text);
                    Assert.Equal(SHA256.HashData(Array.Empty<byte>()), passage.Hash);
                },
                passage =>
                {
                    Assert.Equal((41, (short)0, (short)8), (passage.ResourceSurrogateId, passage.ChunkOrdinal, passage.EmbeddingModelId));
                    Assert.Equal(unicodePassage, passage.Text);
                    Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(unicodePassage)), passage.Hash);
                },
                passage =>
                {
                    Assert.Equal((42, (short)0, (short)7), (passage.ResourceSurrogateId, passage.ChunkOrdinal, passage.EmbeddingModelId));
                    Assert.Equal("second resource", passage.Text);
                });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenHeartbeatSqlFailure_WhenMerging_ThenMergeCompletesAndOnlyUnrequestedFailuresAreLogged(bool failDuringShutdown)
        {
            // Arrange
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var logger = new RecordingLogger<SqlServerFhirDataStore>();
            var heartbeatFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var heartbeatStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SqlException heartbeatException = SqlExceptionFactory.GetSqlException(-2, "Execution Timeout Expired.");
            CancellationToken mergeToken = default;
            bool mergeCompleted = false;

            sqlRetryService.ExecuteReaderAsync(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(Array.Empty<ResourceWrapper>());
            sqlRetryService.ExecuteSql(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>())
                .Returns(async call =>
                {
                    SqlCommand command = call.Arg<SqlCommand>();
                    CancellationToken cancellationToken = call.Arg<CancellationToken>();
                    switch (command.CommandText)
                    {
                        case "dbo.MergeResourcesBeginTransaction":
                            command.Parameters["@TransactionId"].Value = 41L;
                            command.Parameters["@SequenceRangeFirstValue"].Value = 0;
                            break;
                        case "dbo.MergeResourcesCommitTransaction":
                            cancellationToken.ThrowIfCancellationRequested();
                            break;
                        case "dbo.MergeResourcesPutTransactionHeartbeat":
                            using (cancellationToken.Register(() => heartbeatStopped.TrySetResult()))
                            {
                                if (failDuringShutdown)
                                {
                                    heartbeatFailed.TrySetResult();
                                    await heartbeatStopped.Task;
                                }

                                throw heartbeatException;
                            }

                        case "dbo.MergeResources":
                            mergeToken = cancellationToken;

                            // Production heartbeats time out under SQL pressure while the merge itself succeeds.
                            await (failDuringShutdown ? heartbeatFailed.Task : logger.WarningLogged.Task).WaitAsync(TimeSpan.FromSeconds(20));
                            mergeCompleted = true;
                            break;
                        default:
                            throw new InvalidOperationException($"Unexpected SQL command: {command.CommandText}");
                    }
                });
            SqlServerFhirDataStore dataStore = CreateSqlServerFhirDataStore(sqlRetryService, logger: logger);
            typeof(SqlServerFhirModel)
                .GetField("_searchParamUriToId", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(GetModel(dataStore), new Dictionary<Uri, short>
                {
                    { SearchParameterNames.IdUri, 1 },
                    { SearchParameterNames.LastUpdatedUri, 2 },
                });
            ResourceWrapper resource = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"123\",\"meta\":{\"versionId\":\"1\",\"lastUpdated\":\"2023-01-01T00:00:00Z\"}}");
            var operation = new ResourceWrapperOperation(resource, true, false, null, false, false, null);

            // Act
            MergeOutcome outcome = await dataStore.MergeAsync(new[] { operation }, MergeOptions.Default, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            // Assert - a heartbeat is best effort: its failure never fails or cancels the write.
            Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
            Assert.True(Assert.Single(outcome.Results).Value.IsOperationSuccessful);
            Assert.True(mergeCompleted);
            Assert.False(mergeToken.IsCancellationRequested);

            if (failDuringShutdown)
            {
                Assert.True(heartbeatStopped.Task.IsCompleted);
                Assert.Empty(logger.Warnings);
            }
            else
            {
                (Exception exception, string message) = Assert.Single(logger.Warnings);
                Assert.Same(heartbeatException, exception);
                Assert.Equal("Error from SQL database on MergeResourcesPutTransactionHeartbeatAsync", message);
            }
        }

        [Fact]
        public async Task GivenHeartbeatThatIgnoresCancellation_WhenMergeEnds_ThenMergeReturnsWithoutWaitingForIt()
        {
            // Arrange - a heartbeat sent after an enlisted merge commits its transaction row blocks on that row until the caller's
            // transaction ends. If cancelling it hangs, the write must still return, or the caller can never end the transaction.
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var logger = new RecordingLogger<SqlServerFhirDataStore>();
            var heartbeatStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHeartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            sqlRetryService.ExecuteReaderAsync(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlDataReader, ResourceWrapper>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(Array.Empty<ResourceWrapper>());
            sqlRetryService.ExecuteSql(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>())
                .Returns(async call =>
                {
                    SqlCommand command = call.Arg<SqlCommand>();
                    switch (command.CommandText)
                    {
                        case "dbo.MergeResourcesBeginTransaction":
                            command.Parameters["@TransactionId"].Value = 41L;
                            command.Parameters["@SequenceRangeFirstValue"].Value = 0;
                            break;
                        case "dbo.MergeResourcesPutTransactionHeartbeat":
                            heartbeatStarted.TrySetResult();
                            await releaseHeartbeat.Task;
                            break;
                        case "dbo.MergeResources":
                            await heartbeatStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
                            break;
                        default:
                            throw new InvalidOperationException($"Unexpected SQL command: {command.CommandText}");
                    }
                });
            SqlServerFhirDataStore dataStore = CreateSqlServerFhirDataStore(sqlRetryService, logger: logger);
            dataStore.HeartbeatStopTimeout = TimeSpan.FromMilliseconds(100);
            typeof(SqlServerFhirModel)
                .GetField("_searchParamUriToId", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(GetModel(dataStore), new Dictionary<Uri, short>
                {
                    { SearchParameterNames.IdUri, 1 },
                    { SearchParameterNames.LastUpdatedUri, 2 },
                });
            ResourceWrapper resource = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"123\",\"meta\":{\"versionId\":\"1\",\"lastUpdated\":\"2023-01-01T00:00:00Z\"}}");
            var operation = new ResourceWrapperOperation(resource, true, false, null, false, false, null);

            try
            {
                // Act
                MergeOutcome outcome = await dataStore.MergeAsync(new[] { operation }, MergeOptions.Default, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

                // Assert
                Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
                Assert.False(releaseHeartbeat.Task.IsCompleted);
                (Exception exception, string message) = Assert.Single(logger.Warnings);
                Assert.Null(exception);
                Assert.StartsWith("Heartbeat of transaction 41 did not stop within", message, StringComparison.Ordinal);
            }
            finally
            {
                releaseHeartbeat.TrySetResult();
            }
        }

        private static VectorSearchChunk CreateChunk(int ordinal, string text, float embedding)
        {
            return new VectorSearchChunk(
                ordinal,
                text,
                SHA256.HashData(Encoding.UTF8.GetBytes(text)),
                new[] { embedding });
        }

        private static SqlServerFhirDataStore CreateSqlServerFhirDataStore(ISqlRetryService sqlRetryService, SqlTransactionHandler sqlTransactionHandler = null, ILogger<SqlServerFhirDataStore> logger = null)
        {
            sqlTransactionHandler ??= new SqlTransactionHandler();

            var modelInfoProvider = MockModelInfoProviderBuilder.Create(FhirSpecification.R4).AddKnownTypes(KnownResourceTypes.Group).Build();

            var schemaInfo = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max)
            {
                Current = SchemaVersionConstants.Max,
            };

            var searchService = Substitute.For<ISearchService>();
            var searchParameterComparer = Substitute.For<ISearchParameterComparer<SearchParameterInfo>>();
            var statusDataStore = Substitute.For<ISearchParameterStatusDataStore>();
            var fhirDataStore = Substitute.For<IFhirDataStore>();
            ISearchParameterDefinitionManager defManager = new SearchParameterDefinitionManager(
                modelInfoProvider,
                Substitute.For<IMediator>(),
                searchService.CreateMockScopeProvider(),
                searchParameterComparer,
                statusDataStore.CreateMockScopeProvider(),
                fhirDataStore.CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                Options.Create(new CoreFeatureConfiguration()));
            FilebasedSearchParameterStatusDataStore statusStore = new FilebasedSearchParameterStatusDataStore(defManager, modelInfoProvider);

            var securityConfiguration = new SecurityConfiguration { PrincipalClaims = { "oid" } };

            var model = new SqlServerFhirModel(
                schemaInfo,
                Substitute.For<ISearchParameterDefinitionManager>(),
                () => statusStore,
                Options.Create(securityConfiguration),
                Substitute.For<IScopeProvider<SqlConnectionWrapperFactory>>(),
                Substitute.For<IMediator>(),
                sqlRetryService,
                ResourceIdPolicy.Standard,
                NullLogger<SqlServerFhirModel>.Instance);

            typeof(SqlServerFhirModel)
                .GetField("_resourceTypeToId", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(model, new Dictionary<string, short>(StringComparer.Ordinal) { { "Patient", 1 } });

            typeof(SqlServerFhirModel)
                .GetField("_highestInitializedVersion", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(model, schemaInfo.Current);

            var storeClient = new SqlStoreClient(sqlRetryService, NullLogger<SqlStoreClient>.Instance, schemaInfo);

            CoreFeatureConfiguration coreFeatureConfiguration = new CoreFeatureConfiguration();
            BundleConfiguration bundleConfiguration = new BundleConfiguration();

            var sqlConnection = new SqlConnection();
            var sqlConnectionBuilder = Substitute.For<ISqlConnectionBuilder>();
            sqlConnectionBuilder.GetSqlConnectionAsync(Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).ReturnsForAnyArgs((x) => Task.FromResult(new SqlConnection()));
            SqlRetryLogicBaseProvider sqlRetryLogicBaseProvider = SqlConfigurableRetryFactory.CreateFixedRetryProvider(new SqlClientRetryOptions().Settings);

            var sqlServerDataStoreConfiguration = new SqlServerDataStoreConfiguration() { ConnectionString = sqlConnection.ConnectionString };

            var sqlConnectionWrapperFactory = new SqlConnectionWrapperFactory(sqlTransactionHandler, sqlConnectionBuilder, sqlRetryLogicBaseProvider, Options.Create(sqlServerDataStoreConfiguration));

            var dataStore = new SqlServerFhirDataStore(
                model,
                new SearchParameterToSearchValueTypeMap(),
                Options.Create(coreFeatureConfiguration),
                new BundleOrchestrator(
                    Options.Create(bundleConfiguration),
                    NullLogger<BundleOrchestrator>.Instance),
                sqlRetryService,
                sqlConnectionWrapperFactory,
                sqlTransactionHandler,
                Substitute.For<ICompressedRawResourceConverter>(),
                logger ?? NullLogger<SqlServerFhirDataStore>.Instance,
                schemaInfo,
                modelInfoProvider,
                Substitute.For<RequestContextAccessor<IFhirRequestContext>>(),
                Substitute.For<IImportErrorSerializer>(),
                storeClient,
                Substitute.For<IResourceWrapperFactory>());

            return dataStore;
        }

        private static SqlServerFhirModel GetModel(SqlServerFhirDataStore dataStore)
        {
            var modelField = typeof(SqlServerFhirDataStore).GetField("_model", BindingFlags.NonPublic | BindingFlags.Instance);

            if (modelField == null)
            {
                throw new InvalidOperationException("Field '_model' not found");
            }

            return (SqlServerFhirModel)modelField.GetValue(dataStore);
        }

        private static List<ResourceWrapperOperation> CreateResourceWrapperOperations()
        {
            var wrapper = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"123\"}");
            return new List<ResourceWrapperOperation>
            {
                new ResourceWrapperOperation(wrapper, allowCreate: true, keepHistory: false, weakETag: null, requireETagOnUpdate: false, keepVersion: false, bundleResourceContext: null),
            };
        }

        // Records warnings in order and signals the first, so tests can sequence work after a logged failure.
        private sealed class RecordingLogger<T> : ILogger<T>
        {
            private readonly List<(Exception Exception, string Message)> _warnings = new();

            public TaskCompletionSource WarningLogged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public IReadOnlyList<(Exception Exception, string Message)> Warnings
            {
                get
                {
                    lock (_warnings)
                    {
                        return _warnings.ToList();
                    }
                }
            }

            public IDisposable BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                if (logLevel != LogLevel.Warning)
                {
                    return;
                }

                lock (_warnings)
                {
                    _warnings.Add((exception, formatter(state, exception)));
                }

                WarningLogged.TrySetResult();
            }
        }
    }
}
