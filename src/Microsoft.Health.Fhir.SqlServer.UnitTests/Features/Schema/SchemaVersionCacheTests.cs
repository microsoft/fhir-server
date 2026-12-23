// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Fhir.SqlServer.Features.Partitions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Schema
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Caching)]
    public class SchemaVersionCacheTests
    {
        private readonly ISqlConnectionBuilder _connectionBuilder = Substitute.For<ISqlConnectionBuilder>();
        private readonly SchemaInformation _applicationSchema = new(SchemaVersionConstants.Min, SchemaVersionConstants.Max);
        private readonly SchemaVersionCache _cache;

        public SchemaVersionCacheTests()
        {
            _cache = new SchemaVersionCache(
                _connectionBuilder,
                Options.Create(new SqlServerDataStoreConfiguration()),
                _applicationSchema,
                NullLogger<SchemaVersionCache>.Instance);
        }

        [Fact]
        public async Task GivenNoPartition_WhenLoaded_ThenTheApplicationSchemaKeptCurrentByTheSchemaJobIsReturned()
        {
            // Act
            SchemaInformation schema = await _cache.GetAsync(partition: null);

            // Assert: the same instance, so a version the schema job sets later is seen at once, and no database is read.
            Assert.Same(_applicationSchema, schema);
            Assert.Empty(_connectionBuilder.ReceivedCalls());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GivenAPartitionWhoseVersionCannotBeRead_WhenLoaded_ThenOnlyThatPartitionIsUnavailableAndTheFailureIsNotCached(bool async)
        {
            // Arrange
            _connectionBuilder.GetSqlConnectionAsync(Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
                .Returns<Task<SqlConnection>>(_ => throw new InvalidOperationException("database unavailable"));
            _connectionBuilder.GetSqlConnection(Arg.Any<string>(), Arg.Any<int?>())
                .Returns<SqlConnection>(_ => throw new InvalidOperationException("database unavailable"));
            var partition = new SqlPartitionInfo { Id = "a", Database = "database-a" };

            // Act / Assert: each request tries to read the version again.
            await Assert.ThrowsAsync<ServiceUnavailableException>(async () => _ = async ? await _cache.GetAsync(partition) : _cache.Get(partition));
            await Assert.ThrowsAsync<ServiceUnavailableException>(async () => _ = async ? await _cache.GetAsync(partition) : _cache.Get(partition));
            Assert.Equal(2, _connectionBuilder.ReceivedCalls().Count());
            Assert.Same(_applicationSchema, _cache.Get(partition: null));
        }
    }
}
