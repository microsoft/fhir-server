// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Caching;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Partitions;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Caching
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Caching)]
    public sealed class CacheInitializerTests : IDisposable
    {
        private readonly IPartitionManager _partitionManager = Substitute.For<IPartitionManager>();
        private readonly CancellationTokenSource _applicationStarted = new();
        private readonly IHostApplicationLifetime _lifetime = Substitute.For<IHostApplicationLifetime>();
        private readonly FhirRequestContextAccessor _requestContextAccessor = new();

        public CacheInitializerTests()
        {
            _lifetime.ApplicationStarted.Returns(_applicationStarted.Token);
        }

        public void Dispose() => _applicationStarted.Dispose();

        [Fact]
        public async Task GivenHostedServicesStarted_WhenTheAppHasNotStartedYet_ThenNothingIsLoaded()
        {
            _partitionManager.GetPartitions().Returns(Array.Empty<IPartitionInfo>());
            using ServiceProvider provider = BuildProvider(out FirstCache first, out _, out AppCache app);
            CacheInitializer initializer = GetInitializer(provider);

            await initializer.StartAsync(CancellationToken.None);

            Assert.Empty(first.Loads);
            Assert.Equal(0, app.Loads);
        }

        [Theory]
        [InlineData(new[] { "a", "b" }, new[] { "a", "b" })]
        [InlineData(new string[0], new string[] { null })] // partitioning off: one load with no partition
        public async Task GivenConfiguredPartitions_WhenStarted_ThenEveryPartitionCacheIsLoadedForEachAndGlobalCachesOnce(string[] partitionIds, string[] expectedPartitionIds)
        {
            IPartitionInfo[] partitions = partitionIds.Select(CreatePartition).ToArray();
            _partitionManager.GetPartitions().Returns(partitions);
            using ServiceProvider provider = BuildProvider(out FirstCache first, out SecondCache second, out AppCache app);

            await StartAsync(provider);

            Assert.Equal(expectedPartitionIds.Select(id => (id, true)), first.Loads);
            Assert.Equal(expectedPartitionIds.Select(id => (id, true)), second.Loads);
            Assert.Equal(1, app.Loads);
        }

        [Fact]
        public async Task GivenPartitions_WhenStarted_ThenEachPartitionIsLoadedUnderABackgroundRequestContextThatDoesNotLeak()
        {
            IPartitionInfo[] partitions = [CreatePartition("a"), CreatePartition("b")];
            _partitionManager.GetPartitions().Returns(partitions);
            using ServiceProvider provider = BuildProvider(out _, out SecondCache second, out _);

            await StartAsync(provider);

            Assert.Equal(["a", "b"], second.Contexts.Select(c => c.Partition.Id));
            Assert.All(second.Contexts, context => Assert.True(context.IsBackgroundTask));
            Assert.Null(_requestContextAccessor.RequestContext);
        }

        [Fact]
        public async Task GivenACacheFailsToLoad_WhenStarted_ThenItIsTriedForEveryPartitionAndTheOtherCachesStillLoad()
        {
            IPartitionInfo[] partitions = [CreatePartition("a"), CreatePartition("b")];
            _partitionManager.GetPartitions().Returns(partitions);
            using ServiceProvider provider = BuildProvider(out FirstCache first, out SecondCache second, out AppCache app, firstFails: true);

            await StartAsync(provider);

            Assert.Equal(["a", "b"], first.Loads.Select(l => l.PartitionId));
            Assert.Equal(["a", "b"], second.Loads.Select(l => l.PartitionId));
            Assert.Equal(1, app.Loads);
        }

        [Fact]
        public async Task GivenAPreloadIsStillRunning_WhenStopped_ThenItIsCancelledAndStopCompletes()
        {
            _partitionManager.GetPartitions().Returns(Array.Empty<IPartitionInfo>());
            using ServiceProvider provider = BuildProvider(out _, out _, out _, firstHangs: true);
            CacheInitializer initializer = GetInitializer(provider);
            await initializer.StartAsync(CancellationToken.None);
            await _applicationStarted.CancelAsync();

            await initializer.StopAsync(CancellationToken.None);

            Assert.True(initializer.Preloading.IsCompleted);
        }

        [Fact]
        public async Task GivenARequiredCache_WhenHostedServicesStart_ThenItIsLoadedBeforeTheAppHasStarted()
        {
            _partitionManager.GetPartitions().Returns(Array.Empty<IPartitionInfo>());
            using ServiceProvider provider = BuildProvider(out FirstCache first, out _, out AppCache app, appRequired: true);

            await GetInitializer(provider).StartAsync(CancellationToken.None);

            Assert.Equal(1, app.Loads);
            Assert.Empty(first.Loads);
        }

        [Fact]
        public async Task GivenARequiredCacheFailsToLoad_WhenHostedServicesStart_ThenStartupFails()
        {
            _partitionManager.GetPartitions().Returns(Array.Empty<IPartitionInfo>());
            using ServiceProvider provider = BuildProvider(out _, out _, out _, appRequired: true, appFails: true);

            await Assert.ThrowsAsync<InvalidOperationException>(() => GetInitializer(provider).StartAsync(CancellationToken.None));
        }

        [Fact]
        public void GivenARequiredPreloadIsPartitioned_WhenTheInitializerIsCreated_ThenItThrows()
        {
            var preload = new CachePreload(typeof(FirstCache), IsPartitioned: true, (_, _) => Task.CompletedTask, IsRequired: true);
            using ServiceProvider provider = new ServiceCollection().BuildServiceProvider();

            Assert.Throws<InvalidOperationException>(() => new CacheInitializer(
                [preload],
                _partitionManager,
                provider,
                _requestContextAccessor,
                _lifetime,
                NullLogger<CacheInitializer>.Instance));
        }

        [Fact]
        public void GivenACacheIsRegisteredTwice_WhenRegistered_ThenItIsPreloadedOnce()
        {
            var services = new ServiceCollection();
            services.AddPartitionCache<FirstCache, int>();
            services.AddPartitionCache<FirstCache, int>();
            services.AddGlobalCache<AppCache, Guid>();
            services.AddGlobalCache<AppCache, Guid>();

            Assert.Equal(2, services.Count(d => d.ServiceType == typeof(CachePreload)));
            Assert.Single(services, d => d.ServiceType == typeof(IHostedService));
        }

        [Fact]
        public void GivenTwoGlobalCachesWithTheSameValueType_WhenRegistered_ThenBothAreRegistered()
        {
            var services = new ServiceCollection();
            services.AddGlobalCache<AppCache, Guid>();
            services.AddGlobalCache<OtherAppCache, Guid>();

            Assert.Equal(2, services.Count(d => d.ServiceType == typeof(CachePreload)));
            Assert.Contains(services, d => d.ServiceType == typeof(AppCache));
            Assert.Contains(services, d => d.ServiceType == typeof(OtherAppCache));
        }

        private ServiceProvider BuildProvider(out FirstCache first, out SecondCache second, out AppCache app, bool firstFails = false, bool firstHangs = false, bool appRequired = false, bool appFails = false)
        {
            first = new FirstCache(firstFails, firstHangs);
            second = new SecondCache(() => _requestContextAccessor.RequestContext);
            app = new AppCache(appFails);

            var services = new ServiceCollection();
            services.AddSingleton(_partitionManager);
            services.AddSingleton(_lifetime);
            services.AddSingleton<RequestContextAccessor<IFhirRequestContext>>(_requestContextAccessor);
            services.AddSingleton<ILogger<CacheInitializer>>(NullLogger<CacheInitializer>.Instance);
            services.AddSingleton(first);
            services.AddSingleton(second);
            services.AddSingleton(app);
            services.AddPartitionCache<FirstCache, int>();
            services.AddPartitionCache<SecondCache, string>();
            services.AddGlobalCache<AppCache, Guid>(required: appRequired);

            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        private static CacheInitializer GetInitializer(IServiceProvider provider) =>
            provider.GetServices<IHostedService>().OfType<CacheInitializer>().Single();

        // Runs the initializer the way the host does: StartAsync, then the app-started signal, then waits for the preload.
        private async Task StartAsync(IServiceProvider provider)
        {
            CacheInitializer initializer = GetInitializer(provider);
            await initializer.StartAsync(CancellationToken.None);
            await _applicationStarted.CancelAsync();
            await initializer.Preloading;
        }

        private static IPartitionInfo CreatePartition(string id)
        {
            IPartitionInfo partition = Substitute.For<IPartitionInfo>();
            partition.Id.Returns(id);
            return partition;
        }

        private sealed class FirstCache : TestPartitionCache<int>
        {
            public FirstCache(bool fails, bool hangs = false)
                : base(async (_, _, ct) =>
                {
                    if (hangs)
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }

                    return fails ? throw new InvalidOperationException("load failed") : 1;
                })
            {
            }
        }

        private sealed class SecondCache : TestPartitionCache<string>
        {
            private readonly Func<IFhirRequestContext> _getContext;

            public SecondCache(Func<IFhirRequestContext> getContext)
                : base((_, _, _) => new ValueTask<string>("value"))
            {
                _getContext = getContext;
            }

            public ConcurrentQueue<IFhirRequestContext> Contexts { get; } = new();

            protected override ValueTask<string> GetRemoteDataAsync(IPartitionInfo partition, bool async, CancellationToken cancellationToken)
            {
                Contexts.Enqueue(_getContext());
                return base.GetRemoteDataAsync(partition, async, cancellationToken);
            }
        }

        private sealed class AppCache : GlobalCache<Guid>
        {
            private readonly bool _fails;

            public AppCache(bool fails = false)
                : base(NullLogger.Instance)
            {
                _fails = fails;
            }

            public int Loads { get; private set; }

            protected override ValueTask<Guid> GetRemoteDataAsync(bool async, CancellationToken cancellationToken)
            {
                Loads++;
                return _fails ? throw new InvalidOperationException("load failed") : new ValueTask<Guid>(Guid.NewGuid());
            }
        }

        private sealed class OtherAppCache : GlobalCache<Guid>
        {
            public OtherAppCache()
                : base(NullLogger.Instance)
            {
            }

            protected override ValueTask<Guid> GetRemoteDataAsync(bool async, CancellationToken cancellationToken) => new(Guid.NewGuid());
        }
    }
}
