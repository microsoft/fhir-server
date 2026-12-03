// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Abstractions.Features.Transactions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Extensions;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.Test.Utilities;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Tests.Integration.Persistence
{
    [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class SqlServerSetMergeTests : IClassFixture<SqlServerFhirStorageTestsFixture>
    {
        private readonly SqlServerFhirDataStore _store;
        private readonly XUnitLogger<SqlServerSetMergeTests> _logger;
        private readonly FhirJsonSerializer _jsonSerializer;
        private readonly SqlConnectionWrapperFactory _sqlConnectionWrapperFactory;
        private readonly SqlServerFhirStorageTestsFixture _fixture;

        public SqlServerSetMergeTests(SqlServerFhirStorageTestsFixture fixture, ITestOutputHelper testOutputHelper)
        {
            _fixture = fixture;
            _store = (SqlServerFhirDataStore)fixture.GetService<IFhirDataStore>();
            _jsonSerializer = new FhirJsonSerializer(null);
            _logger = XUnitLogger<SqlServerSetMergeTests>.Create(testOutputHelper);
            _sqlConnectionWrapperFactory = fixture.SqlConnectionWrapperFactory;
        }

        [Fact]
        public async Task GivenSetOfResources_MergeAndGet()
        {
            var patientId = Guid.NewGuid().ToString();
            var patientWrapper = GetResourceWrapper(Samples.GetDefaultPatient().UpdateId(patientId));
            var observationId = Guid.NewGuid().ToString();
            var observationWrapper = GetResourceWrapper(Samples.GetDefaultObservation().UpdateId(observationId));

            // create both
            var mergeOutcome = await _store.MergeAsync(
                new List<ResourceWrapperOperation>
                {
                    new ResourceWrapperOperation(patientWrapper, true, true, null, false, false, bundleResourceContext: null),
                    new ResourceWrapperOperation(observationWrapper, true, true, null, false, false, bundleResourceContext: null),
                },
                default);
            Assert.NotNull(mergeOutcome);
            Assert.Equal(2, mergeOutcome.Count);
            Assert.Equal(2, mergeOutcome.Results.Count(r => r.Value.IsOperationSuccessful));
            var patientOutcome = mergeOutcome.Results.Values.FirstOrDefault(_ => _.UpsertOutcome.Wrapper.ResourceId == patientId).UpsertOutcome;
            Assert.NotNull(patientOutcome);
            Assert.Equal(SaveOutcomeType.Created, patientOutcome.OutcomeType);
            Assert.Equal("1", patientOutcome.Wrapper.Version);
            var observationOutcome = mergeOutcome.Results.Values.FirstOrDefault(_ => _.UpsertOutcome.Wrapper.ResourceId == observationId).UpsertOutcome;
            Assert.NotNull(observationOutcome);
            Assert.Equal(SaveOutcomeType.Created, observationOutcome.OutcomeType);
            Assert.Equal("1", observationOutcome.Wrapper.Version);

            var wrappers = await _store.GetAsync(new List<ResourceKey> { new ResourceKey("Patient", patientId), new ResourceKey("Observation", observationId) }, default);
            _logger.LogInformation($"wrappers.Count={wrappers.Count}");
            Assert.Equal(2, wrappers.Count);
            Assert.NotNull(wrappers.FirstOrDefault(_ => _.ResourceId == patientId));
            Assert.NotNull(wrappers.FirstOrDefault(_ => _.ResourceId == observationId));

            // update patient
            _logger.LogInformation($"update patient");
            UpdateResource(patientWrapper);
            mergeOutcome = await _store.MergeAsync(
                new List<ResourceWrapperOperation>
                {
                    new ResourceWrapperOperation(patientWrapper, true, true, null, false, false, bundleResourceContext: null),
                    new ResourceWrapperOperation(observationWrapper, true, true, null, false, false, bundleResourceContext: null),
                },
                default);
            Assert.NotNull(mergeOutcome);
            Assert.Equal(2, mergeOutcome.Count);
            Assert.Equal(2, mergeOutcome.Results.Count(r => r.Value.IsOperationSuccessful));
            patientOutcome = mergeOutcome.Results.Values.FirstOrDefault(_ => _.UpsertOutcome.Wrapper.ResourceId == patientId).UpsertOutcome;
            Assert.NotNull(patientOutcome);
            Assert.Equal(SaveOutcomeType.Updated, patientOutcome.OutcomeType);
            Assert.Equal("2", patientOutcome.Wrapper.Version);
            observationOutcome = mergeOutcome.Results.Values.FirstOrDefault(_ => _.UpsertOutcome.Wrapper.ResourceId == observationId).UpsertOutcome;
            Assert.NotNull(observationOutcome);
            Assert.Equal(SaveOutcomeType.Updated, observationOutcome.OutcomeType);
            Assert.Equal("1", observationOutcome.Wrapper.Version);

            // update observation
            _logger.LogInformation($"update observation");
            UpdateResource(observationWrapper);
            mergeOutcome = await _store.MergeAsync(
                new List<ResourceWrapperOperation>
                {
                    new ResourceWrapperOperation(patientWrapper, true, true, null, false, false, bundleResourceContext: null),
                    new ResourceWrapperOperation(observationWrapper, true, true, null, false, false, bundleResourceContext: null),
                },
                default);
            Assert.NotNull(mergeOutcome);
            Assert.Equal(2, mergeOutcome.Count);
            Assert.Equal(2, mergeOutcome.Results.Count(r => r.Value.IsOperationSuccessful));
            patientOutcome = mergeOutcome.Results.Values.FirstOrDefault(_ => _.UpsertOutcome.Wrapper.ResourceId == patientId).UpsertOutcome;
            Assert.NotNull(patientOutcome);
            Assert.Equal(SaveOutcomeType.Updated, patientOutcome.OutcomeType);
            Assert.Equal("2", patientOutcome.Wrapper.Version);
            observationOutcome = mergeOutcome.Results.Values.FirstOrDefault(_ => _.UpsertOutcome.Wrapper.ResourceId == observationId).UpsertOutcome;
            Assert.NotNull(observationOutcome);
            Assert.Equal(SaveOutcomeType.Updated, observationOutcome.OutcomeType);
            Assert.Equal("2", observationOutcome.Wrapper.Version);
        }

        [Fact]
        public async Task GivenMergeBlockedInsideItsTransaction_WhenRequestIsCancelled_ThenNoTransactionIsLeftOpen()
        {
            await AssertCancelledMergeLeavesNoOpenTransaction(enlist: false);
        }

        [Fact]
        public async Task GivenEnlistedMergeBlockedInsideItsTransaction_WhenRequestIsCancelled_ThenNoTransactionIsLeftOpen()
        {
            await AssertCancelledMergeLeavesNoOpenTransaction(enlist: true);
        }

        private async Task AssertCancelledMergeLeavesNoOpenTransaction(bool enlist)
        {
            var patientWrapper = GetResourceWrapper(Samples.GetDefaultPatient().UpdateId(Guid.NewGuid().ToString()));

            // The blocker holds a table lock that MergeResources needs only after it has begun its transaction and written dbo.Resource.
            await using var blocker = new SqlConnection(SqlRetryServiceTests.NonPooled(_fixture.TestConnectionString));
            await blocker.OpenAsync();
            short blockerSessionId = await SqlRetryServiceTests.GetSessionIdAsync(blocker);
            await using SqlTransaction blockerTransaction = blocker.BeginTransaction();
            await using (var lockCommand = new SqlCommand("SELECT TOP 1 1 FROM dbo.StringSearchParam WITH (TABLOCKX, HOLDLOCK)", blocker, blockerTransaction))
            {
                await lockCommand.ExecuteNonQueryAsync();
            }

            short mergeSessionId;
            try
            {
                using var cancellationTokenSource = new CancellationTokenSource();
                var operations = new List<ResourceWrapperOperation> { new ResourceWrapperOperation(patientWrapper, true, true, null, false, false, bundleResourceContext: null) };
                if (enlist)
                {
                    // A sequential transaction bundle runs every merge inside one SqlTransactionScope.
                    using (ITransactionScope transactionScope = _fixture.SqlTransactionHandler.BeginTransaction())
                    {
                        Task merge = _store.MergeAsync(operations, new MergeOptions(enlistTransaction: true), cancellationTokenSource.Token);
                        mergeSessionId = await WaitForBlockedMergeAsync(blockerSessionId);
                        cancellationTokenSource.Cancel();
                        await Assert.ThrowsAnyAsync<Exception>(() => merge);
                    }
                }
                else
                {
                    Task merge = _store.MergeAsync(operations, MergeOptions.Default, cancellationTokenSource.Token);
                    mergeSessionId = await WaitForBlockedMergeAsync(blockerSessionId);
                    Assert.True(await SqlRetryServiceTests.GetOpenTransactionCountAsync(_fixture.TestConnectionString, mergeSessionId) > 0);
                    cancellationTokenSource.Cancel();
                    await Assert.ThrowsAnyAsync<Exception>(() => merge);
                }

                Assert.Equal(0, await SqlRetryServiceTests.GetOpenTransactionCountAsync(_fixture.TestConnectionString, mergeSessionId));
            }
            finally
            {
                await blockerTransaction.RollbackAsync();
            }

            var wrappers = await _store.GetAsync(new List<ResourceKey> { new ResourceKey("Patient", patientWrapper.ResourceId) }, default);
            Assert.Empty(wrappers);
        }

        private async System.Threading.Tasks.Task<short> WaitForBlockedMergeAsync(short blockerSessionId)
        {
            await using var connection = new SqlConnection(SqlRetryServiceTests.NonPooled(_fixture.TestConnectionString));
            await connection.OpenAsync();
            await using var command = new SqlCommand(
                @"SELECT TOP 1 R.session_id
FROM sys.dm_exec_requests R CROSS APPLY sys.dm_exec_sql_text(R.sql_handle) T
WHERE R.blocking_session_id = @BlockerSessionId AND object_name(T.objectid, T.dbid) = 'MergeResources'",
                connection);
            command.Parameters.AddWithValue("@BlockerSessionId", blockerSessionId);

            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < TimeSpan.FromSeconds(60))
            {
                if (await command.ExecuteScalarAsync() is short sessionId)
                {
                    return sessionId;
                }

                await Task.Delay(100);
            }

            throw new TimeoutException("MergeResources did not block on the test lock.");
        }

        private ResourceWrapper GetResourceWrapper(ResourceElement resource)
        {
            var poco = resource.ToPoco();
            poco.VersionId = "1";
            poco.Meta ??= new Meta();
            poco.Meta.LastUpdated = DateTime.UtcNow;

            var str = _jsonSerializer.SerializeToString(poco);
            var raw = new RawResource(str, FhirResourceFormat.Json, true);
            var wrapper = new ResourceWrapper(resource, raw, new ResourceRequest("Merge"), false, null, null, null, "hash");
            wrapper.LastModified = DateTime.UtcNow;
            return wrapper;
        }

        private static void UpdateResource(ResourceWrapper resource)
        {
            var rawResourceData = resource.RawResource.Data;
            if (resource.ResourceTypeName == "Observation")
            {
                rawResourceData = rawResourceData.Replace("\"value\":67,", "\"value\":167,");
            }
            else if (resource.ResourceTypeName == "Patient")
            {
                rawResourceData = rawResourceData.Replace("\"birthDate\":\"1974-12-25\"", "\"birthDate\":\"2000-01-01\"");
            }

            resource.RawResource = new RawResource(rawResourceData, FhirResourceFormat.Json, true);
        }
    }
}
