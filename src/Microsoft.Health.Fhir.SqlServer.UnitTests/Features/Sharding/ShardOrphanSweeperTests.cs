// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    public class ShardOrphanSweeperTests
    {
        private const string Observation = "Observation";

        private readonly ShardMapSnapshot _map = ShardMapSnapshot.CreateDefault(new short[] { 0, 1, 2 });
        private readonly List<string> _log = new();
        private readonly Dictionary<short, FakeShardStore> _shards;
        private readonly IShardMap _shardMap = Substitute.For<IShardMap>();

        public ShardOrphanSweeperTests()
        {
            _shards = _map.ShardIds.ToDictionary(id => id, id => new FakeShardStore(id, _log));
            _shardMap.GetAsync(Arg.Any<CancellationToken>()).Returns(_map);
        }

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

            (int locators, int pointers) = await Sweeper(0).SweepAsync(CancellationToken.None);

            Assert.Equal(1, locators);
            Assert.Equal(0, pointers);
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

            (int locators, int pointers) = await Sweeper(0).SweepAsync(CancellationToken.None);

            Assert.Equal(0, locators);
            Assert.Equal(2, pointers);
            Assert.Equal(new[] { valid, young }.ToHashSet(), _shards[0].Pointers);
            Assert.Contains("getPatientReferences:1", _log);
            Assert.Contains("getPatientReferences:2", _log);
        }

        [Fact]
        public async Task GivenMoreOrphansThanABatch_WhenSwept_ThenEveryBatchIsChecked()
        {
            for (int i = 0; i < 5; i++)
            {
                _shards[0].Locators[new ShardResourceKey(Observation, $"l{i}")] = BucketOn(1);
                _shards[0].Pointers.Add(new CompartmentPointerEntry($"p{i}", Observation, $"o{i}", BucketOn(2)));
            }

            (int locators, int pointers) = await Sweeper(0, batchSize: 2).SweepAsync(CancellationToken.None);

            Assert.Equal(5, locators);
            Assert.Equal(5, pointers);
            Assert.Empty(_shards[0].Locators);
            Assert.Empty(_shards[0].Pointers);
            Assert.Equal(3, _log.Count(e => e == "getAgedLocators:0"));
            Assert.Equal(3, _log.Count(e => e == "getAgedPointers:0"));
        }

        private ShardOrphanSweeper Sweeper(short shardId, int batchSize = 1000)
            => new(_shards[shardId], id => _shards[id], _shardMap, 3600, batchSize, NullLogger.Instance);

        private short BucketOn(short shardId)
            => (short)Enumerable.Range(0, ShardPlacementHash.DefaultBucketCount).First(b => _map.GetShardId((short)b) == shardId);
    }
}
