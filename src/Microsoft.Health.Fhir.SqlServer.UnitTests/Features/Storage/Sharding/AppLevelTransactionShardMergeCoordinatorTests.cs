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
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class AppLevelTransactionShardMergeCoordinatorTests
    {
        [Fact]
        public async Task GivenEmptyBatches_WhenExecutingAppLevelTxCoordinator_ThenDoesNotAllocateGlobalTransaction()
        {
            // Arrange
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            var coordinator = new AppLevelTransactionShardMergeCoordinator(
                store,
                Options.Create(new SqlServerShardingConfiguration { Enabled = true, TransactionMode = ShardTransactionMode.AppLevelTx }),
                NullLogger<AppLevelTransactionShardMergeCoordinator>.Instance);

            // Act
            IReadOnlyList<int> results = await coordinator.ExecuteAsync<string, int>(
                Array.Empty<ShardBatch<string>>(),
                (_, _, _) => Task.FromResult(1),
                CancellationToken.None);

            // Assert
            Assert.Empty(results);
            await store.DidNotReceive().BeginTransactionAsync(Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
            await store.DidNotReceive().CommitTransactionAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
            await store.DidNotReceive().AbortTransactionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenMultiShardBatches_WhenExecutingAppLevelTxCoordinator_ThenAllocatesGlobalTxWritesShardsInParallelAndCommits()
        {
            // Arrange
            const long allocatedTxId = 42001L;
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            store.BeginTransactionAsync(Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(allocatedTxId));

            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 3,
                TransactionMode = ShardTransactionMode.AppLevelTx,
                GlobalTransactionLeaseSeconds = 120,
            };

            var coordinator = new AppLevelTransactionShardMergeCoordinator(
                store,
                Options.Create(config),
                NullLogger<AppLevelTransactionShardMergeCoordinator>.Instance);

            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
                new ShardBatch<string>(2, new[] { "r2" }),
            };

            int startedCount = 0;
            var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            IReadOnlyList<(int ShardId, long? ExternalTxId, bool Enlisted)> results = await coordinator.ExecuteAsync(
                batches,
                async (batch, context, ct) =>
                {
                    if (Interlocked.Increment(ref startedCount) == batches.Length)
                    {
                        allStarted.TrySetResult();
                    }

                    // Proves all 3 shards run concurrently without 2PC locks.
                    await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    return (context.ShardId, context.ExternalTransactionId, context.EnlistInAmbientTransaction);
                },
                CancellationToken.None);

            // Assert
            Assert.Equal(3, results.Count);
            Assert.Equal(new[] { 0, 1, 2 }, results.Select(r => r.ShardId).ToArray());
            Assert.All(results, r =>
            {
                Assert.Equal(allocatedTxId, r.ExternalTxId);
                Assert.False(r.Enlisted);
            });

            await store.Received(1).BeginTransactionAsync(3, TimeSpan.FromSeconds(120), Arg.Any<CancellationToken>());
            await store.Received(1).CommitTransactionAsync(allocatedTxId, Arg.Any<CancellationToken>());
            await store.DidNotReceive().AbortTransactionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenPartialShardFailure_WhenExecutingAppLevelTxCoordinator_ThenAbortsGlobalTxAndRethrowsOriginalException()
        {
            // Arrange
            const long allocatedTxId = 99007L;
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            store.BeginTransactionAsync(Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(allocatedTxId));

            var coordinator = new AppLevelTransactionShardMergeCoordinator(
                store,
                Options.Create(new SqlServerShardingConfiguration { Enabled = true, TransactionMode = ShardTransactionMode.AppLevelTx }),
                NullLogger<AppLevelTransactionShardMergeCoordinator>.Instance);

            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
            };

            // Act & Assert
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.ExecuteAsync<string, int>(
                    batches,
                    (batch, _, _) => batch.ShardId == 1
                        ? Task.FromException<int>(new InvalidOperationException("Shard 1 write failed"))
                        : Task.FromResult(1),
                    CancellationToken.None));

            Assert.Equal("Shard 1 write failed", ex.Message);
            await store.Received(1).BeginTransactionAsync(2, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
            await store.DidNotReceive().CommitTransactionAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
            await store.Received(1).AbortTransactionAsync(
                allocatedTxId,
                Arg.Is<string>(reason => reason.Contains("Shard 1 write failed", StringComparison.Ordinal)),
                CancellationToken.None);
        }

        [Fact]
        public async Task GivenPartialShardFailureAndAbortFailure_WhenExecutingAppLevelTxCoordinator_ThenOriginalShardExceptionIsNotMasked()
        {
            // Arrange
            const long allocatedTxId = 55005L;
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            store.BeginTransactionAsync(Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(allocatedTxId));
            store.AbortTransactionAsync(allocatedTxId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new TimeoutException("Control DB temporarily unreachable")));

            var coordinator = new AppLevelTransactionShardMergeCoordinator(
                store,
                Options.Create(new SqlServerShardingConfiguration { Enabled = true, TransactionMode = ShardTransactionMode.AppLevelTx }),
                NullLogger<AppLevelTransactionShardMergeCoordinator>.Instance);

            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
            };

            // Act & Assert
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.ExecuteAsync<string, int>(
                    batches,
                    (_, _, _) => Task.FromException<int>(new InvalidOperationException("Primary shard failure")),
                    CancellationToken.None));

            Assert.Equal("Primary shard failure", ex.Message);
            await store.Received(1).AbortTransactionAsync(allocatedTxId, Arg.Any<string>(), CancellationToken.None);
        }

        [Fact]
        public async Task GivenConfiguredCacheTtl_WhenFetchingVisibilityRepeatedly_ThenCachesUntilTtlExpires()
        {
            // Arrange
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            store.GetVisibilityAsync(Arg.Any<CancellationToken>())
                .Returns(
                    Task.FromResult(new GlobalTransactionVisibilitySnapshot(100L, new[] { 42L })),
                    Task.FromResult(new GlobalTransactionVisibilitySnapshot(250L, Array.Empty<long>())));

            var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            using var provider = new CachedGlobalTransactionVisibilityProvider(
                store,
                Options.Create(new SqlServerShardingConfiguration { VisibilityBoundaryCacheTtlMs = 500 }),
                fakeTime);

            // Act
            GlobalTransactionVisibilitySnapshot first = await provider.GetVisibilityAsync(CancellationToken.None);
            fakeTime.Advance(TimeSpan.FromMilliseconds(250));
            GlobalTransactionVisibilitySnapshot secondCached = await provider.GetVisibilityAsync(CancellationToken.None);
            fakeTime.Advance(TimeSpan.FromMilliseconds(300));
            GlobalTransactionVisibilitySnapshot thirdRefreshed = await provider.GetVisibilityAsync(CancellationToken.None);

            // Assert
            Assert.Equal(100L, first.BoundaryTransactionId);
            Assert.Equal(new[] { 42L }, first.AbortedTransactionIds);
            Assert.Same(first, secondCached);
            Assert.Equal(250L, thirdRefreshed.BoundaryTransactionId);
            Assert.Empty(thirdRefreshed.AbortedTransactionIds);
            await store.Received(2).GetVisibilityAsync(Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenStaticVisibilityBoundary_WhenFetchingVisibility_ThenBypassesControlDbStore()
        {
            // Arrange
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            using var provider = new CachedGlobalTransactionVisibilityProvider(
                store,
                Options.Create(new SqlServerShardingConfiguration { StaticVisibilityBoundary = 987654321L }));

            // Act
            GlobalTransactionVisibilitySnapshot snapshot = await provider.GetVisibilityAsync(CancellationToken.None);

            // Assert
            Assert.Equal(987654321L, snapshot.BoundaryTransactionId);
            Assert.Empty(snapshot.AbortedTransactionIds);
            await store.DidNotReceive().GetVisibilityAsync(Arg.Any<CancellationToken>());
        }

        private sealed class ManualTimeProvider : TimeProvider
        {
            private DateTimeOffset _utcNow;

            public ManualTimeProvider(DateTimeOffset startUtc)
            {
                _utcNow = startUtc;
            }

            public void Advance(TimeSpan delta) => _utcNow += delta;

            public override DateTimeOffset GetUtcNow() => _utcNow;
        }
    }
}
