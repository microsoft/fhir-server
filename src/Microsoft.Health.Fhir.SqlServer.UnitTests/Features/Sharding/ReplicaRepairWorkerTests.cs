// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Sharding)]
    [Collection(Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.ModelInfoProviderSerialCollection.Name)]
    public sealed class ReplicaRepairWorkerTests : IDisposable
    {
        private const short PractitionerTypeId = 42;
        private const short TargetShardId = 2;

        private readonly ShardMapSnapshot _map = ShardMapSnapshot.CreateDefault(new short[] { 0, 1, 2 });
        private readonly List<string> _log = new();
        private readonly Dictionary<short, FakeShardStore> _shards;
        private readonly IShardCatalogStore _catalogStore = Substitute.For<IShardCatalogStore>();
        private readonly IResourceWrapperFactory _wrapperFactory = Substitute.For<IResourceWrapperFactory>();
        private readonly TestMeterFactory _meterFactory = new();
        private readonly ShardingMetrics _metrics;
        private readonly ServiceProvider _services;
        private readonly ReplicaRepairWorker _worker;
        private readonly string _practitionerId;

        public ReplicaRepairWorkerTests()
        {
            ModelInfoProvider.SetProvider(MockModelInfoProviderBuilder.Create(FhirSpecification.R4).AddKnownTypes("Practitioner").Build());

            _shards = _map.ShardIds.ToDictionary(id => id, id => new FakeShardStore(id, _log));
            IShardStoreProvider provider = Substitute.For<IShardStoreProvider>();
            provider.GetShard(Arg.Any<short>()).Returns(call => _shards[call.ArgAt<short>(0)]);

            _services = new ServiceCollection()
                .AddSingleton(provider)
                .AddSingleton(_wrapperFactory)
                .BuildServiceProvider();

            IShardMap shardMap = Substitute.For<IShardMap>();
            shardMap.GetAsync(Arg.Any<CancellationToken>()).Returns(_map);

            ISqlServerFhirModel model = Substitute.For<ISqlServerFhirModel>();
            model.GetResourceTypeName(PractitionerTypeId).Returns(KnownResourceTypes.Practitioner);

            var placement = new ResourcePlacementPolicy(
                new PrimaryPatientResolver(Substitute.For<ICompartmentDefinitionManager>()),
                Options.Create(new ShardingConfiguration()));

            _metrics = new ShardingMetrics(_meterFactory);
            _catalogStore.GetReplicaRepairStatsAsync(Arg.Any<CancellationToken>()).Returns(ReplicaRepairStats.Empty);

            _worker = new ReplicaRepairWorker(
                _services.GetRequiredService<IServiceScopeFactory>(),
                _catalogStore,
                shardMap,
                placement,
                model,
                new ShardReadiness(),
                _metrics,
                Options.Create(new ShardingConfiguration()),
                NullLogger<ReplicaRepairWorker>.Instance);

            // The home of the practitioner is shard 0, so shard 2 holds a replica.
            for (int i = 0; ; i++)
            {
                _practitionerId = $"practitioner-{i}";
                if (_map.GetShardId(ShardPlacementHash.GetResourceBucket(KnownResourceTypes.Practitioner, _practitionerId)) == 0)
                {
                    break;
                }
            }

            _catalogStore.DequeueReplicaRepairsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new[] { new ReplicaRepairEntry(PractitionerTypeId, _practitionerId, TargetShardId, 1, DateTime.UtcNow) });
        }

        public void Dispose()
        {
            _worker.Dispose();
            _services.Dispose();
            _meterFactory.Dispose();
        }

        [Fact]
        public async Task GivenAStaleReplica_WhenRepaired_ThenTheHomeVersionIsCopiedAndTheEntryIsDeleted()
        {
            ResourceWrapper current = Wrapper("3");
            _shards[0].Resources[Key()] = current;
            _shards[TargetShardId].Resources[Key()] = Wrapper("2");

            int repaired = await _worker.RepairOnceAsync(CancellationToken.None);

            Assert.Equal(1, repaired);
            _wrapperFactory.Received(1).Update(current);
            ResourceWrapper merged = Assert.Single(_shards[TargetShardId].Replicas);
            Assert.Same(current, merged);
            await _catalogStore.Received(1).DeleteReplicaRepairAsync(PractitionerTypeId, _practitionerId, TargetShardId, Arg.Any<CancellationToken>());
            Assert.Equal(1, _meterFactory.GetSum("Sharding.Replica.Repairs"));
        }

        [Fact]
        public async Task GivenAResourceDeletedAtHome_WhenRepaired_ThenTheReplicaIsHardDeleted()
        {
            _shards[TargetShardId].Resources[Key()] = Wrapper("2");

            await _worker.RepairOnceAsync(CancellationToken.None);

            Assert.Equal(_practitionerId, Assert.Single(_shards[TargetShardId].HardDeleted).Id);
            Assert.Empty(_shards[TargetShardId].Replicas);
            await _catalogStore.Received(1).DeleteReplicaRepairAsync(PractitionerTypeId, _practitionerId, TargetShardId, Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenAReplicaAlreadyAtTheHomeVersion_WhenRepaired_ThenNothingIsWritten()
        {
            _shards[0].Resources[Key()] = Wrapper("3");
            _shards[TargetShardId].Resources[Key()] = Wrapper("3");

            int repaired = await _worker.RepairOnceAsync(CancellationToken.None);

            Assert.Equal(1, repaired);
            Assert.Empty(_shards[TargetShardId].Replicas);
            _wrapperFactory.DidNotReceive().Update(Arg.Any<ResourceWrapper>());
        }

        [Fact]
        public async Task GivenTheTargetShardFails_WhenRepaired_ThenTheEntryIsKeptForRetry()
        {
            _shards[0].Resources[Key()] = Wrapper("3");
            _shards[TargetShardId].ReplicaException = new InvalidOperationException("shard unavailable");

            int repaired = await _worker.RepairOnceAsync(CancellationToken.None);

            Assert.Equal(0, repaired);
            await _catalogStore.DidNotReceive().DeleteReplicaRepairAsync(Arg.Any<short>(), Arg.Any<string>(), Arg.Any<short>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenABacklog_WhenARepairPassRuns_ThenTheMetricsReportIt()
        {
            var stats = new ReplicaRepairStats(7, DateTime.UtcNow.AddMinutes(-1), 3);
            _catalogStore.DequeueReplicaRepairsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<ReplicaRepairEntry>());
            _catalogStore.GetReplicaRepairStatsAsync(Arg.Any<CancellationToken>()).Returns(stats);

            await _worker.RepairOnceAsync(CancellationToken.None);

            Assert.Same(stats, _metrics.RepairStats);
            Assert.Equal(7, _meterFactory.Observe("Sharding.Replica.RepairBacklog"));
        }

        private ShardResourceKey Key() => new(KnownResourceTypes.Practitioner, _practitionerId);

        private ResourceWrapper Wrapper(string version)
            => new(
                _practitionerId,
                version,
                KnownResourceTypes.Practitioner,
                new RawResource("{}", FhirResourceFormat.Json, isMetaSet: false),
                new ResourceRequest("PUT"),
                DateTimeOffset.UtcNow,
                deleted: false,
                searchIndices: null,
                compartmentIndices: null,
                lastModifiedClaims: null);
    }
}
