// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search
{
    // With the check on, the load runs two SQL queries, so that path is tested against real partition databases in
    // SqlServerPartitionCacheTests (Tests.Integration), including the skew threshold and statistic-name edge cases.
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Caching)]
    public class SkewedSearchParameterCacheTests
    {
        private readonly ISqlConnectionBuilder _connectionBuilder = Substitute.For<ISqlConnectionBuilder>();

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GivenTheCheckIsOff_WhenLoaded_ThenNothingIsSkewedAndTheDatabaseIsNotQueried(bool async)
        {
            // Arrange
            var cache = CreateCache(enabled: false);

            // Act
            SkewedSearchParameters skewed = async ? await cache.GetAsync(partition: null) : cache.Get(partition: null);

            // Assert
            Assert.Same(SkewedSearchParameters.None, skewed);
            Assert.Empty(_connectionBuilder.ReceivedCalls());
        }

        private SkewedSearchParameterCache CreateCache(bool enabled) =>
            new(
                _connectionBuilder,
                new FhirSqlServerConfiguration { EnableQueryPlanReuseChecker = enabled },
                Options.Create(new SqlServerDataStoreConfiguration()),
                NullLogger<SkewedSearchParameterCache>.Instance);
    }
}
