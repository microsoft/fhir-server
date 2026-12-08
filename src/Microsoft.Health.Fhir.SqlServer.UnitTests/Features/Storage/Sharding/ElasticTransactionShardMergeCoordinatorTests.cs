// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage.Sharding
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class ElasticTransactionShardMergeCoordinatorTests
    {
        [Fact]
        public void GivenCoordinators_WhenInspectingUsesAmbientTransaction_ThenReportsCorrectCapability()
        {
            // Arrange
            using var elasticCoordinator = CreateCoordinator();
            var parallelCoordinator = new ParallelIndependentShardMergeCoordinator();

            // Act & Assert
            Assert.True(elasticCoordinator.UsesAmbientTransaction);
            Assert.False(parallelCoordinator.UsesAmbientTransaction);
        }

        [Fact]
        public void GivenTimeoutExceedingMaximumTimeout_WhenConstructing_ThenThrowsArgumentOutOfRangeException()
        {
            // Arrange
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = 2,
                TransactionMode = ShardTransactionMode.Elastic2PC,
                ElasticTransactionTimeout = TransactionManager.MaximumTimeout + TimeSpan.FromSeconds(1),
            };
            IShardSqlClientFactory shardFactory = CreatePatchedShardFactory(shardCount: 2);

            // Act & Assert
            ArgumentOutOfRangeException ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
                new ElasticTransactionShardMergeCoordinator(
                    Options.Create(config),
                    shardFactory,
                    NullLogger<ElasticTransactionShardMergeCoordinator>.Instance));
            Assert.Contains("MaximumTimeout", ex.Message);
        }

        [Fact]
        public async Task GivenEmptyBatches_WhenExecuting_ThenReturnsEmptyWithoutInvokingDelegate()
        {
            // Arrange
            using var coordinator = CreateCoordinator();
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
        public async Task GivenSingleShardBatch_WhenExecuting_ThenBypassesTransactionScopeAndPatchCheck()
        {
            // Arrange
            IShardSqlClientFactory shardFactory = CreatePatchedShardFactory(shardCount: 4);
            using var coordinator = CreateCoordinator(shardFactory: shardFactory);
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
            shardFactory.DidNotReceive().GetSqlRetryService(Arg.Any<int>());
        }

        [Fact]
        public async Task GivenMultipleShardBatches_WhenExecutingSequentially_ThenWrapsInSingleReadCommittedTransactionScopeAndCommits()
        {
            // Arrange
            using var coordinator = CreateCoordinator(timeout: TimeSpan.FromMinutes(3));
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
            bool abortCleanupCalled = false;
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

                        context.RegisterAbortCleanup(_ =>
                        {
                            abortCleanupCalled = true;
                            return Task.CompletedTask;
                        });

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
            Assert.False(abortCleanupCalled);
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
        public async Task GivenMultipleShardBatches_WhenLaterShardFails_ThenRollsBackEarlierShardsAndRunsAbortCleanupsOutsideScope()
        {
            // Arrange
            using var coordinator = CreateCoordinator();
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
                new ShardBatch<string>(2, new[] { "r2" }),
            };

            var shard0Enlistment = new RecordingEnlistment();
            var cleanupEvents = new List<(int ShardId, bool HadAmbientTx, bool Shard0RolledBackBeforeCleanup, string FailureMessage)>();
            bool shard2Executed = false;

            // Act
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.ExecuteAsync<string, int>(
                    batches,
                    (batch, context, _) =>
                    {
                        Assert.True(context.EnlistInAmbientTransaction);
                        Assert.NotNull(Transaction.Current);

                        context.RegisterAbortCleanup(failure =>
                        {
                            cleanupEvents.Add((batch.ShardId, Transaction.Current != null, shard0Enlistment.RolledBack, failure?.Message));
                            return Task.CompletedTask;
                        });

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
            Assert.Equal(2, cleanupEvents.Count);
            Assert.Equal(new[] { 0, 1 }, cleanupEvents.Select(e => e.ShardId).ToArray());
            Assert.All(cleanupEvents, e =>
            {
                Assert.False(e.HadAmbientTx);
                Assert.True(e.Shard0RolledBackBeforeCleanup);
                Assert.Equal("Shard 1 failed", e.FailureMessage);
            });
        }

        [Fact]
        public async Task GivenParallelExecutionMode_WhenExecutingMultipleShards_ThenRunsConcurrentlyWithDependentClonesAndCommitsInOrder()
        {
            // Arrange
            using var coordinator = CreateCoordinator(executionMode: Elastic2PCShardExecutionMode.Parallel);
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
                new ShardBatch<string>(2, new[] { "r2" }),
            };

            var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int enteredCount = 0;
            var observedTransactionIds = new ConcurrentBag<string>();
            var observedDependentTypes = new ConcurrentBag<bool>();
            var enlistments = new ConcurrentBag<RecordingEnlistment>();

            // Act
            IReadOnlyList<int> results = await coordinator.ExecuteAsync(
                batches,
                async (batch, context, _) =>
                {
                    Assert.True(context.EnlistInAmbientTransaction);
                    Assert.NotNull(Transaction.Current);

                    observedTransactionIds.Add(Transaction.Current.TransactionInformation.LocalIdentifier);
                    observedDependentTypes.Add(Transaction.Current is DependentTransaction);

                    var enlistment = new RecordingEnlistment();
                    Transaction.Current.EnlistVolatile(enlistment, EnlistmentOptions.None);
                    enlistments.Add(enlistment);

                    if (Interlocked.Increment(ref enteredCount) == batches.Length)
                    {
                        allEntered.TrySetResult();
                    }

                    // Proves shards execute concurrently; sequential execution would time out here.
                    await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    return batch.ShardId * 100;
                },
                CancellationToken.None);

            // Assert
            Assert.Null(Transaction.Current);
            Assert.Equal(new[] { 0, 100, 200 }, results.ToArray());
            Assert.Single(observedTransactionIds.Distinct());
            Assert.All(observedDependentTypes, isDependent => Assert.True(isDependent));
            Assert.Equal(3, enlistments.Count);
            Assert.All(enlistments, e =>
            {
                Assert.True(e.Committed);
                Assert.False(e.RolledBack);
            });
        }

        [Fact]
        public async Task GivenParallelExecutionMode_WhenExecutingMultipleShards_ThenPreEnlistsEachShardInOrderBeforeAnyWrite()
        {
            // Arrange
            IShardSqlClientFactory factory = CreatePatchedShardFactory(shardCount: 3);
            var events = new ConcurrentQueue<string>();
            for (int shardId = 0; shardId < 3; shardId++)
            {
                int id = shardId;
                factory.GetSqlRetryService(id).ExecuteReaderAsync(
                        Arg.Any<SqlCommand>(),
                        Arg.Any<Func<SqlDataReader, int>>(),
                        Arg.Any<ILogger>(),
                        Arg.Any<string>(),
                        Arg.Any<CancellationToken>(),
                        Arg.Any<bool>())
                    .Returns(callInfo =>
                    {
                        events.Enqueue($"enlist{id}:{Transaction.Current != null}:{callInfo.ArgAt<bool>(5)}");
                        return Task.FromResult<IReadOnlyList<int>>(new[] { 1 });
                    });
            }

            using var coordinator = CreateCoordinator(shardCount: 3, executionMode: Elastic2PCShardExecutionMode.Parallel, shardFactory: factory);
            var batches = new[]
            {
                new ShardBatch<string>(2, new[] { "r2" }),
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
            };

            // Act
            await coordinator.ExecuteAsync(
                batches,
                (batch, context, _) =>
                {
                    events.Enqueue($"write{batch.ShardId}");
                    return Task.FromResult(batch.ShardId);
                },
                CancellationToken.None);

            // Assert
            string[] ordered = events.ToArray();
            Assert.Equal(new[] { "enlist0:True:False", "enlist1:True:False", "enlist2:True:False" }, ordered.Take(3));
            Assert.All(ordered.Skip(3), e => Assert.StartsWith("write", e));
            Assert.Equal(6, ordered.Length);
        }

        [Fact]
        public async Task GivenParallelExecutionMode_WhenOneShardFails_ThenAbortsAllShardsAndRunsAbortCleanupsOutsideScope()
        {
            // Arrange
            using var coordinator = CreateCoordinator(executionMode: Elastic2PCShardExecutionMode.Parallel);
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
            };

            var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int enteredCount = 0;
            var shard0Enlistment = new RecordingEnlistment();
            var cleanupShards = new ConcurrentBag<(int ShardId, bool HadAmbientTx, bool Shard0RolledBack)>();

            // Act
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.ExecuteAsync<string, int>(
                    batches,
                    async (batch, context, _) =>
                    {
                        context.RegisterAbortCleanup(_ =>
                        {
                            cleanupShards.Add((batch.ShardId, Transaction.Current != null, shard0Enlistment.RolledBack));
                            return Task.CompletedTask;
                        });

                        if (batch.ShardId == 0)
                        {
                            Transaction.Current.EnlistVolatile(shard0Enlistment, EnlistmentOptions.None);
                        }

                        if (Interlocked.Increment(ref enteredCount) == batches.Length)
                        {
                            bothEntered.TrySetResult();
                        }

                        await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                        if (batch.ShardId == 1)
                        {
                            throw new InvalidOperationException("Parallel shard 1 failed");
                        }

                        return 0;
                    },
                    CancellationToken.None));

            // Assert
            Assert.Equal("Parallel shard 1 failed", ex.Message);
            Assert.Null(Transaction.Current);
            Assert.True(shard0Enlistment.RolledBack);
            Assert.False(shard0Enlistment.Committed);
            Assert.Equal(new[] { 0, 1 }, cleanupShards.Select(c => c.ShardId).OrderBy(id => id).ToArray());
            Assert.All(cleanupShards, c =>
            {
                Assert.False(c.HadAmbientTx);
                Assert.True(c.Shard0RolledBack);
            });
        }

        [Fact]
        public async Task GivenParallelExecutionMode_WhenLaterShardFailsAndEarlierShardSeesDoomedTransaction_ThenSurfacesRootCause()
        {
            // Arrange
            using var coordinator = CreateCoordinator(executionMode: Elastic2PCShardExecutionMode.Parallel);
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
            };

            var shard1Failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.ExecuteAsync<string, int>(
                    batches,
                    async (batch, _, _) =>
                    {
                        if (batch.ShardId == 1)
                        {
                            shard1Failed.TrySetResult();
                            throw new InvalidOperationException("Root cause on shard 1");
                        }

                        await shard1Failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        throw new TransactionException("The operation is not valid for the state of the transaction.");
                    },
                    CancellationToken.None));

            // Assert
            Assert.Equal("Root cause on shard 1", ex.Message);
        }

        [Fact]
        public async Task GivenPatchedShards_WhenExecutingMultipleMultiShardBatches_ThenVerifiesPatchMarkerOnceAndCachesResult()
        {
            // Arrange
            var markerCheckCalls = new List<(int ShardId, bool HadAmbientTx, string MarkerId)>();
            IShardSqlClientFactory shardFactory = CreatePatchedShardFactory(
                shardCount: 3,
                onMarkerQuery: (shardId, cmd, hasAmbientTx) => markerCheckCalls.Add((shardId, hasAmbientTx, cmd.Parameters["@Id"].Value?.ToString())));

            using var coordinator = CreateCoordinator(shardCount: 3, shardFactory: shardFactory);
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
            };

            // Act
            await coordinator.ExecuteAsync(batches, (b, _, _) => Task.FromResult(b.ShardId), CancellationToken.None);
            await coordinator.ExecuteAsync(batches, (b, _, _) => Task.FromResult(b.ShardId), CancellationToken.None);

            // Assert — verified all 3 shards once (even though batch only touched 2), outside ambient tx, and cached for call #2.
            Assert.Equal(3, markerCheckCalls.Count);
            Assert.Equal(new[] { 0, 1, 2 }, markerCheckCalls.Select(c => c.ShardId).ToArray());
            Assert.All(markerCheckCalls, c =>
            {
                Assert.False(c.HadAmbientTx);
                Assert.Equal(ElasticTransactionShardMergeCoordinator.PatchMarkerParameterId, c.MarkerId);
            });
        }

        [Fact]
        public async Task GivenShardMissingPatchMarker_WhenExecutingMultiShardBatch_ThenThrowsClearInvalidOperationExceptionNamingShard()
        {
            // Arrange
            IShardSqlClientFactory shardFactory = CreatePatchedShardFactory(
                shardCount: 3,
                patchVersionsByShard: new double?[] { 1.0, null, 1.0 });

            using var coordinator = CreateCoordinator(shardCount: 3, shardFactory: shardFactory);
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(2, new[] { "r2" }),
            };
            bool operationInvoked = false;

            // Act
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.ExecuteAsync(
                    batches,
                    (b, _, _) =>
                    {
                        operationInvoked = true;
                        return Task.FromResult(b.ShardId);
                    },
                    CancellationToken.None));

            // Assert
            Assert.False(operationInvoked);
            Assert.Contains("Shard 1", ex.Message);
            Assert.Contains("shard_001", ex.Message);
            Assert.Contains(ElasticTransactionShardMergeCoordinator.PatchMarkerParameterId, ex.Message);
            Assert.Contains("branch-1-elastic-2pc-patch.sql", ex.Message);
        }

        [Fact]
        public async Task GivenOuterTransactionScope_WhenExecutingMultiShardBatch_ThenJoinsOuterTransactionAndVerifiesPatchOutsideScope()
        {
            // Arrange
            var markerQuerySawAmbientTx = new List<bool>();
            IShardSqlClientFactory shardFactory = CreatePatchedShardFactory(
                shardCount: 2,
                onMarkerQuery: (_, _, hasAmbientTx) => markerQuerySawAmbientTx.Add(hasAmbientTx));

            using var coordinator = CreateCoordinator(shardCount: 2, shardFactory: shardFactory);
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
            Assert.All(markerQuerySawAmbientTx, sawTx => Assert.False(sawTx));
            Assert.All(observedTransactionIds, id => Assert.Equal(outerTransactionId, id));
            Assert.True(enlistment.Committed);
            Assert.False(enlistment.RolledBack);
        }

        [Theory]
        [InlineData(Elastic2PCShardExecutionMode.Sequential)]
        [InlineData(Elastic2PCShardExecutionMode.Parallel)]
        public async Task GivenMultiShardBatch_WhenShardRequestsRollback_ThenRollsBackScopeAndRunsAbortCleanupsWithoutThrowing(
            Elastic2PCShardExecutionMode executionMode)
        {
            // Arrange
            using var coordinator = CreateCoordinator(shardCount: 2, executionMode: executionMode);
            var batches = new[]
            {
                new ShardBatch<string>(0, new[] { "r0" }),
                new ShardBatch<string>(1, new[] { "r1" }),
            };

            var shard0Enlistment = new RecordingEnlistment();
            var cleanupCalls = new ConcurrentBag<(int ShardId, bool HasAmbientTx, bool Shard0AlreadyRolledBack)>();

            // Act
            IReadOnlyList<string> results = await coordinator.ExecuteAsync(
                batches,
                (batch, ctx, _) =>
                {
                    ctx.RegisterAbortCleanup(_ =>
                    {
                        cleanupCalls.Add((batch.ShardId, Transaction.Current != null, shard0Enlistment.RolledBack));
                        return Task.CompletedTask;
                    });

                    if (batch.ShardId == 0)
                    {
                        Transaction.Current.EnlistVolatile(shard0Enlistment, EnlistmentOptions.None);
                        return Task.FromResult("ok-0");
                    }

                    ctx.RequestRollback();
                    return Task.FromResult("validation-failed-1");
                },
                CancellationToken.None);

            // Assert
            Assert.Equal(new[] { "ok-0", "validation-failed-1" }, results);
            Assert.True(shard0Enlistment.RolledBack);
            Assert.False(shard0Enlistment.Committed);
            Assert.Equal(2, cleanupCalls.Count);
            Assert.All(cleanupCalls, c =>
            {
                Assert.False(c.HasAmbientTx);
                Assert.True(c.Shard0AlreadyRolledBack);
            });
        }

        private static ElasticTransactionShardMergeCoordinator CreateCoordinator(
            TimeSpan? timeout = null,
            int shardCount = 4,
            Elastic2PCShardExecutionMode executionMode = Elastic2PCShardExecutionMode.Sequential,
            IShardSqlClientFactory shardFactory = null)
        {
            var config = new SqlServerShardingConfiguration
            {
                Enabled = true,
                ShardCount = shardCount,
                TransactionMode = ShardTransactionMode.Elastic2PC,
                ElasticTransactionTimeout = timeout ?? TimeSpan.FromMinutes(5),
                Elastic2PCShardExecution = executionMode,
            };

            return new ElasticTransactionShardMergeCoordinator(
                Options.Create(config),
                shardFactory ?? CreatePatchedShardFactory(shardCount),
                NullLogger<ElasticTransactionShardMergeCoordinator>.Instance);
        }

        private static IShardSqlClientFactory CreatePatchedShardFactory(
            int shardCount,
            double?[] patchVersionsByShard = null,
            Action<int, SqlCommand, bool> onMarkerQuery = null)
        {
            IShardSqlClientFactory factory = Substitute.For<IShardSqlClientFactory>();
            factory.IsEnabled.Returns(true);
            factory.ShardCount.Returns(shardCount);

            ISqlRetryService[] retries = Enumerable.Range(0, shardCount).Select(shardId =>
            {
                ISqlRetryService retry = Substitute.For<ISqlRetryService>();
                double? version = patchVersionsByShard != null ? patchVersionsByShard[shardId] : 1.0;

                retry.ExecuteReaderAsync(
                        Arg.Any<SqlCommand>(),
                        Arg.Any<Func<SqlDataReader, double?>>(),
                        Arg.Any<ILogger>(),
                        Arg.Any<string>(),
                        Arg.Any<CancellationToken>(),
                        Arg.Any<bool>())
                    .Returns(callInfo =>
                    {
                        onMarkerQuery?.Invoke(shardId, callInfo.ArgAt<SqlCommand>(0), Transaction.Current != null);
                        IReadOnlyList<double?> result = version.HasValue ? new double?[] { version.Value } : Array.Empty<double?>();
                        return Task.FromResult(result);
                    });

                return retry;
            }).ToArray();

            ISqlConnectionBuilder[] builders = Enumerable.Range(0, shardCount).Select(shardId =>
            {
                ISqlConnectionBuilder builder = Substitute.For<ISqlConnectionBuilder>();
                builder.DefaultDatabase.Returns($"shard_{shardId:D3}");
                return builder;
            }).ToArray();

            factory.GetSqlRetryService(Arg.Any<int>()).Returns(callInfo => retries[callInfo.Arg<int>()]);
            factory.GetConnectionBuilder(Arg.Any<int>()).Returns(callInfo => builders[callInfo.Arg<int>()]);
            return factory;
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
