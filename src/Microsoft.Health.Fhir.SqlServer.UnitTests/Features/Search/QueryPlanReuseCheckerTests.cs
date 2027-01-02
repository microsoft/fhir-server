// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Messages.Search;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
public class QueryPlanReuseCheckerTests
{
    private const string PatientNameUri = "http://hl7.org/fhir/SearchParameter/Patient-name";
    private const string PatientAddressUri = "http://hl7.org/fhir/SearchParameter/Patient-address";
    private const string PatientGenderUri = "http://hl7.org/fhir/SearchParameter/Patient-gender";

    private readonly ISqlRetryService _sqlRetryService;
    private readonly FhirSqlServerConfiguration _fhirSqlServerConfiguration = new FhirSqlServerConfiguration { EnableQueryPlanReuseChecker = true };
    private readonly ILogger<QueryPlanReuseChecker> _logger;
    private int _statisticsReads;

    public QueryPlanReuseCheckerTests()
    {
        _sqlRetryService = Substitute.For<ISqlRetryService>();
        _logger = NullLogger<QueryPlanReuseChecker>.Instance;
    }

    [Fact]
    public void GivenQueryPlanReuseChecker_WhenNotInitialized_ThenCanReuseQueryPlanReturnsTrue()
    {
        // Arrange
        var checker = new QueryPlanReuseChecker(_sqlRetryService, _fhirSqlServerConfiguration, _logger);
        var searchOptions = CreateSearchOptions(new List<SearchParameterInfo>());

        // Act
        bool result = checker.CanReuseQueryPlan(searchOptions);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void GivenQueryPlanReuseChecker_WhenNotEnabled_ThenCanReuseQueryPlanReturnsTrue()
    {
        // Arrange
        var fhirSqlServerConfiguration = new FhirSqlServerConfiguration { EnableQueryPlanReuseChecker = false };
        var checker = new QueryPlanReuseChecker(_sqlRetryService, fhirSqlServerConfiguration, _logger);
        var searchOptions = CreateSearchOptions(new List<SearchParameterInfo>());

        // Act
        bool result = checker.CanReuseQueryPlan(searchOptions);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void GivenQueryPlanReuseChecker_WhenInitializedWithNoSkewedParameters_ThenCanReuseQueryPlanReturnsTrue()
    {
        // Arrange
        var checker = CreateInitializedChecker(new HashSet<string>());
        var searchParameter = new SearchParameterInfo("name", "name", SearchParamType.String, new Uri("http://hl7.org/fhir/SearchParameter/Patient-name"));
        var searchOptions = CreateSearchOptions(new List<SearchParameterInfo> { searchParameter });

        // Act
        bool result = checker.CanReuseQueryPlan(searchOptions);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void GivenQueryPlanReuseChecker_WhenSearchParameterIsSkewed_ThenCanReuseQueryPlanReturnsFalse()
    {
        // Arrange
        string skewedUri = "http://hl7.org/fhir/SearchParameter/Patient-name";
        var skewedParameters = CreateSkewedParameterGroups(skewedUri);
        var checker = CreateInitializedChecker(skewedParameters);
        var searchParameter = new SearchParameterInfo("name", "name", SearchParamType.String, new Uri(skewedUri));
        var searchOptions = CreateSearchOptions(new List<SearchParameterInfo> { searchParameter });

        // Act
        bool result = checker.CanReuseQueryPlan(searchOptions);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void GivenQueryPlanReuseChecker_WhenSearchParameterIsNotSkewed_ThenCanReuseQueryPlanReturnsTrue()
    {
        // Arrange
        string skewedUri = "http://hl7.org/fhir/SearchParameter/Patient-name";
        string nonSkewedUri = "http://hl7.org/fhir/SearchParameter/Patient-gender";
        var skewedParameters = CreateSkewedParameterGroups(skewedUri);
        var checker = CreateInitializedChecker(skewedParameters);
        var searchParameter = new SearchParameterInfo("gender", "gender", SearchParamType.Token, new Uri(nonSkewedUri));
        var searchOptions = CreateSearchOptions(new List<SearchParameterInfo> { searchParameter });

        // Act
        bool result = checker.CanReuseQueryPlan(searchOptions);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void GivenQueryPlanReuseChecker_WhenMultipleParametersAndOneIsSkewed_ThenCanReuseQueryPlanReturnsFalse()
    {
        // Arrange
        string skewedUri = "http://hl7.org/fhir/SearchParameter/Patient-name";
        string nonSkewedUri = "http://hl7.org/fhir/SearchParameter/Patient-gender";
        var skewedParameters = CreateSkewedParameterGroups(skewedUri);
        var checker = CreateInitializedChecker(skewedParameters);
        var searchParameters = new List<SearchParameterInfo>
        {
            new SearchParameterInfo("gender", "gender", SearchParamType.Token, new Uri(nonSkewedUri)),
            new SearchParameterInfo("name", "name", SearchParamType.String, new Uri(skewedUri)),
        };
        var searchOptions = CreateSearchOptions(searchParameters);

        // Act
        bool result = checker.CanReuseQueryPlan(searchOptions);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void GivenQueryPlanReuseChecker_WhenMultipleParametersAndNoneAreSkewed_ThenCanReuseQueryPlanReturnsTrue()
    {
        // Arrange
        string skewedUri = "http://hl7.org/fhir/SearchParameter/Patient-address";
        var skewedParameters = CreateSkewedParameterGroups(skewedUri);
        var checker = CreateInitializedChecker(skewedParameters);
        var searchParameters = new List<SearchParameterInfo>
        {
            new SearchParameterInfo("gender", "gender", SearchParamType.Token, new Uri("http://hl7.org/fhir/SearchParameter/Patient-gender")),
            new SearchParameterInfo("name", "name", SearchParamType.String, new Uri("http://hl7.org/fhir/SearchParameter/Patient-name")),
        };
        var searchOptions = CreateSearchOptions(searchParameters);

        // Act
        bool result = checker.CanReuseQueryPlan(searchOptions);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void GivenQueryPlanReuseChecker_WhenEmptySearchParameters_ThenCanReuseQueryPlanReturnsTrue()
    {
        // Arrange
        string skewedUri = "http://hl7.org/fhir/SearchParameter/Patient-name";
        var skewedParameters = CreateSkewedParameterGroups(skewedUri);
        var checker = CreateInitializedChecker(skewedParameters);
        var searchOptions = CreateSearchOptions(new List<SearchParameterInfo>());

        // Act
        bool result = checker.CanReuseQueryPlan(searchOptions);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task GivenQueryPlanReuseChecker_WhenHandleNotificationCalled_ThenStorageReadyIsSet()
    {
        // Arrange
        var checker = new QueryPlanReuseChecker(_sqlRetryService, _fhirSqlServerConfiguration, _logger);
        var notification = new SearchParametersInitializedNotification();

        // Act
        await checker.HandleAsync(notification, CancellationToken.None);

        // Assert - Verify by checking the private field through reflection
        var storageReadyField = typeof(QueryPlanReuseChecker)
            .GetField("_storageReady", BindingFlags.NonPublic | BindingFlags.Instance);
        bool storageReady = (bool)storageReadyField.GetValue(checker);
        Assert.True(storageReady);
    }

    [Fact]
    public void GivenQueryPlanReuseChecker_WhenMultipleSkewedParameters_ThenAllAreChecked()
    {
        // Arrange
        string skewedUri1 = "http://hl7.org/fhir/SearchParameter/Patient-name";
        string skewedUri2 = "http://hl7.org/fhir/SearchParameter/Patient-address";
        var skewedData = new HashSet<string>
        {
            skewedUri1,
            skewedUri2,
        };
        var checker = CreateInitializedChecker(skewedData);

        // Test with first skewed parameter
        var searchOptions1 = CreateSearchOptions(new List<SearchParameterInfo>
        {
            new SearchParameterInfo("name", "name", SearchParamType.String, new Uri(skewedUri1)),
        });

        // Test with second skewed parameter
        var searchOptions2 = CreateSearchOptions(new List<SearchParameterInfo>
        {
            new SearchParameterInfo("address", "address", SearchParamType.String, new Uri(skewedUri2)),
        });

        // Act & Assert
        Assert.False(checker.CanReuseQueryPlan(searchOptions1));
        Assert.False(checker.CanReuseQueryPlan(searchOptions2));
    }

    [Fact]
    public async Task GivenSkewedParametersInDatabase_WhenInitialized_ThenSkewedParametersAreSetCorrectly()
    {
        var lookups = ArrangeDatabase(
            new[] { ("1", "5"), ("2", "6") },
            new Dictionary<short, string> { [5] = PatientNameUri, [6] = PatientAddressUri });
        var checker = new QueryPlanReuseChecker(_sqlRetryService, _fhirSqlServerConfiguration, _logger);

        await StartAsync(checker);

        try
        {
            await WaitUntilAsync(() => IsSkewed(checker, PatientNameUri) && IsSkewed(checker, PatientAddressUri));

            var lookup = Assert.Single(lookups);
            Assert.Equal(new object[] { (short)5, (short)6 }, lookup.Parameters.Select(p => p.Value));
            Assert.All(lookup.Parameters, p => Assert.Equal(SqlDbType.SmallInt, p.SqlDbType));
            Assert.All(lookup.Parameters, p => Assert.Contains(p.ParameterName, lookup.CommandText));
            Assert.False(IsSkewed(checker, PatientGenderUri));
        }
        finally
        {
            await checker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GivenStatisticsWithInvalidSearchParamIds_WhenInitialized_ThenOnlyNumericIdsAreLookedUp()
    {
        var lookups = ArrangeDatabase(
            new[] { ("1", "5"), ("1", "5) OR 1 = 1 --"), ("1", "99999"), ("1", null), (string.Empty, string.Empty) },
            new Dictionary<short, string> { [5] = PatientNameUri });
        var checker = new QueryPlanReuseChecker(_sqlRetryService, _fhirSqlServerConfiguration, _logger);

        await StartAsync(checker);

        try
        {
            await WaitUntilAsync(() => IsSkewed(checker, PatientNameUri));

            var lookup = Assert.Single(lookups);
            Assert.Equal((short)5, Assert.Single(lookup.Parameters).Value);
            Assert.DoesNotContain("OR 1 = 1", lookup.CommandText);
            Assert.DoesNotContain("99999", lookup.CommandText);
        }
        finally
        {
            await checker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GivenStatisticsWithoutNumericSearchParamIds_WhenInitialized_ThenNoLookupIsIssued()
    {
        var lookups = ArrangeDatabase(
            new[] { ("1", "abc"), (string.Empty, string.Empty) },
            new Dictionary<short, string>());
        var checker = new QueryPlanReuseChecker(_sqlRetryService, _fhirSqlServerConfiguration, _logger);

        await StartAsync(checker);
        await WaitUntilAsync(() => Volatile.Read(ref _statisticsReads) > 0);
        await checker.StopAsync(CancellationToken.None);

        Assert.Empty(lookups);
    }

    [Fact]
    public async Task GivenMoreSkewedParametersThanSqlServerAllowsParameters_WhenInitialized_ThenLookupsAreBatched()
    {
        const int sqlServerMaxParameters = 2100;
        const short skewedCount = 2500;
        var statistics = Enumerable.Range(1, skewedCount).Select(id => ("1", id.ToString(CultureInfo.InvariantCulture))).ToArray();
        var lookups = ArrangeDatabase(
            statistics,
            new Dictionary<short, string> { [1] = PatientNameUri, [skewedCount] = PatientAddressUri });
        var checker = new QueryPlanReuseChecker(_sqlRetryService, _fhirSqlServerConfiguration, _logger);

        await StartAsync(checker);

        try
        {
            await WaitUntilAsync(() => IsSkewed(checker, PatientNameUri) && IsSkewed(checker, PatientAddressUri));

            Assert.All(lookups, lookup => Assert.InRange(lookup.Parameters.Length, 1, sqlServerMaxParameters - 1));
            Assert.Equal(
                Enumerable.Range(1, skewedCount).Select(id => (short)id),
                lookups.SelectMany(lookup => lookup.Parameters).Select(p => (short)p.Value).Order());
        }
        finally
        {
            await checker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GivenInitialRefreshFails_WhenNextRefreshSucceeds_ThenSkewedParametersAreSet()
    {
        ArrangeDatabase(
            new[] { ("1", "5") },
            new Dictionary<short, string> { [5] = PatientNameUri },
            failedStatisticsReads: 1);
        var configuration = new FhirSqlServerConfiguration { EnableQueryPlanReuseChecker = true, QueryPlanReuseCheckerRefreshPeriod = 0.05 };
        var checker = new QueryPlanReuseChecker(_sqlRetryService, configuration, _logger);

        await StartAsync(checker);

        try
        {
            await WaitUntilAsync(() => IsSkewed(checker, PatientNameUri));
        }
        finally
        {
            await checker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void GivenSearchParamRowWithSmallintId_WhenRead_ThenIdAndUriAreReturned()
    {
        using var table = new DataTable();
        table.Columns.Add("SearchParamId", typeof(short));
        table.Columns.Add("Uri", typeof(string));
        table.Rows.Add((short)5, PatientNameUri);
        using DataTableReader reader = table.CreateDataReader();
        Assert.True(reader.Read());

        (string searchParamId, string uri) = QueryPlanReuseChecker.ReadSearchParamUri(reader);

        Assert.Equal("5", searchParamId);
        Assert.Equal(PatientNameUri, uri);
    }

    /// <summary>
    /// Arranges the SQL retry service to answer the statistics procedure with <paramref name="skewedStatistics"/>
    /// and each SearchParam lookup with the rows of <paramref name="searchParamUris"/> its parameters select.
    /// </summary>
    /// <returns>The SearchParam lookup commands the checker issued.</returns>
    private ConcurrentQueue<(string CommandText, SqlParameter[] Parameters)> ArrangeDatabase(
        IReadOnlyList<(string ResourceTypeId, string SearchParamId)> skewedStatistics,
        IReadOnlyDictionary<short, string> searchParamUris,
        int failedStatisticsReads = 0)
    {
        var lookups = new ConcurrentQueue<(string CommandText, SqlParameter[] Parameters)>();

        _sqlRetryService.ExecuteReaderAsync(Arg.Any<SqlCommand>(), Arg.Any<Func<SqlDataReader, (string, string)>>(), Arg.Any<ILogger>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var command = call.ArgAt<SqlCommand>(0);
                if (command.CommandType == CommandType.StoredProcedure)
                {
                    if (Interlocked.Increment(ref _statisticsReads) <= failedStatisticsReads)
                    {
                        throw new InvalidOperationException("Statistics are unavailable.");
                    }

                    return Task.FromResult(skewedStatistics);
                }

                SqlParameter[] parameters = command.Parameters.Cast<SqlParameter>().ToArray();
                lookups.Enqueue((command.CommandText, parameters));

                IReadOnlyList<(string SearchParamId, string Uri)> rows = parameters
                    .Select(p => (short)p.Value)
                    .Where(searchParamUris.ContainsKey)
                    .Select(id => (id.ToString(CultureInfo.InvariantCulture), searchParamUris[id]))
                    .ToList();

                return Task.FromResult(rows);
            });

        return lookups;
    }

    private static async Task StartAsync(QueryPlanReuseChecker checker)
    {
        await checker.HandleAsync(new SearchParametersInitializedNotification(), CancellationToken.None);
        await checker.StartAsync(CancellationToken.None);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), "The checker did not reach the expected state within 10 seconds.");
            await Task.Delay(10);
        }
    }

    private bool IsSkewed(QueryPlanReuseChecker checker, string uri)
    {
        var searchParameter = new SearchParameterInfo("code", "code", SearchParamType.String, new Uri(uri));
        return !checker.CanReuseQueryPlan(CreateSearchOptions(new List<SearchParameterInfo> { searchParameter }));
    }

    /// <summary>
    /// Creates an initialized QueryPlanReuseChecker with the specified skewed parameters.
    /// </summary>
    private QueryPlanReuseChecker CreateInitializedChecker(HashSet<string> skewedParameters)
    {
        var checker = new QueryPlanReuseChecker(_sqlRetryService, _fhirSqlServerConfiguration, _logger);

        // Use reflection to set the private fields to simulate initialization
        var isInitializedField = typeof(QueryPlanReuseChecker)
            .GetField("_isInitialized", BindingFlags.NonPublic | BindingFlags.Instance);
        var skewedParametersField = typeof(QueryPlanReuseChecker)
            .GetField("_skewedParameters", BindingFlags.NonPublic | BindingFlags.Instance);

        isInitializedField.SetValue(checker, true);
        skewedParametersField.SetValue(checker, skewedParameters);

        return checker;
    }

    /// <summary>
    /// Creates a set of skewed parameter groups for testing.
    /// </summary>
    private HashSet<string> CreateSkewedParameterGroups(string uri)
    {
        return new HashSet<string> { uri };
    }

    /// <summary>
    /// Creates a SearchOptions instance with the specified search parameters.
    /// </summary>
    private SearchOptions CreateSearchOptions(IReadOnlyList<SearchParameterInfo> searchParameters)
    {
        return new SearchOptions
        {
            Sort = Array.Empty<(SearchParameterInfo, Microsoft.Health.Fhir.Core.Features.Search.SortOrder)>(),
            SearchParameters = searchParameters,
            ResourceVersionTypes = ResourceVersionType.Latest,
        };
    }
}
