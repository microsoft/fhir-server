// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Caching)]
    public class DatabaseParameterCacheTests
    {
        private readonly ISqlConnectionBuilder _connectionBuilder = Substitute.For<ISqlConnectionBuilder>();

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GivenTheParametersCannotBeRead_WhenLoaded_ThenEveryParameterUsesItsDefault(bool async)
        {
            // Arrange
            _connectionBuilder.GetSqlConnectionAsync(Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
                .Returns<Task<SqlConnection>>(_ => throw new InvalidOperationException("database unavailable"));
            _connectionBuilder.GetSqlConnection(Arg.Any<string>(), Arg.Any<int?>())
                .Returns<SqlConnection>(_ => throw new InvalidOperationException("database unavailable"));
            var cache = new DatabaseParameterCache(_connectionBuilder, NullLogger<DatabaseParameterCache>.Instance);

            // Act
            DatabaseParameters parameters = async ? await cache.GetAsync(partition: null) : cache.Get(partition: null);

            // Assert
            Assert.Equal(5000, parameters.GetNumber("Search.LongRunningQueryDetails.Threshold", 5000));
            Assert.True(parameters.IsEnabled("Search.LongRunningQueryDetails.IsEnabled", defaultValue: true));
        }

        [Fact]
        public async Task GivenTheLoadIsCancelled_WhenLoaded_ThenTheCancellationIsNotTreatedAsAReadFailure()
        {
            // Arrange: the token is cancelled while the parameters are being read.
            using var cancellation = new CancellationTokenSource();
            _connectionBuilder.GetSqlConnectionAsync(Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
                .Returns<Task<SqlConnection>>(call =>
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(call.ArgAt<CancellationToken>(2));
                });
            var cache = new DatabaseParameterCache(_connectionBuilder, NullLogger<DatabaseParameterCache>.Instance);

            // Act / Assert
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cache.GetAsync(partition: null, cancellation.Token));
        }

        [Theory]
        [InlineData(250, true)]
        [InlineData(250, false)]
        [InlineData(null, true)]
        [InlineData(null, false)]
        public async Task GivenAMaxPoolSizeSetting_WhenLoaded_ThenTheConnectionIsRequestedWithTheConfiguredPoolSize(int? maxPoolSize, bool async)
        {
            // Arrange: the substituted builder returns no connection, so the load falls back to defaults after the request is recorded.
            var configuration = Options.Create(new SqlServerDataStoreConfiguration { MaxPoolSize = maxPoolSize });
            var cache = new DatabaseParameterCache(_connectionBuilder, NullLogger<DatabaseParameterCache>.Instance, sqlServerDataStoreConfiguration: configuration);

            // Act
            _ = async ? await cache.GetAsync(partition: null) : cache.Get(partition: null);

            // Assert
            if (async)
            {
                await _connectionBuilder.Received(1).GetSqlConnectionAsync(Arg.Any<string>(), maxPoolSize, Arg.Any<CancellationToken>());
            }
            else
            {
                _connectionBuilder.Received(1).GetSqlConnection(Arg.Any<string>(), maxPoolSize);
            }
        }
    }
}
