// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class ShardBatchPartitionerAndCoordinatorTests
    {
        [Fact]
        public void GivenEmptyItems_WhenPartitioning_ThenReturnsEmptyList()
        {
            // Arrange
            IShardRouter router = Substitute.For<IShardRouter>();

            // Act
            IReadOnlyList<ShardBatch<string>> batches = ShardBatchPartitioner.Partition(Array.Empty<string>(), x => x, router);

            // Assert
            Assert.Empty(batches);
            router.DidNotReceive().GetShardId(Arg.Any<string>());
        }

        [Fact]
        public void GivenItemsAcrossMultipleShards_WhenPartitioning_ThenOrdersByShardIdAndPreservesRelativeOrder()
        {
            // Arrange
            IShardRouter router = Substitute.For<IShardRouter>();
            router.GetShardId("a").Returns(2);
            router.GetShardId("b").Returns(0);
            router.GetShardId("c").Returns(2);
            router.GetShardId("d").Returns(1);
            router.GetShardId("e").Returns(0);

            var items = new[]
            {
                (Id: "a", Seq: 1),
                (Id: "b", Seq: 2),
                (Id: "c", Seq: 3),
                (Id: "d", Seq: 4),
                (Id: "e", Seq: 5),
            };

            // Act
            IReadOnlyList<ShardBatch<(string Id, int Seq)>> batches = ShardBatchPartitioner.Partition(items, x => x.Id, router);

            // Assert
            Assert.Equal(3, batches.Count);
            Assert.Equal(0, batches[0].ShardId);
            Assert.Equal(new[] { ("b", 2), ("e", 5) }, batches[0].Items);
            Assert.Equal(1, batches[1].ShardId);
            Assert.Equal(new[] { ("d", 4) }, batches[1].Items);
            Assert.Equal(2, batches[2].ShardId);
            Assert.Equal(new[] { ("a", 1), ("c", 3) }, batches[2].Items);
        }

        [Fact]
        public async Task GivenEmptyBatches_WhenExecutingOnCoordinator_ThenReturnsEmptyWithoutInvokingDelegate()
        {
            // Arrange
            var coordinator = new ParallelIndependentShardMergeCoordinator();
            bool invoked = false;

            // Act
            IReadOnlyList<int> results = await coordinator.ExecuteAsync<string, int>(
                Array.Empty<ShardBatch<string>>(),
                (_, _, _) =>
                {
                    invoked = true;
                    return Task.FromResult(1);
                },
                CancellationToken.None);

            // Assert
            Assert.Empty(results);
            Assert.False(invoked);
        }

        [Fact]
        public async Task GivenMultipleShardBatches_WhenExecutingOnCoordinator_ThenDispatchesInParallelWithNoCrossShardTransaction()
        {
            // Arrange
            var coordinator = new ParallelIndependentShardMergeCoordinator();
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
                new ShardBatch<string>(2, new[] { "r2" }),
            };

            int startedCount = 0;
            var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            IReadOnlyList<(int ShardId, long? ExternalTx, bool Enlisted)> results = await coordinator.ExecuteAsync(
                batches,
                async (batch, context, ct) =>
                {
                    Assert.Equal(batch.ShardId, context.ShardId);

                    if (Interlocked.Increment(ref startedCount) == batches.Length)
                    {
                        allStarted.TrySetResult();
                    }

                    // Proves all 3 shards are executing concurrently; sequential execution would time out here.
                    await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

                    return (context.ShardId, context.ExternalTransactionId, context.EnlistInAmbientTransaction);
                },
                CancellationToken.None);

            // Assert
            Assert.Equal(3, results.Count);
            Assert.Equal(new[] { 0, 1, 2 }, results.Select(r => r.ShardId).ToArray());
            Assert.All(results, r =>
            {
                Assert.Null(r.ExternalTx);
                Assert.False(r.Enlisted);
            });
        }

        [Fact]
        public async Task GivenSingleShardBatch_WhenExecutingOnCoordinator_ThenExecutesDirectlyAndReturnsSingleResult()
        {
            // Arrange
            var coordinator = new ParallelIndependentShardMergeCoordinator();
            var batches = new[] { new ShardBatch<string>(3, new[] { "r1", "r2" }) };

            // Act
            IReadOnlyList<string> results = await coordinator.ExecuteAsync(
                batches,
                (batch, context, _) =>
                {
                    Assert.Equal(3, context.ShardId);
                    Assert.Null(context.ExternalTransactionId);
                    Assert.False(context.EnlistInAmbientTransaction);
                    return Task.FromResult($"shard-{batch.ShardId}:{batch.Items.Count}");
                },
                CancellationToken.None);

            // Assert
            Assert.Single(results);
            Assert.Equal("shard-3:2", results[0]);
        }

        [Fact]
        public async Task GivenOneOfSeveralShardsFails_WhenExecutingOnCoordinator_ThenReportsCommittedAndFailedShards()
        {
            // Arrange
            var coordinator = new ParallelIndependentShardMergeCoordinator();
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
            };
            var shardFailure = new InvalidOperationException("Shard 1 failed");

            // Act
            ShardedOperationException<int> ex = await Assert.ThrowsAsync<ShardedOperationException<int>>(() =>
                coordinator.ExecuteAsync<string, int>(
                    batches,
                    (batch, _, _) => batch.ShardId == 1
                        ? Task.FromException<int>(shardFailure)
                        : Task.FromResult(10),
                    CancellationToken.None));

            // Assert
            Assert.Same(shardFailure, ex.InnerException);
            Assert.Equal(10, Assert.Single(ex.CompletedResults, r => r.Key == 0).Value);
            Assert.Same(shardFailure, Assert.Single(ex.Failures).Value);
            Assert.Equal(1, ex.Failures.Keys.Single());
        }

        [Fact]
        public async Task GivenOneShardFails_WhenSiblingIsWaitingToRetry_ThenSiblingRetryIsCancelledButRequestTokenIsNot()
        {
            // Arrange
            var coordinator = new ParallelIndependentShardMergeCoordinator();
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
            };
            using var requestCancellation = new CancellationTokenSource();
            var shardFailure = new InvalidOperationException("Shard 1 failed");
            bool siblingRequestTokenCancelled = true;

            // Act
            ShardedOperationException<int> ex = await Assert.ThrowsAsync<ShardedOperationException<int>>(() =>
                coordinator.ExecuteAsync<string, int>(
                    batches,
                    async (batch, context, ct) =>
                    {
                        if (batch.ShardId == 1)
                        {
                            await Task.Yield();
                            throw shardFailure;
                        }

                        try
                        {
                            // Simulates a retry delay; only the sibling failure can end it.
                            await Task.Delay(TimeSpan.FromSeconds(30), context.RetryCancellationToken);
                            return 0;
                        }
                        finally
                        {
                            siblingRequestTokenCancelled = ct.IsCancellationRequested;
                        }
                    },
                    requestCancellation.Token));

            // Assert
            Assert.Same(shardFailure, ex.InnerException);
            Assert.Empty(ex.CompletedResults);
            Assert.IsAssignableFrom<OperationCanceledException>(ex.Failures[0]);
            Assert.False(siblingRequestTokenCancelled);
            Assert.False(requestCancellation.IsCancellationRequested);
        }

        [Fact]
        public async Task GivenSingleShardBatchFails_WhenExecutingOnCoordinator_ThenPropagatesOriginalException()
        {
            // Arrange
            var coordinator = new ParallelIndependentShardMergeCoordinator();
            var batches = new[] { new ShardBatch<string>(1, new[] { "r1" }) };

            // Act & Assert
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.ExecuteAsync<string, int>(
                    batches,
                    (_, _, _) => Task.FromException<int>(new InvalidOperationException("Shard 1 failed")),
                    CancellationToken.None));

            Assert.Equal("Shard 1 failed", ex.Message);
        }
    }
}
