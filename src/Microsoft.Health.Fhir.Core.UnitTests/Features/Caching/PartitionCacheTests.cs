// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Health.Fhir.Core.Features.Partitions;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Caching
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Caching)]
    public class PartitionCacheTests
    {
        private static readonly IPartitionInfo PartitionA = CreatePartition("a");
        private static readonly IPartitionInfo PartitionB = CreatePartition("b");

        [Fact]
        public async Task GivenTwoPartitions_WhenRead_ThenEachPartitionGetsItsOwnValue()
        {
            var cache = new TestPartitionCache<string>((partition, _, _) => new ValueTask<string>($"value-{partition?.Id ?? "default"}"));

            Assert.Equal("value-a", await cache.GetAsync(PartitionA));
            Assert.Equal("value-b", await cache.GetAsync(PartitionB));
            Assert.Equal("value-default", await cache.GetAsync(null));
            Assert.Equal("value-a", cache.Get(PartitionA));

            Assert.Equal(3, cache.Loads.Count);
        }

        [Fact]
        public void GivenAMissingValue_WhenReadSynchronously_ThenTheLoaderRunsWithAsyncFalse()
        {
            var cache = new TestPartitionCache<int>((_, _, _) => new ValueTask<int>(1));

            cache.Get(PartitionA);

            Assert.Equal([("a", false)], cache.Loads);
        }

        [Fact]
        public async Task GivenTwoInstancesOfTheSamePartition_WhenRead_ThenTheyShareOneValue()
        {
            int loads = 0;
            var cache = new TestPartitionCache<int>((_, _, _) => new ValueTask<int>(++loads));

            Assert.Equal(1, await cache.GetAsync(CreatePartition("a")));
            Assert.Equal(1, await cache.GetAsync(CreatePartition("a")));
            Assert.Equal(2, await cache.GetAsync(CreatePartition("A")));
        }

        [Fact]
        public async Task GivenALoaderThatDoesNotCompleteSynchronously_WhenReadSynchronously_ThenItThrowsAndTheLateResultIsNeverCached()
        {
            var release = new TaskCompletionSource<int>();
            int calls = 0;
            var cache = new TestPartitionCache<int>((_, _, _) => ++calls == 1 ? new ValueTask<int>(release.Task) : new ValueTask<int>(2));

            Assert.Throws<InvalidOperationException>(() => cache.Get(PartitionA));
            Assert.Equal(2, await cache.GetAsync(PartitionA));

            release.SetResult(1);

            Assert.Equal(2, await cache.GetAsync(PartitionA));
        }

        [Fact]
        public async Task GivenAnExpiry_WhenItElapses_ThenTheValueIsReloaded()
        {
            var time = new FakeTimeProvider();
            int loads = 0;
            var cache = new TestPartitionCache<int>((_, _, _) => new ValueTask<int>(++loads), TimeSpan.FromSeconds(60), time);

            Assert.Equal(1, await cache.GetAsync(PartitionA));
            time.Advance(TimeSpan.FromSeconds(59));
            Assert.Equal(1, await cache.GetAsync(PartitionA));
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(2, await cache.GetAsync(PartitionA));
        }

        [Fact]
        public async Task GivenAPreviousValue_WhenARefreshFails_ThenThePreviousValueIsReturnedAndTheNextReadTriesAgain()
        {
            var time = new FakeTimeProvider();
            int calls = 0;
            var cache = new TestPartitionCache<int>(
                (_, _, _) => ++calls == 2 ? throw new InvalidOperationException("refresh failed") : new ValueTask<int>(calls),
                TimeSpan.FromSeconds(60),
                time);

            Assert.Equal(1, await cache.GetAsync(PartitionA));
            time.Advance(TimeSpan.FromSeconds(60));

            Assert.Equal(1, await cache.GetAsync(PartitionA));
            Assert.Equal(3, await cache.GetAsync(PartitionA));
            Assert.Equal(3, cache.Loads.Count);
        }

        [Fact]
        public async Task GivenAPreviousValue_WhenARefreshIsCancelled_ThenTheCancellationPropagates()
        {
            var time = new FakeTimeProvider();
            using var cancellation = new CancellationTokenSource();
            int calls = 0;

            // The second load is cancelled while it runs, so the previous value must not be returned in its place.
            var cache = new TestPartitionCache<int>(
                (_, _, ct) =>
                {
                    if (++calls == 2)
                    {
                        cancellation.Cancel();
                        throw new OperationCanceledException(ct);
                    }

                    return new ValueTask<int>(calls);
                },
                TimeSpan.FromSeconds(60),
                time);

            Assert.Equal(1, await cache.GetAsync(PartitionA));
            time.Advance(TimeSpan.FromSeconds(60));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cache.GetAsync(PartitionA, cancellation.Token));
            Assert.Equal(2, calls);
        }

        [Fact]
        public async Task GivenNoPreviousValue_WhenTheLoadFails_ThenTheErrorPropagatesAndNothingIsCached()
        {
            int calls = 0;
            var cache = new TestPartitionCache<int>((_, _, _) => ++calls == 1 ? throw new InvalidOperationException("load failed") : new ValueTask<int>(calls));

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await cache.GetAsync(PartitionA));
            Assert.Equal(2, await cache.GetAsync(PartitionA));
        }

        [Fact]
        public async Task GivenConcurrentReaders_WhenTheValueIsMissing_ThenItLoadsOnce()
        {
            var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cache = new TestPartitionCache<int>(async (_, _, _) => await release.Task);

            Task<int>[] readers = Enumerable.Range(0, 10).Select(_ => cache.GetAsync(PartitionA).AsTask()).ToArray();
            release.SetResult(7);

            Assert.All(await Task.WhenAll(readers), value => Assert.Equal(7, value));
            Assert.Single(cache.Loads);
        }

        [Fact]
        public async Task GivenOnePartitionIsLoading_WhenAnotherPartitionIsRead_ThenItIsNotBlocked()
        {
            var releaseA = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cache = new TestPartitionCache<string>((partition, _, _) => partition.Id == "a" ? new ValueTask<string>(releaseA.Task) : new ValueTask<string>("b"));

            Task<string> readA = cache.GetAsync(PartitionA).AsTask();

            Assert.Equal("b", await cache.GetAsync(PartitionB));
            Assert.False(readA.IsCompleted);

            releaseA.SetResult("a");
            Assert.Equal("a", await readA);
        }

        [Fact]
        public async Task GivenBackgroundRefresh_WhenTheValueExpires_ThenReadsReturnItWithoutWaitingWhileOneLoadReplacesIt()
        {
            var time = new FakeTimeProvider();
            var refresh = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            var cache = new TestPartitionCache<string>(
                (_, _, _) => ++calls == 1 ? new ValueTask<string>("v1") : new ValueTask<string>(refresh.Task),
                TimeSpan.FromSeconds(60),
                time,
                refreshInBackground: true);

            Assert.Equal("v1", await cache.GetAsync(PartitionA));
            time.Advance(TimeSpan.FromSeconds(60));

            // The reload is still running, yet neither read waits for it.
            Assert.Equal("v1", await cache.GetAsync(PartitionA).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("v1", cache.Get(PartitionA));

            refresh.SetResult("v2");
            await WaitUntilAsync(() => cache.Get(PartitionA) == "v2");
            Assert.Equal(2, cache.Loads.Count);
        }

        [Fact]
        public async Task GivenBackgroundRefresh_WhenARefreshFails_ThenThePreviousValueIsKeptUntilTheNextExpiry()
        {
            var time = new FakeTimeProvider();
            var logger = new SignalingLogger();
            int calls = 0;
            var cache = new TestPartitionCache<int>(
                (_, _, _) => ++calls == 2 ? throw new InvalidOperationException("refresh failed") : new ValueTask<int>(calls),
                TimeSpan.FromSeconds(60),
                time,
                logger,
                refreshInBackground: true);

            Assert.Equal(1, await cache.GetAsync(PartitionA));
            time.Advance(TimeSpan.FromSeconds(60));
            Assert.Equal(1, await cache.GetAsync(PartitionA));
            await logger.Logged.WaitAsync(TimeSpan.FromSeconds(5));

            // Not retried on every read, only once the next expiry passes. A retry would start in the background, so give it time to show.
            Assert.Equal(1, await cache.GetAsync(PartitionA));
            await Task.Delay(200);
            Assert.Equal(2, cache.Loads.Count);

            time.Advance(TimeSpan.FromSeconds(60));
            Assert.Equal(1, await cache.GetAsync(PartitionA));
            await WaitUntilAsync(() => cache.Get(PartitionA) == 3);
        }

        [Fact]
        public async Task GivenBackgroundRefresh_WhenTheFirstLoadFails_ThenReadsGetTheDefaultUntilALaterLoadSucceeds()
        {
            var time = new FakeTimeProvider();
            int calls = 0;
            var cache = new TestPartitionCache<string>(
                (_, _, _) => ++calls == 1 ? throw new InvalidOperationException("load failed") : new ValueTask<string>("loaded"),
                TimeSpan.FromSeconds(60),
                time,
                refreshInBackground: true);

            Assert.Null(await cache.GetAsync(PartitionA));
            Assert.Null(cache.Get(PartitionA));
            Assert.Single(cache.Loads);

            time.Advance(TimeSpan.FromSeconds(60));
            Assert.Null(await cache.GetAsync(PartitionA));
            await WaitUntilAsync(() => cache.Get(PartitionA) == "loaded");
            Assert.Equal(2, cache.Loads.Count);
        }

        [Fact]
        public async Task GivenBackgroundRefreshWithALongExpiry_WhenALoadFails_ThenItIsTriedAgainAfterFiveMinutes()
        {
            var time = new FakeTimeProvider();
            int calls = 0;
            var cache = new TestPartitionCache<string>(
                (_, _, _) => ++calls == 1 ? throw new InvalidOperationException("load failed") : new ValueTask<string>("loaded"),
                TimeSpan.FromHours(1),
                time,
                refreshInBackground: true);

            Assert.Null(await cache.GetAsync(PartitionA));

            // Not before five minutes. A retry would start in the background, so give it time to show.
            time.Advance(TimeSpan.FromMinutes(4));
            Assert.Null(await cache.GetAsync(PartitionA));
            await Task.Delay(200);
            Assert.Single(cache.Loads);

            time.Advance(TimeSpan.FromMinutes(1));
            Assert.Null(await cache.GetAsync(PartitionA));
            await WaitUntilAsync(() => cache.Get(PartitionA) == "loaded");
        }

        [Fact]
        public async Task GivenBackgroundRefresh_WhenAReaderThatSawTheOldValueExpireResumesAfterARefresh_ThenTheOldValueIsNotPutBack()
        {
            var time = new PausingTimeProvider();
            int calls = 0;
            var cache = new TestPartitionCache<string>(
                (_, _, _) => ++calls switch
                {
                    1 => new ValueTask<string>("v1"),
                    2 => new ValueTask<string>("v2"),
                    _ => throw new InvalidOperationException("refresh failed"),
                },
                TimeSpan.FromSeconds(60),
                time,
                refreshInBackground: true);

            Assert.Equal("v1", await cache.GetAsync(PartitionA));
            time.Advance(TimeSpan.FromSeconds(60));

            // The late reader stops while checking whether v1 expired; meanwhile another reader's refresh loads v2.
            Task<string> lateRead = time.ReadWithPause(() => cache.Get(PartitionA));
            await time.Paused.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("v1", await cache.GetAsync(PartitionA));
            await WaitUntilAsync(() => cache.Get(PartitionA) == "v2");
            await Task.Delay(200);

            time.Resume();
            await lateRead.WaitAsync(TimeSpan.FromSeconds(5));

            // A load started by the late reader would fail and restore v1. A load would start in the background, so give it time to show.
            await Task.Delay(200);
            Assert.Equal("v2", await cache.GetAsync(PartitionA));
            Assert.Equal(2, cache.Loads.Count);
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!condition())
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        private static IPartitionInfo CreatePartition(string id)
        {
            IPartitionInfo partition = Substitute.For<IPartitionInfo>();
            partition.Id.Returns(id);
            return partition;
        }

        private sealed class SignalingLogger : ILogger
        {
            private readonly TaskCompletionSource _logged = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Logged => _logged.Task;

            public IDisposable BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
                _logged.TrySetResult();
        }

        // Pauses the first clock read on the thread running ReadWithPause, until Resume is called.
        private sealed class PausingTimeProvider : FakeTimeProvider
        {
            private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly ManualResetEventSlim _resume = new();
            private int _pausedThreadId = -1;

            public Task Paused => _paused.Task;

            public override DateTimeOffset GetUtcNow()
            {
                if (Interlocked.CompareExchange(ref _pausedThreadId, -1, Environment.CurrentManagedThreadId) == Environment.CurrentManagedThreadId)
                {
                    _paused.TrySetResult();
                    _resume.Wait(TimeSpan.FromSeconds(10));
                }

                return base.GetUtcNow();
            }

            public Task<T> ReadWithPause<T>(Func<T> read)
            {
                var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                var thread = new Thread(() =>
                {
                    Volatile.Write(ref _pausedThreadId, Environment.CurrentManagedThreadId);
                    result.SetResult(read());
                });
                thread.Start();
                return result.Task;
            }

            public void Resume() => _resume.Set();
        }
    }
}
