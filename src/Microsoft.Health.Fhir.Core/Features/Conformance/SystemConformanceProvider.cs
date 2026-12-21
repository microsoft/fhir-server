// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Medino;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Conformance.Models;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Routing;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Validation;
using Microsoft.Health.Fhir.Core.Messages.CapabilityStatement;
using Microsoft.Health.Fhir.Core.Messages.Search;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Scoping;

namespace Microsoft.Health.Fhir.Core.Features.Conformance
{
    public sealed class SystemConformanceProvider
        : ConformanceProviderBase, IConfiguredConformanceProvider, INotificationHandler<RebuildCapabilityStatement>, INotificationHandler<SearchParametersInitializedNotification>, IAsyncDisposable
    {
#pragma warning disable CA2213 // Disposable fields should be disposed // SystemConformanceProvider is a Singleton class.
        private readonly SemaphoreSlim _defaultCapabilitySemaphore = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _metadataSemaphore = new SemaphoreSlim(1, 1);
#pragma warning restore CA2213 // Disposable fields should be disposed // SystemConformanceProvider is a Singleton class.

        private readonly TimeSpan _cacheRefreshInterval;
        private readonly TimeSpan _cacheRebuildInterval;
        private readonly TimeSpan _backgroundLoopLoggingInterval = TimeSpan.FromMinutes(10);
        private readonly CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();
        private readonly IModelInfoProvider _modelInfoProvider;
        private readonly ISearchParameterDefinitionManager _searchParameterDefinitionManager;
        private readonly IUrlResolver _urlResolver;
        private readonly RequestContextAccessor<IFhirRequestContext> _contextAccessor;
        private readonly IScopeProvider<IEnumerable<IProvideCapability>> _capabilityProviders;
        private readonly List<Action<ListedCapabilityStatement>> _configurationUpdates = new List<Action<ListedCapabilityStatement>>();
        private readonly IOptions<CoreFeatureConfiguration> _configuration;
        private readonly ISupportedProfilesStore _supportedProfiles;
        private readonly ILogger _logger;
        private readonly SearchParameterStatusManager _searchParameterStatusManager;
        private readonly object _warmupLock = new object();

        // Startup statements are snapshots; later rebuilds update _builder and invalidate only _metadata.
        // The next metadata request serializes the updated builder rather than reusing the startup snapshot.
        private ResourceElement _listedCapabilityStatement;
        private ResourceElement _backgroundJobCapabilityStatement;
        private ResourceElement _metadata;

        // Writers hold _defaultCapabilitySemaphore. Only the lock-free rebuild handler needs Volatile reads,
        // and only the adoption write that it races (clearing _warmBuilder) needs Volatile.Write.
        private ICapabilityStatementBuilder _builder;
        private ICapabilityStatementBuilder _warmBuilder;
        private Task _rebuilder;
        private Task _warmup;
        private bool _disposed;

        public SystemConformanceProvider(
            IModelInfoProvider modelInfoProvider,
            ISearchParameterDefinitionManager.SearchableSearchParameterDefinitionManagerResolver searchParameterDefinitionManagerResolver,
            IScopeProvider<IEnumerable<IProvideCapability>> capabilityProviders,
            IOptions<CoreFeatureConfiguration> configuration,
            ISupportedProfilesStore supportedProfiles,
            ILogger<SystemConformanceProvider> logger,
            IUrlResolver urlResolver,
            RequestContextAccessor<IFhirRequestContext> contextAccessor,
            SearchParameterStatusManager searchParameterStatusManager)
        {
            EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider));
            EnsureArg.IsNotNull(searchParameterDefinitionManagerResolver, nameof(searchParameterDefinitionManagerResolver));
            EnsureArg.IsNotNull(capabilityProviders, nameof(capabilityProviders));
            EnsureArg.IsNotNull(configuration, nameof(configuration));
            EnsureArg.IsNotNull(supportedProfiles, nameof(supportedProfiles));
            EnsureArg.IsNotNull(logger, nameof(logger));
            EnsureArg.IsNotNull(urlResolver, nameof(urlResolver));
            EnsureArg.IsNotNull(contextAccessor, nameof(contextAccessor));
            EnsureArg.IsNotNull(searchParameterStatusManager, nameof(searchParameterStatusManager));

