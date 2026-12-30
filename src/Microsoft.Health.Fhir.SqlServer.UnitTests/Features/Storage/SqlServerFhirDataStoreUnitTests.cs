// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Medino;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Caching;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Extensions;
using Microsoft.Health.Fhir.Core.UnitTests.Features.Caching;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration.Merge;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.Tests.Common;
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

        private static ResourceWrapper CreateResourceWrapper(string rawResourceData)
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
                null);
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
            var generator = new VectorSearchParamListRowGenerator();

            var rows = generator.GenerateRows(Array.Empty<MergeResourceWrapper>());

            Assert.Empty(rows);
        }

        [Fact]
        public async Task GivenHeartbeatBlockedByItsOwnTransaction_WhenMergeCompletes_ThenMergeDoesNotWaitForTheHeartbeat()
        {
            // Arrange - in a sequential transaction bundle, dbo.MergeResources leaves this transaction's dbo.Transactions row
            // locked until the bundle commits, so an in-flight heartbeat UPDATE on that row cannot finish until then.
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var heartbeatStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bundleLockReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var heartbeatFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SetupMergeCommands(
                sqlRetryService,
                heartbeat: async () =>
                {
                    try
                    {
                        heartbeatStarted.TrySetResult();
                        await bundleLockReleased.Task;
                    }
                    finally
                    {
                        heartbeatFinished.TrySetResult();
                    }
                },
                merge: () => heartbeatStarted.Task.WaitAsync(TimeSpan.FromSeconds(20)));
            SqlServerFhirDataStore dataStore = CreateSqlServerFhirDataStore(sqlRetryService);
            SetSearchParamIds(dataStore);

            try
            {
                // Act
                Task<MergeOutcome> merge = dataStore.MergeAsync(new[] { CreateVersionedResourceOperation() }, MergeOptions.Default, CancellationToken.None);
                await heartbeatStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
                MergeOutcome outcome = await merge.WaitAsync(TimeSpan.FromSeconds(5));

                // Assert - the bundle must be able to continue, and later release its lock, while the heartbeat is still blocked.
                Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
                Assert.True(Assert.Single(outcome.Results).Value.IsOperationSuccessful);
                Assert.False(heartbeatFinished.Task.IsCompleted);
            }
            finally
            {
                bundleLockReleased.TrySetResult();
                await heartbeatFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        [Fact]
        public async Task GivenHeartbeatSqlFailure_WhenMerging_ThenMergeCompletesAndFailureIsLogged()
        {
            // Arrange - the heartbeat runs from a timer callback that nothing awaits, so SqlStoreClient must handle its
            // failures; an exception escaping that callback would crash the process.
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            var storeClientLogger = new RecordingLogger<SqlStoreClient>();
            SqlException heartbeatException = SqlExceptionFactory.GetSqlException(-2, "Execution Timeout Expired.");
            SetupMergeCommands(
                sqlRetryService,
                heartbeat: () => throw heartbeatException,
                merge: () => storeClientLogger.WarningLogged.Task.WaitAsync(TimeSpan.FromSeconds(20)));
            SqlServerFhirDataStore dataStore = CreateSqlServerFhirDataStore(sqlRetryService, storeClientLogger: storeClientLogger);
            SetSearchParamIds(dataStore);

            // Act
            MergeOutcome outcome = await dataStore.MergeAsync(new[] { CreateVersionedResourceOperation() }, MergeOptions.Default, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            // Assert - a heartbeat is best effort: its failure never fails the write.
            Assert.Equal(MergeOutcomeFinalState.Completed, outcome.State);
            Assert.True(Assert.Single(outcome.Results).Value.IsOperationSuccessful);
            (Exception exception, string message) = storeClientLogger.Warnings[0];
            Assert.Same(heartbeatException, exception);
            Assert.Equal("Error from SQL database on MergeResourcesPutTransactionHeartbeatAsync", message);
        }

        // Routes the SQL commands of a single-resource merge: the transaction begins, the heartbeat and merge run the given
        // actions, and reading existing resources returns none.
        private static void SetupMergeCommands(ISqlRetryService sqlRetryService, Func<Task> heartbeat, Func<Task> merge)
        {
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
                        case "dbo.MergeResourcesCommitTransaction":
                            break;
                        case "dbo.MergeResourcesPutTransactionHeartbeat":
                            await heartbeat();
                            break;
                        case "dbo.MergeResources":
                            await merge();
                            break;
                        default:
                            throw new InvalidOperationException($"Unexpected SQL command: {command.CommandText}");
                    }
                });
        }

        private static void SetSearchParamIds(SqlServerFhirDataStore dataStore)
        {
            typeof(SqlServerFhirModel)
                .GetField("_searchParamUriToId", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(GetModel(dataStore), new Dictionary<Uri, short>
                {
                    { SearchParameterNames.IdUri, 1 },
                    { SearchParameterNames.LastUpdatedUri, 2 },
                });
        }

        private static ResourceWrapperOperation CreateVersionedResourceOperation()
        {
            ResourceWrapper resource = CreateResourceWrapper("{\"resourceType\":\"Patient\",\"id\":\"123\",\"meta\":{\"versionId\":\"1\",\"lastUpdated\":\"2023-01-01T00:00:00Z\"}}");
            return new ResourceWrapperOperation(resource, true, false, null, false, false, null);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task GivenPartition_WhenMergingResources_ThenProcedureIsQualifiedBeforeExecution(bool includeSearchParameters, bool enlistInTransaction)
        {
            // Arrange
            using var request = new SqlPartitionTestRequest("partition-a", "database-a");
            var retryService = Substitute.For<ISqlRetryService>();
            string procedureName = null;
            retryService.ExecuteSql(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>()).Returns(call =>
                {
                    procedureName = call.Arg<SqlCommand>().CommandText;
                    return Task.CompletedTask;
                });
            var store = CreateSqlServerFhirDataStore(retryService, requestContextAccessor: request.Accessor);
            var statuses = includeSearchParameters
                ? new[] { new ResourceSearchParameterStatus { Uri = new Uri("http://hl7.org/fhir/SearchParameter/Patient-name"), Status = SearchParameterStatus.Enabled } }
                : [];

            // Act
            await store.MergeResourcesWrapperAsync(1, true, [], enlistInTransaction, 0, statuses, CancellationToken.None);

            // Assert
            Assert.Equal(
                includeSearchParameters ? "[database-a].[dbo].[MergeResourcesAndSearchParams]" : "[database-a].[dbo].[MergeResources]",
                procedureName);
        }

        [Theory]
        [InlineData("older", false)]
        [InlineData("current", true)]
        public async Task GivenPartitionsOnDifferentSchemaVersions_WhenMergingResources_ThenVectorSearchParametersAreSentOnlyToAPartitionThatSupportsThem(string partitionId, bool expected)
        {
            // Arrange: the older partition is supported but predates vector search.
            using var request = new SqlPartitionTestRequest(partitionId, partitionId);
            var retryService = Substitute.For<ISqlRetryService>();
            bool? sentVectorSearchParameters = null;
            retryService.ExecuteSql(
                Arg.Any<SqlCommand>(),
                Arg.Any<Func<SqlCommand, CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>()).Returns(call =>
                {
                    sentVectorSearchParameters = call.Arg<SqlCommand>().Parameters.Contains("@VectorSearchParams");
                    return Task.CompletedTask;
                });
            var schemaVersions = new TestPartitionCache<SchemaInformation>((partition, _, _) => new(
                new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max) { Current = partition.Id == "older" ? SchemaVersionConstants.VectorSearchVersion - 1 : SchemaVersionConstants.Max }));
            var store = CreateSqlServerFhirDataStore(retryService, requestContextAccessor: request.Accessor, schemaVersions: schemaVersions);

            // Act
            await store.MergeResourcesWrapperAsync(1, true, [], false, 0, null, CancellationToken.None);

            // Assert
            Assert.Equal(expected, sentVectorSearchParameters);
        }

        private static SqlServerFhirDataStore CreateSqlServerFhirDataStore(ISqlRetryService sqlRetryService, SqlTransactionHandler sqlTransactionHandler = null, RequestContextAccessor<IFhirRequestContext> requestContextAccessor = null, ILogger<SqlStoreClient> storeClientLogger = null, PartitionCache<SchemaInformation> schemaVersions = null)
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

            typeof(SqlServerFhirModel)
                .GetField("_searchParamUriToId", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(model, new Dictionary<Uri, short>
                {
                    [SearchParameterNames.IdUri] = 1,
                    [SearchParameterNames.LastUpdatedUri] = 2,
                });

            var storeClient = new SqlStoreClient(sqlRetryService, storeClientLogger ?? NullLogger<SqlStoreClient>.Instance, schemaInfo);

            CoreFeatureConfiguration coreFeatureConfiguration = new CoreFeatureConfiguration();
            BundleConfiguration bundleConfiguration = new BundleConfiguration();

            var sqlConnection = new SqlConnection();
            var sqlConnectionBuilder = Substitute.For<ISqlConnectionBuilder>();
            sqlConnectionBuilder.GetSqlConnectionAsync(Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).ReturnsForAnyArgs((x) => Task.FromResult(new SqlConnection()));
            SqlRetryLogicBaseProvider sqlRetryLogicBaseProvider = SqlConfigurableRetryFactory.CreateFixedRetryProvider(new SqlClientRetryOptions().Settings);

            var sqlServerDataStoreConfiguration = new SqlServerDataStoreConfiguration() { ConnectionString = sqlConnection.ConnectionString };

            var sqlConnectionWrapperFactory = new SqlConnectionWrapperFactory(sqlTransactionHandler, sqlConnectionBuilder, sqlRetryLogicBaseProvider, Options.Create(sqlServerDataStoreConfiguration));

            var defaultContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            defaultContextAccessor.RequestContext.Returns(new FhirRequestContext("default", "default", "default", "default", new Dictionary<string, StringValues>(), new Dictionary<string, StringValues>()));

            requestContextAccessor ??= defaultContextAccessor;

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
                NullLogger<SqlServerFhirDataStore>.Instance,
                new ScopedCache<SchemaInformation>(schemaVersions ?? TestPartitionCache<SchemaInformation>.Returning(schemaInfo), requestContextAccessor),
                modelInfoProvider,
                requestContextAccessor,
                Substitute.For<IImportErrorSerializer>(),
                storeClient,
                new ScopedCache<DatabaseParameters>(TestPartitionCache<DatabaseParameters>.Returning(DatabaseParameters.Empty), requestContextAccessor));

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
