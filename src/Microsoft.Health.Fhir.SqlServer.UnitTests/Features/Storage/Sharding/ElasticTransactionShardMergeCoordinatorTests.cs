// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class ElasticTransactionShardMergeCoordinatorTests
    {
        [Fact]
        public async Task GivenEmptyBatches_WhenExecuting_ThenReturnsEmptyWithoutInvokingDelegate()
        {
            // Arrange
            var coordinator = CreateCoordinator();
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
        public async Task GivenSingleShardBatch_WhenExecuting_ThenBypassesTransactionScopeAndDoesNotEnlist()
        {
            // Arrange
            var coordinator = CreateCoordinator();
            var batches = new[] { new ShardBatch<string>(2, new[] { "r1", "r2" }) };
            Transaction observedTransaction = null;
            ShardMergeContext observedContext = null;

            // Act
            IReadOnlyList<string> results = await coordinator.ExecuteAsync(
                batches,
                (batch, context, _) =>
                {
                    observedTransaction = Transaction.Current;
                    observedContext = context;
                    return Task.FromResult($"shard-{batch.ShardId}:{batch.Items.Count}");
                },
                CancellationToken.None);

            // Assert
            Assert.Single(results);
            Assert.Equal("shard-2:2", results[0]);
            Assert.Null(observedTransaction);
            Assert.NotNull(observedContext);
            Assert.Equal(2, observedContext.ShardId);
            Assert.Null(observedContext.ExternalTransactionId);
            Assert.False(observedContext.EnlistInAmbientTransaction);
        }

        [Fact]
        public async Task GivenMultipleShardBatches_WhenExecuting_ThenWrapsInSingleReadCommittedTransactionScopeRunsSequentiallyAndCommits()
        {
            // Arrange
            var coordinator = CreateCoordinator(TimeSpan.FromMinutes(3));
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
                new ShardBatch<string>(2, new[] { "r2" }),
            };

            var executionOrder = new List<int>();
            var transactionIds = new List<string>();
            var isolationLevels = new List<IsolationLevel>();
            var enlistments = new List<RecordingEnlistment>();
            int activeConcurrency = 0;
            int maxObservedConcurrency = 0;

            // Act
            IReadOnlyList<int> results = await coordinator.ExecuteAsync(
                batches,
                async (batch, context, ct) =>
                {
                    int current = Interlocked.Increment(ref activeConcurrency);
                    maxObservedConcurrency = Math.Max(maxObservedConcurrency, current);

                    try
                    {
                        Assert.True(context.EnlistInAmbientTransaction);
                        Assert.Equal(batch.ShardId, context.ShardId);
                        Assert.Null(context.ExternalTransactionId);
                        Assert.NotNull(Transaction.Current);

                        executionOrder.Add(batch.ShardId);
                        transactionIds.Add(Transaction.Current.TransactionInformation.LocalIdentifier);
                        isolationLevels.Add(Transaction.Current.IsolationLevel);

                        var enlistment = new RecordingEnlistment();
                        Transaction.Current.EnlistVolatile(enlistment, EnlistmentOptions.None);
                        enlistments.Add(enlistment);

                        await Task.Yield();
                        return batch.ShardId * 10;
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activeConcurrency);
                    }
                },
                CancellationToken.None);

            // Assert
            Assert.Null(Transaction.Current);
            Assert.Equal(new[] { 0, 10, 20 }, results.ToArray());
            Assert.Equal(new[] { 0, 1, 2 }, executionOrder);
            Assert.Equal(1, maxObservedConcurrency);
            Assert.Single(transactionIds.Distinct());
            Assert.All(isolationLevels, level => Assert.Equal(IsolationLevel.ReadCommitted, level));
            Assert.Equal(3, enlistments.Count);
            Assert.All(enlistments, e =>
            {
                Assert.True(e.Committed);
                Assert.False(e.RolledBack);
            });
        }

        [Fact]
        public async Task GivenMultipleShardBatches_WhenLaterShardFails_ThenAbortsScopeAndRollsBackEarlierShards()
        {
            // Arrange
            var coordinator = CreateCoordinator();
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
                new ShardBatch<string>(2, new[] { "r2" }),
            };

            var shard0Enlistment = new RecordingEnlistment();
            bool shard2Executed = false;

            // Act
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.ExecuteAsync<string, int>(
                    batches,
                    (batch, context, _) =>
                    {
                        Assert.True(context.EnlistInAmbientTransaction);
                        Assert.NotNull(Transaction.Current);

                        if (batch.ShardId == 0)
                        {
                            Transaction.Current.EnlistVolatile(shard0Enlistment, EnlistmentOptions.None);
                            return Task.FromResult(0);
                        }

                        if (batch.ShardId == 1)
                        {
                            return Task.FromException<int>(new InvalidOperationException("Shard 1 failed"));
                        }

                        shard2Executed = true;
                        return Task.FromResult(2);
                    },
                    CancellationToken.None));

            // Assert
            Assert.Equal("Shard 1 failed", ex.Message);
            Assert.Null(Transaction.Current);
            Assert.False(shard2Executed);
            Assert.False(shard0Enlistment.Committed);
            Assert.True(shard0Enlistment.RolledBack);
        }

        [Fact]
        public async Task GivenOuterTransactionScope_WhenExecutingMultiShardBatch_ThenJoinsOuterTransaction()
        {
            // Arrange
            var coordinator = CreateCoordinator();
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
            };

            var enlistment = new RecordingEnlistment();
            string outerTransactionId;
            var observedTransactionIds = new List<string>();

            // Act
            using (var outerScope = new TransactionScope(
                TransactionScopeOption.Required,
                new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted },
                TransactionScopeAsyncFlowOption.Enabled))
            {
                outerTransactionId = Transaction.Current.TransactionInformation.LocalIdentifier;

                await coordinator.ExecuteAsync(
                    batches,
                    (batch, _, _) =>
                    {
                        observedTransactionIds.Add(Transaction.Current.TransactionInformation.LocalIdentifier);
                        if (batch.ShardId == 0)
                        {
                            Transaction.Current.EnlistVolatile(enlistment, EnlistmentOptions.None);
                        }

                        return Task.FromResult(batch.ShardId);
                    },
                    CancellationToken.None);

                // Not committed until outer scope completes.
                Assert.False(enlistment.Committed);
                Assert.False(enlistment.RolledBack);

                outerScope.Complete();
            }

            // Assert
            Assert.All(observedTransactionIds, id => Assert.Equal(outerTransactionId, id));
            Assert.True(enlistment.Committed);
            Assert.False(enlistment.RolledBack);
        }

        private static ElasticTransactionShardMergeCoordinator CreateCoordinator(TimeSpan? timeout = null)
        {
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 4,
                TransactionMode = ShardTransactionMode.Elastic2PC,
                ElasticTransactionTimeout = timeout ?? TimeSpan.FromMinutes(5),
            };

            return new ElasticTransactionShardMergeCoordinator(
                Options.Create(config),
                NullLogger<ElasticTransactionShardMergeCoordinator>.Instance);
        }

        private sealed class RecordingEnlistment : IEnlistmentNotification
        {
            public bool Committed { get; private set; }

            public bool RolledBack { get; private set; }

            public void Prepare(PreparingEnlistment preparingEnlistment)
            {
                preparingEnlistment.Prepared();
            }

            public void Commit(Enlistment enlistment)
            {
                Committed = true;
                enlistment.Done();
            }

            public void Rollback(Enlistment enlistment)
            {
                RolledBack = true;
                enlistment.Done();
            }

            public void InDoubt(Enlistment enlistment)
            {
                enlistment.Done();
            }
        }
    }
}
