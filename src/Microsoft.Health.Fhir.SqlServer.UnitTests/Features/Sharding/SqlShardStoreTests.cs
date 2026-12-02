// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    public sealed class SqlShardStoreTests
    {
        private static readonly ResourceLocatorEntry Locator = new("Observation", "o1", 7);
        private static readonly CompartmentPointerEntry Pointer = new("p1", "Observation", "o1", 7);

        private readonly ISqlRetryService _retryService = Substitute.For<ISqlRetryService>();
        private readonly SqlShardStore _store;

        public SqlShardStoreTests()
        {
            ISqlServerFhirModel model = Substitute.For<ISqlServerFhirModel>();
            model.GetResourceTypeId("Observation").Returns((short)96);
            model.GetResourceTypeName((short)96).Returns("Observation");

            // The routing-row operations never touch the data store.
            var dataStore = (SqlServerFhirDataStore)RuntimeHelpers.GetUninitializedObject(typeof(SqlServerFhirDataStore));
            _store = new SqlShardStore(1, dataStore, _retryService, model, () => Substitute.For<ISearchService>(), NullLogger.Instance)
            {
                TimeoutRetryDelay = TimeSpan.Zero,
            };
        }

        [Fact]
        public async Task GivenALocatorPutThatTimesOutOnce_WhenPutting_ThenItIsRerunAndReturnsTheEffectiveLocators()
        {
            // Arrange - a network blip surfaces as an execution timeout, which the SQL retry service does not retry.
            SetupLocatorReader(CreateExecutionTimeout(), Locator);

            // Act
            IReadOnlyList<ResourceLocatorEntry> effective = await _store.PutResourceLocatorsAsync(new[] { Locator }, CancellationToken.None);

            // Assert
            Assert.Equal(Locator, Assert.Single(effective));
            await ReceivedLocatorReads(2);
        }

        [Fact]
        public async Task GivenAPointerPutThatTimesOutOnce_WhenPutting_ThenItIsRerun()
        {
            // Arrange
            int calls = 0;
            SetupExecuteSql(_ => ++calls == 1 ? throw CreateExecutionTimeout() : Task.CompletedTask);

            // Act
            await _store.PutCompartmentPointersAsync(new[] { Pointer }, CancellationToken.None);

            // Assert
            Assert.Equal(2, calls);
        }

        [Fact]
        public async Task GivenALocatorPutThatKeepsTimingOut_WhenPutting_ThenItThrowsAfterThreeRetries()
        {
            // Arrange
            SqlException timeout = CreateExecutionTimeout();
            SetupLocatorReader(timeout, timeout, timeout, timeout, timeout);

            // Act
            SqlException thrown = await Assert.ThrowsAsync<SqlException>(() => _store.PutResourceLocatorsAsync(new[] { Locator }, CancellationToken.None));

            // Assert
            Assert.Same(timeout, thrown);
            await ReceivedLocatorReads(4);
        }

        [Fact]
        public async Task GivenANonTimeoutFailure_WhenPutting_ThenItIsNotRerun()
        {
            // Arrange
            SqlException failure = SqlExceptionFactory.GetSqlException(547, "The INSERT statement conflicted with the FOREIGN KEY constraint.");
            SetupLocatorReader(failure);

            // Act
            SqlException thrown = await Assert.ThrowsAsync<SqlException>(() => _store.PutResourceLocatorsAsync(new[] { Locator }, CancellationToken.None));

            // Assert
            Assert.Same(failure, thrown);
            await ReceivedLocatorReads(1);
        }

        [Fact]
        public async Task GivenAnAmbientTransaction_WhenAPointerDeleteTimesOut_ThenItIsNotRerun()
        {
            // Arrange - a timeout dooms an enlisted transaction, so a rerun cannot help.
            int calls = 0;
            SetupExecuteSql(_ =>
            {
                calls++;
                throw CreateExecutionTimeout();
            });

            // Act
            using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            {
                await Assert.ThrowsAsync<SqlException>(() => _store.DeleteCompartmentPointersAsync(new[] { Pointer }, CancellationToken.None));
            }

            // Assert
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task GivenACancelledWrite_WhenALocatorPutTimesOut_ThenItIsNotRerun()
        {
            // Arrange
            using var cancellation = new CancellationTokenSource();
            _retryService.ExecuteReaderAsync(Arg.Any<SqlCommand>(), Arg.Any<Func<SqlDataReader, ResourceLocatorEntry>>(), Arg.Any<ILogger>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
                .Returns<IReadOnlyList<ResourceLocatorEntry>>(_ =>
                {
                    cancellation.Cancel();
                    throw CreateExecutionTimeout();
                });

            // Act
            await Assert.ThrowsAsync<SqlException>(() => _store.PutResourceLocatorsAsync(new[] { Locator }, cancellation.Token));

            // Assert
            await ReceivedLocatorReads(1);
        }

        private static SqlException CreateExecutionTimeout()
            => SqlExceptionFactory.GetSqlException(
                "Execution Timeout Expired.  The timeout period elapsed prior to completion of the operation or the server is not responding.",
                new Win32Exception(258, "The wait operation timed out."));

        private void SetupLocatorReader(params object[] outcomes)
        {
            int call = 0;
            _retryService.ExecuteReaderAsync(Arg.Any<SqlCommand>(), Arg.Any<Func<SqlDataReader, ResourceLocatorEntry>>(), Arg.Any<ILogger>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
                .Returns<IReadOnlyList<ResourceLocatorEntry>>(_ => outcomes[call++] switch
                {
                    Exception e => throw e,
                    ResourceLocatorEntry locator => new[] { locator },
                    _ => throw new InvalidOperationException(),
                });
        }

        private void SetupExecuteSql(Func<SqlCommand, Task> action)
        {
            _retryService.ExecuteSql(Arg.Any<SqlCommand>(), Arg.Any<Func<SqlCommand, CancellationToken, Task>>(), Arg.Any<ILogger>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string>())
                .Returns(call => action(call.Arg<SqlCommand>()));
        }

        private async Task ReceivedLocatorReads(int count)
        {
            await _retryService.Received(count).ExecuteReaderAsync(Arg.Any<SqlCommand>(), Arg.Any<Func<SqlDataReader, ResourceLocatorEntry>>(), Arg.Any<ILogger>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
        }
    }
}
