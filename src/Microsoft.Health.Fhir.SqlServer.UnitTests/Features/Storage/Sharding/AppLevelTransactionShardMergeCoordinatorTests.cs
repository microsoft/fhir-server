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
            IShardTransactionFinalizer finalizer = Substitute.For<IShardTransactionFinalizer>();
            IAppLevelTxPatchVerifier patchVerifier = Substitute.For<IAppLevelTxPatchVerifier>();
            IShardSqlClientFactory shardClientFactory = Substitute.For<IShardSqlClientFactory>();

            var coordinator = new AppLevelTransactionShardMergeCoordinator(
                store,
                finalizer,
                patchVerifier,
                shardClientFactory,
                Options.Create(new SqlServerShardingConfiguration { Enabled = true, TransactionMode = ShardTransactionMode.AppLevelTx }),
                NullLogger<AppLevelTransactionShardMergeCoordinator>.Instance);

            // Act
            IReadOnlyList<int> results = await coordinator.ExecuteAsync<string, int>(
                Array.Empty<ShardBatch<string>>(),
                (_, _, _) => Task.FromResult(1),
                CancellationToken.None);

            // Assert
            Assert.Empty(results);
            await patchVerifier.DidNotReceive().EnsureControlDbPatchedAsync(Arg.Any<CancellationToken>());
            await store.DidNotReceive().BeginTransactionAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<int>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
            await store.DidNotReceive().CommitTransactionAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
            await store.DidNotReceive().AbortTransactionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenMultiShardBatches_WhenExecutingAppLevelTxCoordinator_ThenAllocatesGlobalTxPassesDisjointOffsetsCommitsAndFinalizes()
        {
            // Arrange
            const long allocatedTxId = 5100000000000000000L;
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            IShardTransactionFinalizer finalizer = Substitute.For<IShardTransactionFinalizer>();
            IAppLevelTxPatchVerifier patchVerifier = Substitute.For<IAppLevelTxPatchVerifier>();
            IShardSqlClientFactory shardClientFactory = Substitute.For<IShardSqlClientFactory>();

            store.BeginTransactionAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<int>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new GlobalTransactionAllocation(allocatedTxId, 1)));
            store.CommitTransactionAsync(allocatedTxId, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(true));

            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 3,
                TransactionMode = ShardTransactionMode.AppLevelTx,
                GlobalTransactionLeaseSeconds = 120,
            };

            var coordinator = new AppLevelTransactionShardMergeCoordinator(
                store,
                finalizer,
                patchVerifier,
                shardClientFactory,
                Options.Create(config),
                NullLogger<AppLevelTransactionShardMergeCoordinator>.Instance);

            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0a", "r0b" }),
                new ShardBatch<string>(1, new[] { "r1a", "r1b", "r1c" }),
                new ShardBatch<string>(2, new[] { "r2a" }),
            };

            int startedCount = 0;
            var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            IReadOnlyList<(int ShardId, long? ExternalTxId, int SurrogateOffset, bool Enlisted)> results = await coordinator.ExecuteAsync(
                batches,
                async (batch, context, ct) =>
                {
                    if (Interlocked.Increment(ref startedCount) == batches.Length)
                    {
                        allStarted.TrySetResult();
                    }

                    // Proves all 3 shards run concurrently without 2PC locks.
                    await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    return (context.ShardId, context.ExternalTransactionId, context.SurrogateIdOffset, context.EnlistInAmbientTransaction);
                },
                CancellationToken.None);

            // Assert
            Assert.Equal(3, results.Count);
            Assert.Equal(new[] { 0, 1, 2 }, results.Select(r => r.ShardId).ToArray());
            Assert.Equal(new[] { 0, 2, 5 }, results.Select(r => r.SurrogateOffset).ToArray());
            Assert.All(results, r =>
            {
                Assert.Equal(allocatedTxId, r.ExternalTxId);
                Assert.False(r.Enlisted);
            });

            await patchVerifier.Received(1).EnsureControlDbPatchedAsync(Arg.Any<CancellationToken>());
            await patchVerifier.Received(1).EnsureShardPatchedAsync(0, Arg.Any<CancellationToken>());
            await patchVerifier.Received(1).EnsureShardPatchedAsync(1, Arg.Any<CancellationToken>());
            await patchVerifier.Received(1).EnsureShardPatchedAsync(2, Arg.Any<CancellationToken>());
            await store.Received(1).BeginTransactionAsync(
                6,
                Arg.Is<IReadOnlyList<int>>(s => s.SequenceEqual(new[] { 0, 1, 2 })),
                TimeSpan.FromSeconds(120),
                Arg.Any<CancellationToken>());
            await store.Received(1).CommitTransactionAsync(allocatedTxId, Arg.Any<CancellationToken>());
            await finalizer.Received(1).FinalizeShardTransactionAsync(0, allocatedTxId, committed: true, CancellationToken.None);
            await finalizer.Received(1).FinalizeShardTransactionAsync(1, allocatedTxId, committed: true, CancellationToken.None);
            await finalizer.Received(1).FinalizeShardTransactionAsync(2, allocatedTxId, committed: true, CancellationToken.None);
            await store.Received(1).MarkTransactionFinalizedAsync(allocatedTxId, CancellationToken.None);
            await store.DidNotReceive().AbortTransactionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenOlderInFlightTransaction_WhenCommitReturnsCannotFinalizeImmediately_ThenDefersShardFinalizationToSweeper()
        {
            // Arrange
            const long allocatedTxId = 5100000000000000100L;
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            IShardTransactionFinalizer finalizer = Substitute.For<IShardTransactionFinalizer>();
            IAppLevelTxPatchVerifier patchVerifier = Substitute.For<IAppLevelTxPatchVerifier>();
            IShardSqlClientFactory shardClientFactory = Substitute.For<IShardSqlClientFactory>();

            store.BeginTransactionAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<int>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new GlobalTransactionAllocation(allocatedTxId, 1)));
            store.CommitTransactionAsync(allocatedTxId, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(false));

            var coordinator = new AppLevelTransactionShardMergeCoordinator(
                store,
                finalizer,
                patchVerifier,
                shardClientFactory,
                Options.Create(new SqlServerShardingConfiguration { Enabled = true, TransactionMode = ShardTransactionMode.AppLevelTx }),
                NullLogger<AppLevelTransactionShardMergeCoordinator>.Instance);

            var batches = new[] { new ShardBatch<string>(0, new[] { "r0" }) };

            // Act
            await coordinator.ExecuteAsync(batches, (_, _, _) => Task.FromResult(1), CancellationToken.None);

            // Assert — old rows must remain intact until boundary advances past allocatedTxId.
            await store.Received(1).CommitTransactionAsync(allocatedTxId, Arg.Any<CancellationToken>());
            await finalizer.DidNotReceive().FinalizeShardTransactionAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
            await store.DidNotReceive().MarkTransactionFinalizedAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenPartialShardFailure_WhenExecutingAppLevelTxCoordinator_ThenAbortsCompensatesEveryShardAndRethrowsOriginalException()
        {
            // Arrange
            const long allocatedTxId = 99007L;
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            IShardTransactionFinalizer finalizer = Substitute.For<IShardTransactionFinalizer>();
            IAppLevelTxPatchVerifier patchVerifier = Substitute.For<IAppLevelTxPatchVerifier>();
            IShardSqlClientFactory shardClientFactory = Substitute.For<IShardSqlClientFactory>();

            store.BeginTransactionAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<int>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new GlobalTransactionAllocation(allocatedTxId, 1)));

            var coordinator = new AppLevelTransactionShardMergeCoordinator(
                store,
                finalizer,
                patchVerifier,
                shardClientFactory,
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
            await store.DidNotReceive().CommitTransactionAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
            await store.Received(1).AbortTransactionAsync(
                allocatedTxId,
                Arg.Is<string>(reason => reason.Contains("Shard 1 write failed", StringComparison.Ordinal)),
                CancellationToken.None);
            await finalizer.Received(1).FinalizeShardTransactionAsync(0, allocatedTxId, committed: false, CancellationToken.None);
            await finalizer.Received(1).FinalizeShardTransactionAsync(1, allocatedTxId, committed: false, CancellationToken.None);
            await store.Received(1).MarkTransactionFinalizedAsync(allocatedTxId, CancellationToken.None);
        }

        [Fact]
        public async Task GivenCommitRejectedDueToLeaseExpiry_WhenExecutingAppLevelTxCoordinator_ThenCompensatesShardsAndThrows()
        {
            // Arrange
            const long allocatedTxId = 88008L;
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            IShardTransactionFinalizer finalizer = Substitute.For<IShardTransactionFinalizer>();
            IAppLevelTxPatchVerifier patchVerifier = Substitute.For<IAppLevelTxPatchVerifier>();
            IShardSqlClientFactory shardClientFactory = Substitute.For<IShardSqlClientFactory>();

            store.BeginTransactionAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<int>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new GlobalTransactionAllocation(allocatedTxId, 1)));
            store.CommitTransactionAsync(allocatedTxId, Arg.Any<CancellationToken>())
                .Returns(Task.FromException<bool>(new InvalidOperationException("Cannot commit global transaction 88008: lease expired")));

            var coordinator = new AppLevelTransactionShardMergeCoordinator(
                store,
                finalizer,
                patchVerifier,
                shardClientFactory,
                Options.Create(new SqlServerShardingConfiguration { Enabled = true, TransactionMode = ShardTransactionMode.AppLevelTx }),
                NullLogger<AppLevelTransactionShardMergeCoordinator>.Instance);

            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
            };

            // Act & Assert
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.ExecuteAsync(
                    batches,
                    (_, _, _) => Task.FromResult(1),
                    CancellationToken.None));

            Assert.Contains("lease expired", ex.Message, StringComparison.OrdinalIgnoreCase);
            await finalizer.Received(1).FinalizeShardTransactionAsync(0, allocatedTxId, committed: false, CancellationToken.None);
            await finalizer.Received(1).FinalizeShardTransactionAsync(1, allocatedTxId, committed: false, CancellationToken.None);
            await finalizer.DidNotReceive().FinalizeShardTransactionAsync(Arg.Any<int>(), allocatedTxId, committed: true, Arg.Any<CancellationToken>());
            await store.Received(1).MarkTransactionFinalizedAsync(allocatedTxId, CancellationToken.None);
        }

        [Fact]
        public async Task GivenPartialShardFailureAndAbortFailure_WhenExecutingAppLevelTxCoordinator_ThenStillCompensatesAndDoesNotMaskOriginalException()
        {
            // Arrange
            const long allocatedTxId = 55005L;
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            IShardTransactionFinalizer finalizer = Substitute.For<IShardTransactionFinalizer>();
            IAppLevelTxPatchVerifier patchVerifier = Substitute.For<IAppLevelTxPatchVerifier>();
            IShardSqlClientFactory shardClientFactory = Substitute.For<IShardSqlClientFactory>();

            store.BeginTransactionAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<int>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new GlobalTransactionAllocation(allocatedTxId, 1)));
            store.AbortTransactionAsync(allocatedTxId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new TimeoutException("Control DB temporarily unreachable")));

            var coordinator = new AppLevelTransactionShardMergeCoordinator(
                store,
                finalizer,
                patchVerifier,
                shardClientFactory,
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
            await finalizer.Received(1).FinalizeShardTransactionAsync(0, allocatedTxId, committed: false, CancellationToken.None);
        }

        [Fact]
        public async Task GivenLongRunningShardWrite_WhenExecutingAppLevelTxCoordinator_ThenRenewsLeaseDuringExecution()
        {
            // Arrange
            const long allocatedTxId = 77007L;
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            IShardTransactionFinalizer finalizer = Substitute.For<IShardTransactionFinalizer>();
            IAppLevelTxPatchVerifier patchVerifier = Substitute.For<IAppLevelTxPatchVerifier>();
            IShardSqlClientFactory shardClientFactory = Substitute.For<IShardSqlClientFactory>();

            var leaseRenewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.BeginTransactionAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<int>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new GlobalTransactionAllocation(allocatedTxId, 1)));
            store.CommitTransactionAsync(allocatedTxId, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(true));
            store.RenewLeaseAsync(allocatedTxId, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    leaseRenewed.TrySetResult();
                    return Task.CompletedTask;
                });

            var coordinator = new AppLevelTransactionShardMergeCoordinator(
                store,
                finalizer,
                patchVerifier,
                shardClientFactory,
                Options.Create(new SqlServerShardingConfiguration
                {
                    Enabled = true,
                    TransactionMode = ShardTransactionMode.AppLevelTx,
                    GlobalTransactionLeaseSeconds = 3, // Heartbeat interval = 1 second (minimum).
                }),
                NullLogger<AppLevelTransactionShardMergeCoordinator>.Instance);

            var batches = new[] { new ShardBatch<string>(0, new[] { "r0" }) };

            // Act
            await coordinator.ExecuteAsync(
                batches,
                async (_, _, ct) =>
                {
                    await leaseRenewed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    return 1;
                },
                CancellationToken.None);

            // Assert
            await store.Received().RenewLeaseAsync(allocatedTxId, TimeSpan.FromSeconds(3), Arg.Any<CancellationToken>());
            await store.Received(1).CommitTransactionAsync(allocatedTxId, Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenUnfinalizedCommittedAndAbortedTransactions_WhenSweeping_ThenFinalizesShardsMarksFinalizedAndPurgesOldRows()
        {
            // Arrange
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            IShardTransactionFinalizer finalizer = Substitute.For<IShardTransactionFinalizer>();
            IAppLevelTxPatchVerifier patchVerifier = Substitute.For<IAppLevelTxPatchVerifier>();
            IShardSqlClientFactory shardClientFactory = Substitute.For<IShardSqlClientFactory>();
            shardClientFactory.ShardCount.Returns(2);

            store.GetUnfinalizedTransactionsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<UnfinalizedGlobalTransaction>>(new[]
                {
                    new UnfinalizedGlobalTransaction(1001L, isCommitted: true, new[] { 0, 1 }),
                    new UnfinalizedGlobalTransaction(1002L, isCommitted: false, Array.Empty<int>()),
                    new UnfinalizedGlobalTransaction(1003L, isCommitted: false, new[] { 1 }),
                }));

            // Make shard 1 fail for tx 1003 to verify tx 1003 is NOT marked finalized.
            finalizer.FinalizeShardTransactionAsync(1, 1003L, committed: false, Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new InvalidOperationException("Shard 1 transient error")));

            var coordinator = new AppLevelTransactionShardMergeCoordinator(
                store,
                finalizer,
                patchVerifier,
                shardClientFactory,
                Options.Create(new SqlServerShardingConfiguration
                {
                    Enabled = true,
                    ShardCount = 2,
                    TransactionMode = ShardTransactionMode.AppLevelTx,
                    FinalizedTransactionRetentionMinutes = 30,
                }),
                NullLogger<AppLevelTransactionShardMergeCoordinator>.Instance);

            // Act
            int finalizedCount = await coordinator.SweepUnfinalizedTransactionsAsync(CancellationToken.None);

            // Assert
            Assert.Equal(2, finalizedCount);
            await finalizer.Received(1).FinalizeShardTransactionAsync(0, 1001L, committed: true, Arg.Any<CancellationToken>());
            await finalizer.Received(1).FinalizeShardTransactionAsync(1, 1001L, committed: true, Arg.Any<CancellationToken>());
            await store.Received(1).MarkTransactionFinalizedAsync(1001L, Arg.Any<CancellationToken>());

            // Empty ShardIds falls back to all configured shards (0, 1).
            await finalizer.Received(1).FinalizeShardTransactionAsync(0, 1002L, committed: false, Arg.Any<CancellationToken>());
            await finalizer.Received(1).FinalizeShardTransactionAsync(1, 1002L, committed: false, Arg.Any<CancellationToken>());
            await store.Received(1).MarkTransactionFinalizedAsync(1002L, Arg.Any<CancellationToken>());

            // Failed shard finalize leaves 1003 unfinalized for retry.
            await store.DidNotReceive().MarkTransactionFinalizedAsync(1003L, Arg.Any<CancellationToken>());
            await store.Received(1).PurgeFinalizedTransactionsAsync(TimeSpan.FromMinutes(30), Arg.Any<int>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenConfiguredCacheTtl_WhenFetchingVisibilityRepeatedly_ThenCachesUntilTtlExpires()
        {
            // Arrange
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            store.GetVisibilityAsync(Arg.Any<CancellationToken>())
                .Returns(
                    Task.FromResult(new GlobalTransactionVisibilitySnapshot(100L)),
                    Task.FromResult(new GlobalTransactionVisibilitySnapshot(250L)));

            var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            using var provider = new CachedGlobalTransactionVisibilityProvider(
                store,
                Options.Create(new SqlServerShardingConfiguration
                {
                    Enabled = true,
                    TransactionMode = ShardTransactionMode.AppLevelTx,
                    VisibilityBoundaryCacheTtlMs = 500,
                }),
                fakeTime);

            // Act
            GlobalTransactionVisibilitySnapshot first = await provider.GetVisibilityAsync(CancellationToken.None);
            fakeTime.Advance(TimeSpan.FromMilliseconds(250));
            GlobalTransactionVisibilitySnapshot secondCached = await provider.GetVisibilityAsync(CancellationToken.None);
            fakeTime.Advance(TimeSpan.FromMilliseconds(300));
            GlobalTransactionVisibilitySnapshot thirdRefreshed = await provider.GetVisibilityAsync(CancellationToken.None);

            // Assert
            Assert.Equal(100L, first.BoundaryTransactionId);
            Assert.Same(first, secondCached);
            Assert.Equal(250L, thirdRefreshed.BoundaryTransactionId);
            await store.Received(2).GetVisibilityAsync(Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenStaticVisibilityBoundary_WhenFetchingVisibility_ThenBypassesControlDbStore()
        {
            // Arrange
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            using var provider = new CachedGlobalTransactionVisibilityProvider(
                store,
                Options.Create(new SqlServerShardingConfiguration
                {
                    Enabled = false,
                    EnableAppLevelTxSearchRewrite = true,
                    StaticVisibilityBoundary = 987654321L,
                }));

            // Act
            GlobalTransactionVisibilitySnapshot snapshot = await provider.GetVisibilityAsync(CancellationToken.None);

            // Assert
            Assert.Equal(987654321L, snapshot.BoundaryTransactionId);
            await store.DidNotReceive().GetVisibilityAsync(Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenSearchRewriteEnabledWithoutAppLevelTxAndWithoutStaticBoundary_WhenFetchingVisibility_ThenThrowsClearError()
        {
            // Arrange
            IGlobalTransactionStore store = Substitute.For<IGlobalTransactionStore>();
            using var provider = new CachedGlobalTransactionVisibilityProvider(
                store,
                Options.Create(new SqlServerShardingConfiguration
                {
                    Enabled = false,
                    EnableAppLevelTxSearchRewrite = true,
                    StaticVisibilityBoundary = null,
                }));

            // Act & Assert
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                provider.GetVisibilityAsync(CancellationToken.None));

            Assert.Contains("StaticVisibilityBoundary", ex.Message, StringComparison.Ordinal);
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
