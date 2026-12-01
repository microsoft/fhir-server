// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    public sealed class ShardingMetricsTests : IDisposable
    {
        private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        private readonly TestMeterFactory _meterFactory = new();
        private readonly ShardingMetrics _metrics;

        public ShardingMetricsTests()
        {
            _metrics = new ShardingMetrics(_meterFactory, _time);
        }

        public void Dispose() => _meterFactory.Dispose();

        [Fact]
        public void GivenAnEmptyBacklog_WhenObserved_ThenTheLagIsZero()
        {
            Assert.Equal(0, _meterFactory.Observe("Sharding.Replica.RepairLag"));
            Assert.Equal(0, _meterFactory.Observe("Sharding.Replica.RepairBacklog"));
        }

        [Fact]
        public void GivenAPendingRepair_WhenTimePasses_ThenTheLagIsTheAgeOfTheOldestEntry()
        {
            _metrics.UpdateRepairStats(new ReplicaRepairStats(2, _time.GetUtcNow().UtcDateTime, 1));

            _time.Advance(TimeSpan.FromSeconds(90));

            Assert.Equal(90, _meterFactory.Observe("Sharding.Replica.RepairLag"));
            Assert.Equal(2, _meterFactory.Observe("Sharding.Replica.RepairBacklog"));
        }

        [Fact]
        public void GivenAnEnqueueDateAheadOfTheClock_WhenObserved_ThenTheLagIsNotNegative()
        {
            _metrics.UpdateRepairStats(new ReplicaRepairStats(1, _time.GetUtcNow().UtcDateTime.AddSeconds(5), 1));

            Assert.Equal(0, _metrics.GetRepairLagSeconds());
        }
    }
}
