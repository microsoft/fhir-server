// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class SqlStoreClientTests
    {
        [Theory]
        [InlineData(10, 4)]
        [InlineData(60, 21)]
        [InlineData(90, 31)]
        [InlineData(1, 1)]
        public void GivenAHeartbeatPeriod_WhenGettingTheHeartbeatCommandTimeout_ThenItIsAThirdOfTheWholePeriodPlusOne(int periodSeconds, int expectedTimeout)
        {
            Assert.Equal(expectedTimeout, SqlStoreClient.GetHeartbeatCommandTimeout(TimeSpan.FromSeconds(periodSeconds)));
        }

        [Fact]
        public void GivenAHeartbeatPeriodOfMinutes_WhenGettingTheHeartbeatCommandTimeout_ThenTheMinutesAreIncluded()
        {
            Assert.Equal(41, SqlStoreClient.GetHeartbeatCommandTimeout(TimeSpan.FromMinutes(2)));
        }
    }
}
