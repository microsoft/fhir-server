// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
    public sealed class CatalogShardMapTests : IDisposable
    {
        private const int BucketCount = 64;

        private readonly IShardCatalogStore _store = Substitute.For<IShardCatalogStore>();
        private readonly FakeTimeProvider _time = new();
        private readonly CatalogShardMap _map;

        public CatalogShardMapTests()
        {
            var configuration = new ShardingConfiguration { Enabled = true, BucketCount = BucketCount, ShardMapRefreshIntervalSeconds = 60 };
            configuration.Shards.Add(new ShardConfiguration { Id = 0, ConnectionString = "a" });
            configuration.Shards.Add(new ShardConfiguration { Id = 1, ConnectionString = "b" });
            _map = new CatalogShardMap(_store, Options.Create(configuration), _time, NullLogger<CatalogShardMap>.Instance);
        }

        public void Dispose() => _map.Dispose();

        [Fact]
        public void GivenAMapThatIsNotLoaded_WhenReadingCurrent_ThenItThrows()
        {
            Assert.Throws<InvalidOperationException>(() => _map.Current);
        }

        [Fact]
        public async Task GivenACatalogWithoutAMap_WhenInitializing_ThenTheDefaultMapIsCreatedAndLoaded()
        {
            ShardMapSnapshot created = Default(1);
            _store.ReadShardMapAsync(Arg.Any<CancellationToken>()).Returns((ShardMapSnapshot)null, created);

            ShardMapSnapshot map = await _map.InitializeAsync(CancellationToken.None);

            await _store.Received(1).InitializeShardMapAsync(BucketCount, 2, Arg.Any<CancellationToken>());
            Assert.Same(created, map);
            Assert.Same(created, _map.Current);
        }

        [Fact]
        public async Task GivenACatalogWithAMap_WhenInitializing_ThenTheMapIsNotRecreated()
        {
            _store.ReadShardMapAsync(Arg.Any<CancellationToken>()).Returns(Default(3));

            await _map.InitializeAsync(CancellationToken.None);

            await _store.DidNotReceiveWithAnyArgs().InitializeShardMapAsync(default, default, default);
            Assert.Equal(3, _map.Current.MapVersion);
        }

        [Fact]
        public async Task GivenAMapWithADifferentBucketCount_WhenInitializing_ThenItThrows()
        {
            _store.ReadShardMapAsync(Arg.Any<CancellationToken>()).Returns(ShardMapSnapshot.CreateDefault(new short[] { 0, 1 }, BucketCount * 2));

            await Assert.ThrowsAsync<InvalidOperationException>(() => _map.InitializeAsync(CancellationToken.None));
        }

        [Fact]
        public async Task GivenAMapThatUsesAnUnconfiguredShard_WhenInitializing_ThenItThrows()
        {
            _store.ReadShardMapAsync(Arg.Any<CancellationToken>()).Returns(ShardMapSnapshot.CreateDefault(new short[] { 0, 1, 2 }, BucketCount));

            await Assert.ThrowsAsync<InvalidOperationException>(() => _map.InitializeAsync(CancellationToken.None));
        }

        [Fact]
        public async Task GivenAFreshMap_WhenGetting_ThenTheCatalogIsNotRead()
        {
            _store.ReadShardMapAsync(Arg.Any<CancellationToken>()).Returns(Default(1));
            await _map.InitializeAsync(CancellationToken.None);
            _store.ClearReceivedCalls();

            _time.Advance(TimeSpan.FromSeconds(59));
            ShardMapSnapshot map = await _map.GetAsync(CancellationToken.None);

            Assert.Equal(1, map.MapVersion);
            await _store.DidNotReceiveWithAnyArgs().ReadShardMapAsync(default);
        }

        [Fact]
        public async Task GivenAStaleMap_WhenGetting_ThenTheNewerVersionIsLoaded()
        {
            _store.ReadShardMapAsync(Arg.Any<CancellationToken>()).Returns(Default(1), Default(2));
            await _map.InitializeAsync(CancellationToken.None);

            _time.Advance(TimeSpan.FromSeconds(61));
            ShardMapSnapshot map = await _map.GetAsync(CancellationToken.None);

            Assert.Equal(2, map.MapVersion);
            Assert.Equal(2, _map.Current.MapVersion);
        }

        [Fact]
        public async Task GivenAStaleMap_WhenTheRefreshFails_ThenTheCachedMapIsReturned()
        {
            _store.ReadShardMapAsync(Arg.Any<CancellationToken>()).Returns(Default(4));
            await _map.InitializeAsync(CancellationToken.None);
            _store.ReadShardMapAsync(Arg.Any<CancellationToken>()).Returns<ShardMapSnapshot>(_ => throw new InvalidOperationException("catalog down"));

            _time.Advance(TimeSpan.FromSeconds(61));
            ShardMapSnapshot map = await _map.GetAsync(CancellationToken.None);

            Assert.Equal(4, map.MapVersion);
        }

        [Fact]
        public async Task GivenAnOlderVersionInTheCatalog_WhenRefreshing_ThenTheNewerCachedVersionIsKept()
        {
            _store.ReadShardMapAsync(Arg.Any<CancellationToken>()).Returns(Default(5), Default(4));
            await _map.InitializeAsync(CancellationToken.None);

            await _map.RefreshAsync(CancellationToken.None);

            Assert.Equal(5, _map.Current.MapVersion);
        }

        private static ShardMapSnapshot Default(int version) => ShardMapSnapshot.CreateDefault(new short[] { 0, 1 }, BucketCount, version);
    }
}