            _modelInfoProvider = modelInfoProvider;
            _searchParameterDefinitionManager = searchParameterDefinitionManagerResolver();
            _capabilityProviders = capabilityProviders;
            _configuration = configuration;
            _supportedProfiles = supportedProfiles;
            _logger = logger;
            _disposed = false;
            _urlResolver = urlResolver;
            _contextAccessor = contextAccessor;
            _searchParameterStatusManager = searchParameterStatusManager;

            _cacheRebuildInterval = TimeSpan.FromSeconds(_configuration.Value.SystemConformanceProviderRebuildIntervalSeconds);
            _cacheRefreshInterval = TimeSpan.FromSeconds(_configuration.Value.SystemConformanceProviderRefreshIntervalSeconds);

            LogVersioningPolicyConfiguration();
        }

        public override async Task<ResourceElement> GetCapabilityStatementOnStartup(CancellationToken cancellationToken = default(CancellationToken))
        {
            if (_disposed)
            {
                _logger.LogError("SystemConformanceProvider is already disposed.");
            }

            if (_listedCapabilityStatement == null)
            {
                var cacheResult = true;
                if (IsBackgroundJob())
                {
                    if (_backgroundJobCapabilityStatement != null)
                    {
                        return _backgroundJobCapabilityStatement;
                    }
                }

                _logger.LogInformation("SystemConformanceProvider: Initializing new Capability Statement.");

                await _defaultCapabilitySemaphore.WaitAsync(cancellationToken);

                try
                {
                    if (_listedCapabilityStatement == null)
                    {
                        // Background jobs don't have functioning _urlResolvers, so we have to use a stand in. This value won't be cached for general use so that customers won't see it.
                        Uri metadataUrl;
                        if (IsBackgroundJob())
                        {
                            metadataUrl = new Uri("/metadata", UriKind.Relative);
                            cacheResult = false;
                        }
                        else
                        {
                            metadataUrl = _urlResolver.ResolveMetadataUrl(false);
                        }

                        Func<IProvideCapability, bool> includeProvider = _ => true;
                        if (cacheResult && _warmBuilder != null)
                        {
                            // Reserve the warm builder for a request with a real URL; background jobs must leave it available.
                            // Its request-independent providers have already run and must not run again on this builder.
                            _logger.LogInformation("SystemConformanceProvider: Completing pre-built Capability Statement with request-dependent providers.");
                            _builder = _warmBuilder;

                            // Pairs with the read order in HandleAsync(RebuildCapabilityStatement): _builder is set before _warmBuilder is cleared.
                            Volatile.Write(ref _warmBuilder, null);
                            _builder.Apply(statement => statement.Url = metadataUrl);
                            includeProvider = provider => provider is IProvideRequestDependentCapability;
                        }
                        else
                        {
                            _builder = CapabilityStatementBuilder.Create(_modelInfoProvider, _searchParameterDefinitionManager, _configuration, _supportedProfiles, metadataUrl, _searchParameterStatusManager);
                        }

                        if (!await RunProvidersAsync(_builder, includeProvider, cancellationToken))
                        {
                            // RunProvidersAsync returns false only for background jobs; foreground requests rethrow.
                            // Don't cache the partial statement, but it is still accurate enough for the job.
                            cacheResult = false;
                        }

                        // Optional overrides must follow all providers, including those deferred until this request.
                        foreach (Action<ListedCapabilityStatement> postConfiguration in _configurationUpdates)
                        {
                            _builder.Apply(statement => postConfiguration(statement));
                        }

                        if (cacheResult)
                        {
                            _listedCapabilityStatement = _builder.Build().ToResourceElement();
                            _backgroundJobCapabilityStatement = _listedCapabilityStatement;

                            _rebuilder = Task.Run(BackgroudLoop, CancellationToken.None);
                        }
                        else
                        {
                            _backgroundJobCapabilityStatement = _builder.Build().ToResourceElement();
                            return _backgroundJobCapabilityStatement;
                        }
                    }
                }
                finally
                {
                    _configurationUpdates.Clear();
                    _defaultCapabilitySemaphore.Release();
                }
            }

            return _listedCapabilityStatement;
        }

        public bool IsBackgroundJob()
        {
            return _contextAccessor.RequestContext.IsBackgroundTask;
        }

        /// <summary>
        /// Starts building the request-independent part of the CapabilityStatement once search parameters are initialized,
        /// so the first request only has to run the request-dependent providers.
        /// </summary>
        /// <param name="notification">The notification that search parameters are initialized.</param>
        /// <param name="cancellationToken">Not used; warmup stops when this provider is disposed.</param>
        /// <returns>A completed task. Warmup continues in the background.</returns>
        public Task HandleAsync(SearchParametersInitializedNotification notification, CancellationToken cancellationToken)
        {
            // DisposeAsync cancels before reading _warmup under this lock, so a warmup can't start after it.
            lock (_warmupLock)
            {
                if (_warmup == null && !_cancellationTokenSource.IsCancellationRequested)
                {
                    _warmup = Task.Run(WarmUpAsync, CancellationToken.None);
                }
            }

            return Task.CompletedTask;
        }

        internal async Task WarmUpAsync()
        {
            try
            {
                // The background context also makes RunProvidersAsync return false on a provider failure instead of throwing.
                _contextAccessor.RequestContext = CreateBackgroundRequestContext(nameof(WarmUpAsync));
                Stopwatch watch = Stopwatch.StartNew();

                // The shared startup lock keeps request-time construction from racing warmup.
                await _defaultCapabilitySemaphore.WaitAsync(_cancellationTokenSource.Token);
                try
                {
                    if (_listedCapabilityStatement != null || _warmBuilder != null)
                    {
                        return;
                    }

                    _logger.LogInformation("SystemConformanceProvider: Pre-building Capability Statement.");

                    ICapabilityStatementBuilder builder = CapabilityStatementBuilder.Create(_modelInfoProvider, _searchParameterDefinitionManager, _configuration, _supportedProfiles, new Uri("/metadata", UriKind.Relative), _searchParameterStatusManager);

                    // Publish before the providers run so rebuild notifications during warmup reach this builder.
                    // Requests can't adopt it early: adoption needs the semaphore this method holds.
                    _warmBuilder = builder;
                    bool succeeded = false;
                    try
                    {
                        succeeded = await RunProvidersAsync(builder, provider => provider is not IProvideRequestDependentCapability, _cancellationTokenSource.Token);
                    }
                    finally
                    {
                        if (!succeeded)
                        {
                            _warmBuilder = null;
                        }
                    }

                    if (succeeded)
                    {
                        _logger.LogInformation("SystemConformanceProvider: Pre-built Capability Statement. Elapsed time {ElapsedTime}.", watch.Elapsed);
                    }
                    else
                    {
                        _logger.LogError("SystemConformanceProvider: Discarded pre-built Capability Statement after a provider failed. The first request will build it.");
                    }
                }
                finally
                {
                    _defaultCapabilitySemaphore.Release();
                }
            }
            catch (OperationCanceledException) when (_cancellationTokenSource.IsCancellationRequested)
            {
                _logger.LogInformation("SystemConformanceProvider: Pre-building Capability Statement was canceled.");
            }
            catch (Exception e)
            {
                _logger.LogError(e, "SystemConformanceProvider: Failed to pre-build Capability Statement. The first request will build it.");
            }
        }

        public async Task BackgroudLoop()
        {
            // Set a dedicated request context for the background loop so that downstream services
            // (e.g., CosmosResponseProcessor) don't write to a stale HTTP request's response headers.
            _contextAccessor.RequestContext = CreateBackgroundRequestContext(nameof(BackgroudLoop));

            Stopwatch loggingTimer = Stopwatch.StartNew();
            while (!_cancellationTokenSource.IsCancellationRequested)
            {
                Stopwatch rebuildMetadataStopWatch = Stopwatch.StartNew();
                while (rebuildMetadataStopWatch.Elapsed < _cacheRebuildInterval)
                {
                    if (_builder != null && _builder.IsSyncProfilesRequested())
                    {
                        _logger.LogInformation("SystemConformanceProvider sync is requested.");
                        break;
                    }

                    await Task.Delay(_cacheRefreshInterval, _cancellationTokenSource.Token);

                    if (_disposed)
                    {
                        _logger.LogError("SystemConformanceProvider is already disposed. SystemConformanceProvider's BackgroudLoop is completed.");
                        return;
                    }

                    if (_cancellationTokenSource.IsCancellationRequested)
                    {
                        _logger.LogInformation("SystemConformanceProvider's BackgroudLoop is canceled.");
                        return;
                    }

                    if (loggingTimer.Elapsed >= _backgroundLoopLoggingInterval)
                    {
                        _logger.LogInformation("SystemConformanceProvider's BackgroudLoop is active and running.");
                        loggingTimer.Restart();
                    }
                }

                try
                {
                    // If the sync profile is requested or the rebuild interval has elapsed, then we will rebuild the capability statement and update in-memory metadata.
                    if (_builder != null)
                    {
                        // Update search params.
                        _builder.SyncSearchParameters();

                        // Update supported profiles.
                        await _builder.SyncProfilesAsync(_cancellationTokenSource.Token);

                        // Update instantiates capabilities.
                        await UpdateInstantiatesCapabilitiesAsync(_cancellationTokenSource.Token);
                    }
                }
                catch (Exception e)
                {
                    // Do not let exceptions escape the background loop.
                    _logger.LogError(e, "SystemConformanceProvider: Unexpected error during background capability statement rebuild.");
                }

                // Invalidate the serialized response, not the startup snapshot or the populated builder.
                // GetMetadata will serialize the builder again on the next cache miss.
                await (_metadataSemaphore?.WaitAsync(_cancellationTokenSource.Token) ?? Task.CompletedTask);
                try
                {
                    _metadata = null;
                }
                finally
                {
                    _metadataSemaphore?.Release();
                }
            }
        }

        public void ConfigureOptionalCapabilities(Action<ListedCapabilityStatement> builder)
        {
            EnsureArg.IsNotNull(builder, nameof(builder));

            if (_listedCapabilityStatement != null)
            {
                throw new InvalidOperationException("Post capability configuration changes can no longer be applied.");
            }

            _configurationUpdates.Add(builder);
        }

        public async ValueTask DisposeAsync()
        {
            _logger.LogInformation("SystemConformanceProvider: DisposeAsync invoked.");

            if (_disposed)
            {
                _logger.LogInformation("SystemConformanceProvider: Instance is already disposed.");
                return;
            }

            if (!_cancellationTokenSource.IsCancellationRequested)
            {
                await _cancellationTokenSource.CancelAsync();
            }

            if (_rebuilder != null)
            {
                try
                {
                    await _rebuilder;
                }
                catch (OperationCanceledException)
                {
                    _logger.LogInformation("DisposeAsync detected OperationCanceledException while awaiting background loop. Exiting cleanly.");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unexpected error while disposing SystemConformanceProvider.");
                }
            }

            Task warmup;
            lock (_warmupLock)
            {
                warmup = _warmup;
            }

            if (warmup != null)
            {
                // Warmup still uses the cancellation source, so it must finish before the source is disposed.
                await warmup;
            }

            _cancellationTokenSource.Dispose();
            _rebuilder = null;
            _warmup = null;

            // Stopped disposing '_defaultCapabilitySemaphore' to validate a null reference in prod.
            // Stopped disposing '_metadataSemaphore' to validate a null reference in prod.

            _disposed = true;

            _logger.LogInformation("SystemConformanceProvider: DisposeAsync completed.");
        }

        public async Task HandleAsync(RebuildCapabilityStatement notification, CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                _logger.LogError("SystemConformanceProvider is already disposed.");
            }

            EnsureArg.IsNotNull(notification, nameof(notification));

            _logger.LogInformation("SystemConformanceProvider: Rebuild capability statement notification handled");

            // A background job can create _builder while _warmBuilder is still waiting for the first request,
            // so update both; otherwise the request that adopts _warmBuilder would publish a stale statement.
            // Read _warmBuilder first: adoption sets _builder before clearing _warmBuilder, so a concurrent adoption can't hide both.
            ICapabilityStatementBuilder warmBuilder = Volatile.Read(ref _warmBuilder);
            ICapabilityStatementBuilder currentBuilder = Volatile.Read(ref _builder);
            foreach (ICapabilityStatementBuilder builder in new[] { warmBuilder, currentBuilder }.Where(b => b != null).Distinct())
            {
                switch (notification.Part)
                {
                    case RebuildPart.SearchParameter:
                        // Update search params;
                        builder.SyncSearchParameters();
                        break;

                    case RebuildPart.Profiles:
                        // Update supported profiles;
                        await builder.SyncProfilesAsync(cancellationToken, disableCacheRefresh: true);
                        break;
                }
            }

            await (_metadataSemaphore?.WaitAsync(cancellationToken) ?? Task.CompletedTask);
            try
            {
                _metadata = null;
            }
            finally
            {
                _metadataSemaphore?.Release();
            }
        }

        public override async Task<ResourceElement> GetMetadata(CancellationToken cancellationToken = default)
        {
            if (_disposed)
            {
                _logger.LogError("SystemConformanceProvider is already disposed.");
            }

            // There is a chance that the BackgroundLoop handler sets _metadata to null between when it is checked and returned, so the value is stored in a local variable.
            ResourceElement metadata;
            if ((metadata = _metadata) != null)
            {
                return metadata;
            }

            _ = await GetCapabilityStatementOnStartup(cancellationToken);

            // The semaphore is only used for building the metadata because claiming it before the GetCapabilityStatementOnStartup was leading to deadlocks where the creation
            // of metadata could trigger a rebuild. The rebuild handler had to wait on the metadata semaphore, which wouldn't be released until the metadata could be built.
            // But the metadata builder was waiting on the rebuild handler.
            await (_metadataSemaphore?.WaitAsync(cancellationToken) ?? Task.CompletedTask);
            try
            {
                _metadata = _builder.Build().ToResourceElement();
                return _metadata;
            }
            finally
            {
                _metadataSemaphore?.Release();
            }
        }

        private static FhirRequestContext CreateBackgroundRequestContext(string method)
        {
            return new FhirRequestContext(
                method: method,
                uriString: "https://localhost/system/capability-rebuild",
                baseUriString: "https://localhost/",
                correlationId: Guid.NewGuid().ToString(),
                requestHeaders: new Dictionary<string, StringValues>(),
                responseHeaders: new Dictionary<string, StringValues>())
            {
                IsBackgroundTask = true,
            };
        }

        private async Task<bool> RunProvidersAsync(ICapabilityStatementBuilder builder, Func<IProvideCapability, bool> includeProvider, CancellationToken cancellationToken)
        {
            bool succeeded = true;
            using (IScoped<IEnumerable<IProvideCapability>> providerFactory = _capabilityProviders.Invoke())
            {
                foreach (IProvideCapability provider in providerFactory.Value.Where(includeProvider).ToList())
                {
                    Stopwatch watch = Stopwatch.StartNew();

                    // Cancellation isn't a provider failure: the catch filter lets it propagate so the remaining providers don't run.
                    try
                    {
                        _logger.LogInformation("SystemConformanceProvider: Building Capability Statement. Provider '{ProviderName}'.", provider.ToString());
                        await provider.BuildAsync(builder, cancellationToken);
                    }
                    catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        if (IsBackgroundJob())
                        {
                            _logger.LogWarning(e, "SystemConformanceProvider: Failed running '{ProviderName}' when building a Capability Statement in a background job.", provider.ToString());
                            succeeded = false;
                        }
                        else
                        {
                            _logger.LogError(e, "SystemConformanceProvider: Failed running '{ProviderName}' when building a new CapabilityStatement.", provider.ToString());
                            throw;
                        }
                    }
                    finally
                    {
                        _logger.LogInformation("SystemConformanceProvider: Building Capability Statement. Provider '{ProviderName}' completed. Elapsed time {ElapsedTime}.", provider.ToString(), watch.Elapsed);
                    }
                }
            }

            return succeeded;
        }

        private void LogVersioningPolicyConfiguration()
        {
            if (!string.IsNullOrEmpty(_configuration.Value.Versioning.Default) || _configuration.Value.Versioning.ResourceTypeOverrides.Any())
            {
                StringBuilder versioning = new StringBuilder();
                versioning.AppendLine($"Default version is: '{_configuration.Value.Versioning.Default ?? "(default)"}'.");

                foreach (var resourceTypeVersioning in _configuration.Value.Versioning.ResourceTypeOverrides)
                {
                    versioning.AppendLine($"'{resourceTypeVersioning.Key}' version overridden to: '{resourceTypeVersioning.Value}'.");
                }

                _logger.LogInformation(versioning.ToString());
            }
        }

        private async Task UpdateInstantiatesCapabilitiesAsync(CancellationToken cancellationToken = default)
        {
            if (_builder != null)
            {
                using (IScoped<IEnumerable<IProvideCapability>> providerFactory = _capabilityProviders.Invoke())
                {
                    var provider = providerFactory.Value?.Where(x => x is InstantiatesCapabilityProvider).SingleOrDefault();
                    if (provider != null)
                    {
                        try
                        {
                            _logger.LogInformation("SystemConformanceProvider: Updating instantiates capabilities.");
                            await provider.BuildAsync(_builder, cancellationToken);
                        }
                        catch (Exception e)
                        {
                            _logger.LogError(e, "SystemConformanceProvider: Failed running '{ProviderName}' when updating instantiates capabilities.", provider.ToString());
                            throw;
                        }
                    }
                }
            }
        }
    }
}
