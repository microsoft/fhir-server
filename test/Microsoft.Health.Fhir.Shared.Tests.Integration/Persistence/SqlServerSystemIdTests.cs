// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Tests.Integration.Persistence
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class SqlServerSystemIdTests : IClassFixture<SqlServerFhirStorageTestsFixture>
    {
        private readonly SqlServerFhirStorageTestsFixture _fixture;

        public SqlServerSystemIdTests(SqlServerFhirStorageTestsFixture fixture)
        {
            _fixture = fixture;
        }

        [Fact]
        public async Task GivenNewSystemsOf255And256Characters_WhenTheyAreStored_ThenEachGetsItsOwnFullLengthRow()
        {
            // Arrange
            string system255 = "urn:test:" + Guid.NewGuid().ToString("N") + new string('s', 255 - 9 - 32);
            string system256 = system255 + "t";

            // Act
            int id255 = _fixture.SqlServerFhirModel.GetSystemId(system255);
            int id256 = _fixture.SqlServerFhirModel.GetSystemId(system256);

            // Assert
            Assert.NotEqual(id255, id256);
            Assert.Equal(system255, await GetStoredSystem(id255));
            Assert.Equal(system256, await GetStoredSystem(id256));
        }

        private async Task<string> GetStoredSystem(int systemId)
        {
            await using var connection = new SqlConnection(_fixture.TestConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("SELECT Value FROM dbo.System WHERE SystemId = @SystemId", connection);
            command.Parameters.AddWithValue("@SystemId", systemId);
            return (string)await command.ExecuteScalarAsync();
        }
    }
}
