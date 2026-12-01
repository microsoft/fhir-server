// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    public sealed class ShardOrphanSweeperTests : IDisposable
    {
        private const string Observation = "Observation";

        private readonly ShardMapSnapshot _map = ShardMapSnapshot.CreateDefault(new short[] { 0, 1, 2 });
        private readonly List<string> _log = new();
        private readonly Dictionary<short, FakeShardStore> _shards;
        private readonly IShardMap _shardMap = Substitute.For<IShardMap>();
        private readonly TestMeterFactory _meterFactory = new();
        private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        private readonly ShardingMetrics _metrics;

        public ShardOrphanSweeperTests()
        {
            _shards = _map.ShardIds.ToDictionary(id => id, id => new FakeShardStore(id, _log));
            _shardMap.GetAsync(Arg.Any<CancellationToken>()).Returns(_map);
            _metrics = new ShardingMetrics(_meterFactory, _time);
        }

        public void Dispose() => _meterFactory.Dispose();

        [Fact]
        public async Task GivenAgedLocators_WhenSwept_ThenOnlyThoseWithoutAResourceOnTheirHomeShardAreDeleted()
        {
            var orphan = new ShardResourceKey(Observation, "orphan");
            var valid = new ShardResourceKey(Observation, "valid");
            var young = new ShardResourceKey(Observation, "young");
            _shards[0].Locators[orphan] = BucketOn(1);
            _shards[0].Locators[valid] = BucketOn(2);
            _shards[0].Locators[young] = BucketOn(1);
            _shards[0].YoungLocators.Add(young);
            _shards[2].Resources[valid] = null;

            OrphanSweepResult result = await Sweeper(0).SweepAsync(CancellationToken.None);

            Assert.Equal(new OrphanSweepResult(3, 1, 0, 0), result);
            Assert.Equal(new[] { valid, young }.ToHashSet(), _shards[0].Locators.Keys.ToHashSet());
            Assert.Contains("getExisting:1", _log);
            Assert.Contains("getExisting:2", _log);
        }

        [Fact]
        public async Task GivenAgedPointers_WhenSwept_ThenOnlyThoseWhoseResourceNoLongerReferencesThePatientAreDeleted()
        {
            var stale = new CompartmentPointerEntry("p1", Observation, "o1", BucketOn(1));
            var valid = new CompartmentPointerEntry("p1", Observation, "o2", BucketOn(2));
            var missing = new CompartmentPointerEntry("p2", Observation, "o3", BucketOn(2));
            var young = new CompartmentPointerEntry("p3", Observation, "o4", BucketOn(1));
            _shards[0].Pointers.UnionWith(new[] { stale, valid, missing, young });
            _shards[0].YoungPointers.Add((young.PatientId, young.ResourceType, young.ResourceId));
            _shards[1].PatientReferences.Add(new PatientReferenceEntry(new ShardResourceKey(Observation, "o1"), "p9"));
            _shards[2].PatientReferences.Add(new PatientReferenceEntry(new ShardResourceKey(Observation, "o2"), "p1"));

            OrphanSweepResult result = await Sweeper(0).SweepAsync(CancellationToken.None);

            Assert.Equal(new OrphanSweepResult(0, 0, 4, 2), result);
            Assert.Equal(new[] { valid, young }.ToHashSet(), _shards[0].Pointers);
            Assert.Contains("getPatientReferences:1", _log);
            Assert.Contains("getPatientReferences:2", _log);
        }

        [Fact]
        public async Task GivenAnAgedPointerLeftByARolledBackSubjectChange_WhenSwept_ThenItIsDeletedAndTheOriginalPatientsPointerIsKept()
        {
            // A rolled-back update that moved o1's subject from p1 to p2 left p2's pointer; the committed version still references p1.
            var spare = new CompartmentPointerEntry("p2", Observation, "o1", BucketOn(1));
            var current = new CompartmentPointerEntry("p1", Observation, "o1", BucketOn(1));
            _shards[0].Pointers.UnionWith(new[] { spare, current });
            _shards[1].PatientReferences.Add(new PatientReferenceEntry(new ShardResourceKey(Observation, "o1"), "p1"));

            OrphanSweepResult result = await Sweeper(0).SweepAsync(CancellationToken.None);

            Assert.Equal(new OrphanSweepResult(0, 0, 2, 1), result);
            Assert.Equal(current, Assert.Single(_shards[0].Pointers));
        }

        [Fact]
        public async Task GivenMoreOrphansThanABatch_WhenSwept_ThenEveryBatchIsChecked()
        {
            for (int i = 0; i < 5; i++)
            {
                _shards[0].Locators[new ShardResourceKey(Observation, $"l{i}")] = BucketOn(1);
                _shards[0].Pointers.Add(new CompartmentPointerEntry($"p{i}", Observation, $"o{i}", BucketOn(2)));
            }

            OrphanSweepResult result = await Sweeper(0, batchSize: 2).SweepAsync(CancellationToken.None);

            Assert.Equal(new OrphanSweepResult(5, 5, 5, 5), result);
            Assert.Empty(_shards[0].Locators);
            Assert.Empty(_shards[0].Pointers);
            Assert.Equal(3, _log.Count(e => e == "scanLocators:0"));
            Assert.Equal(3, _log.Count(e => e == "scanPointers:0"));
        }

        [Fact]
        public async Task GivenMoreRowsThanTheScanLimit_WhenSweptRepeatedly_ThenEachCycleResumesFromThePersistedCursorAndWrapsAtTheEnd()
        {
            for (int i = 0; i < 5; i++)
            {
                var key = new ShardResourceKey(Observation, $"l{i}");
                _shards[0].Locators[key] = BucketOn(1);
                _shards[1].Resources[key] = null;
            }

            OrphanSweepResult first = await Sweeper(0, batchSize: 2, scanLimit: 3).SweepAsync(CancellationToken.None);
            string cursorAfterFirst = _shards[0].ParameterTexts[ShardOrphanSweeper.LocatorCursorId];
            _time.Advance(TimeSpan.FromMinutes(5));

            // A new sweeper, as after a restart or a lease moving to another instance, resumes from the persisted cursor.
            OrphanSweepResult second = await Sweeper(0, batchSize: 2, scanLimit: 3).SweepAsync(CancellationToken.None);
            OrphanSweepResult third = await Sweeper(0, batchSize: 2, scanLimit: 3).SweepAsync(CancellationToken.None);

            Assert.Equal(3, first.LocatorsScanned);
            Assert.Contains("\"l2\"", cursorAfterFirst, StringComparison.Ordinal);
            Assert.Equal(2, second.LocatorsScanned);
            Assert.Equal(3, third.LocatorsScanned);
            Assert.Equal(0, first.LocatorsDeleted + second.LocatorsDeleted + third.LocatorsDeleted);
            Assert.Equal(5, _shards[0].Locators.Count);
            Assert.Equal(8, _meterFactory.GetSum("Sharding.OrphanCleanup.RowsScanned"));
            Assert.Equal(0, _meterFactory.GetSum("Sharding.OrphanCleanup.RowsDeleted"));

            // The locator pass that started at the first cycle ended at the second, 300 s later. The empty pointer table
            // completes a pass every cycle: 0 s, then 300 s, then 0 s.
            Assert.Equal(600, _meterFactory.GetSum("Sharding.OrphanCleanup.PassDuration"));
        }

        [Fact]
        public async Task GivenAnUnreadableCursor_WhenSwept_ThenThePassRestartsFromTheFirstRow()
        {
            _shards[0].Locators[new ShardResourceKey(Observation, "orphan")] = BucketOn(1);
            _shards[0].ParameterTexts[ShardOrphanSweeper.LocatorCursorId] = "not json";

            OrphanSweepResult result = await Sweeper(0).SweepAsync(CancellationToken.None);

            Assert.Equal(new OrphanSweepResult(1, 1, 0, 0), result);
            Assert.Empty(_shards[0].Locators);
        }

        private ShardOrphanSweeper Sweeper(short shardId, int batchSize = 1000, int scanLimit = 100_000)
            => new(_shards[shardId], id => _shards[id], _shardMap, 3600, batchSize, scanLimit, _metrics, NullLogger.Instance, _time);

        private short BucketOn(short shardId)
            => (short)Enumerable.Range(0, ShardPlacementHash.DefaultBucketCount).First(b => _map.GetShardId((short)b) == shardId);
    }
}
