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
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Caching)]
    public class SkewedSearchParameterCacheTests
    {
        private readonly ISqlConnectionBuilder _connectionBuilder = Substitute.For<ISqlConnectionBuilder>();

        [Theory]
        [InlineData("ST_Code_WHERE_ResourceTypeId_28_SearchParamId_202", 31d, (short)202)]
        [InlineData("ST_Code_WHERE_ResourceTypeId_28_SearchParamId_202", 30d, null)] // must exceed the threshold
        [InlineData("ST_Code_WHERE_ResourceTypeId_28_SearchParamId_202", null, null)] // no skew computed
        [InlineData("ST_ReferenceResourceId_WHERE_ResourceTypeId_40_SearchParamId_1219_ReferenceResourceTypeId_2", 100d, null)] // reference-type filtered statistic
        [InlineData("_WA_Sys_00000002_12345678", 100d, null)] // not a search parameter statistic
        public void GivenAStatistic_WhenFindingSkewedSearchParameters_ThenOnlyAMatchingNameAboveTheThresholdCounts(string statName, double? skew, short? expectedSearchParamId)
        {
            var ids = SkewedSearchParameterCache.GetSkewedSearchParamIds([(statName, skew)], skewThreshold: 30);

            Assert.Equal(expectedSearchParamId.HasValue ? [expectedSearchParamId.Value] : Array.Empty<short>(), ids);
        }

        [Fact]
        public void GivenASearchParameterSkewedForSeveralResourceTypes_WhenFindingSkewedSearchParameters_ThenItIsReturnedOnce()
        {
            var ids = SkewedSearchParameterCache.GetSkewedSearchParamIds(
                [("ST_Code_WHERE_ResourceTypeId_28_SearchParamId_202", 50), ("ST_Code_WHERE_ResourceTypeId_40_SearchParamId_202", 60)],
                skewThreshold: 30);

            Assert.Equal([(short)202], ids);
        }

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
