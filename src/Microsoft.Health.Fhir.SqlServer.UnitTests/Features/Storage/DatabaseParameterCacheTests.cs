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
        [InlineData(250, 250)]
        [InlineData(null, 150)]
        public async Task GivenAMaxPoolSizeSetting_WhenLoaded_ThenTheConnectionIsOpenedWithTheConfiguredPoolSize(int? maxPoolSize, int expectedMaxPoolSize)
        {
            // Arrange: SqlClient pools connections by connection string, so capture it when the connection is opened.
            // OpenAsync hands itself to the retry logic provider first, which records it and fails instead of connecting.
            string openedConnectionString = null;
            var retryLogicProvider = Substitute.For<SqlRetryLogicBaseProvider>();
            retryLogicProvider.ExecuteAsync(Arg.Any<object>(), Arg.Any<Func<Task>>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    openedConnectionString = call.ArgAt<SqlConnection>(0).ConnectionString;
                    return Task.FromException(new InvalidOperationException("not connecting"));
                });
            using var connection = new SqlConnection("Data Source=localhost;Encrypt=True;Initial Catalog=fhir;Max Pool Size=150") { RetryLogicProvider = retryLogicProvider };
            _connectionBuilder.GetSqlConnectionAsync(Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(connection));
            var configuration = Options.Create(new SqlServerDataStoreConfiguration { MaxPoolSize = maxPoolSize });
            var cache = new DatabaseParameterCache(_connectionBuilder, NullLogger<DatabaseParameterCache>.Instance, sqlServerDataStoreConfiguration: configuration);

            // Act
            await cache.GetAsync(partition: null);

            // Assert
            var builder = new SqlConnectionStringBuilder(openedConnectionString);
            Assert.Equal(expectedMaxPoolSize, builder.MaxPoolSize);
            Assert.Equal("fhir", builder.InitialCatalog);
        }
    }
}
