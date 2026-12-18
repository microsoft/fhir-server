// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.UnitTests.Extensions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Tests.Integration.Persistence;

[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.SearchParameterStatus)]
public class SqlServerSearchParameterInitializationTests : IClassFixture<SqlServerFhirStorageTestsFixture>
{
    private readonly SqlServerFhirStorageTestsFixture _fixture;
    private readonly ITestOutputHelper _testOutputHelper;

    public SqlServerSearchParameterInitializationTests(SqlServerFhirStorageTestsFixture fixture, ITestOutputHelper testOutputHelper)
    {
        _fixture = fixture;
        _testOutputHelper = testOutputHelper;
    }

    [Fact]
    public async Task GivenANewDatabase_WhenGettingSearchParameters_ThenNoneAreInvalid()
    {
        // Assert off base database.
        await CheckSearchParametersForInvalid();
    }

    [Fact]
    public async Task GivenADatabaseWithSearchParametersDisabled_WhenInitializing_ThenDisabledSearchParametersStayDisabled()
    {
        // Arrange
        var defaultSearchParameterStatuses = (await _fixture.SqlServerSearchParameterStatusDataStore.GetSearchParameterStatuses(CancellationToken.None)).ToList();
        var originalStatuses = defaultSearchParameterStatuses.Where((_, index) => (index + 1) % 5 == 0).ToList();
        var lastUpdated = defaultSearchParameterStatuses.Max(s => s.LastUpdated);
        var updatedSearchparameterStatuses = originalStatuses.Select(s => new ResourceSearchParameterStatus
        {
            Uri = s.Uri,
            Status = SearchParameterStatus.Disabled,
            IsPartiallySupported = s.IsPartiallySupported,
            LastUpdated = lastUpdated,
        }).ToList();

        try
        {
            // Disable every 5th search parameter.
            await _fixture.SqlServerSearchParameterStatusDataStore.UpsertStatuses(updatedSearchparameterStatuses, CancellationToken.None);

            // Act - exception will be thrown when getting status if any are null.
            await _fixture.SqlServerFhirModel.Initialize(SchemaVersionConstants.Max, CancellationToken.None);
            var reInitializedSearchParameterStatuses = (await _fixture.SqlServerSearchParameterStatusDataStore.GetSearchParameterStatuses(CancellationToken.None)).ToList();

            // Assert
            updatedSearchparameterStatuses.ForEach(
                updatedSearchParameterStatus =>
                {
                    var reInitializedSearchParameterStatus = reInitializedSearchParameterStatuses.Single(s => s.Uri == updatedSearchParameterStatus.Uri);
                    Assert.Equal(updatedSearchParameterStatus.Status, reInitializedSearchParameterStatus.Status);
                });
        }
        finally
        {
            // The class fixture is shared: restore Unsupported as well as Enabled/Supported states.
            var currentStatuses = await _fixture.SqlServerSearchParameterStatusDataStore.GetSearchParameterStatuses(CancellationToken.None);
            var currentLastUpdated = currentStatuses.Max(s => s.LastUpdated);
            originalStatuses.ForEach(s => s.LastUpdated = currentLastUpdated);
            await _fixture.SqlServerSearchParameterStatusDataStore.UpsertStatuses(originalStatuses, CancellationToken.None);
        }
    }

    [Fact]
    public async Task GivenSearchParametersMarkedUnsupportedInTheFile_WhenInitializing_ThenTheyRemainUnsupportedInTheDatabase()
    {
        // Arrange - collect every URI that the file-based data store marks as Unsupported.
        // These are the search parameters listed in Data/{Version}/unsupported-search-parameters.json
        // and must never be overwritten by SqlServerFhirModel.InitializeSearchParameterStatuses,
        // otherwise the server would silently return empty results (with 200 OK) for those params
        // instead of an OperationOutcome warning.
        var fileStatuses = (await _fixture.FilebasedSearchParameterStatusDataStore.GetSearchParameterStatuses(CancellationToken.None)).ToList();
        var expectedUnsupportedUris = fileStatuses
            .Where(s => s.Status == SearchParameterStatus.Unsupported)
            .Select(s => s.Uri)
            .ToList();

        Assert.NotEmpty(expectedUnsupportedUris);

        // Act - re-run the initializer. This exercises the code path that previously overwrote
        // Unsupported with Enabled/Supported on every startup.
        await _fixture.SqlServerFhirModel.Initialize(SchemaVersionConstants.Max, CancellationToken.None);

        // Assert - every URI that came from the file as Unsupported is still Unsupported in SQL.
        var dbStatuses = (await _fixture.SqlServerSearchParameterStatusDataStore.GetSearchParameterStatuses(CancellationToken.None))
            .ToDictionary(s => s.Uri);

        foreach (var uri in expectedUnsupportedUris)
        {
            Assert.True(dbStatuses.TryGetValue(uri, out var dbStatus), $"Expected search parameter '{uri}' to exist in the SQL SearchParam table.");
            Assert.Equal(SearchParameterStatus.Unsupported, dbStatus.Status);
        }
    }

    private async Task CheckSearchParametersForInvalid()
    {
        // Assert - will throw SearchParameterNotSupportedException is invalid search parameters exist.
        await _fixture.SqlServerSearchParameterStatusDataStore.GetSearchParameterStatuses(CancellationToken.None);

        // Assert again - ensure there are no null rows.
        using (SqlConnectionWrapper sqlConnectionWrapper = await _fixture.SqlConnectionWrapperFactory.ObtainSqlConnectionWrapperAsync(CancellationToken.None, true))
        using (SqlCommandWrapper sqlCommandWrapper = sqlConnectionWrapper.CreateRetrySqlCommand())
        {
            sqlCommandWrapper.CommandText = @"
                SELECT *
                FROM dbo.SearchParam
                WHERE LastUpdated IS NULL OR Status IS NULL OR IsPartiallySupported IS NULL;
            ";

            using (var reader = await sqlCommandWrapper.ExecuteReaderAsync(CancellationToken.None))
            {
                if (reader.HasRows)
                {
                    Assert.Fail("Rows exist where LastUpdated IS NULL OR Status IS NULL OR IsPartiallySupported IS NULL");
                }
            }
        }
    }
}
