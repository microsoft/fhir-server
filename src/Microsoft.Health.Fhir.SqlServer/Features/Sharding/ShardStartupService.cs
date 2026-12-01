// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Medino;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Messages.CapabilityStatement;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Readies sharding in the background: shard schemas, then (after the catalog model is initialized) the shard map and dictionaries.
    /// Startup isn't blocked; sharded requests wait on <see cref="ShardReadiness"/>.
    /// </summary>
    internal sealed class ShardStartupService : BackgroundService
    {
        private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(1);

        private readonly ShardSchemaOrchestrator _schemaOrchestrator;
#pragma warning disable CA2213 // The shard map is a DI singleton; the container owns its lifetime.
        private readonly CatalogShardMap _shardMap;
#pragma warning restore CA2213
        private readonly ShardDictionarySynchronizer _dictionaries;
        private readonly ShardReadiness _readiness;
        private readonly ShardingConfiguration _configuration;
        private readonly IMediator _mediator;
        private readonly RequestContextAccessor<IFhirRequestContext> _contextAccessor;
        private readonly ILogger<ShardStartupService> _logger;

        public ShardStartupService(
            ShardSchemaOrchestrator schemaOrchestrator,
            CatalogShardMap shardMap,
            ShardDictionarySynchronizer dictionaries,
            ShardReadiness readiness,
            SqlServerFhirModel model,
            IOptions<ShardingConfiguration> configuration,
            IMediator mediator,
            RequestContextAccessor<IFhirRequestContext> contextAccessor,
            ILogger<ShardStartupService> logger)
        {
            _mediator = EnsureArg.IsNotNull(mediator, nameof(mediator));
            _contextAccessor = EnsureArg.IsNotNull(contextAccessor, nameof(contextAccessor));
            EnsureArg.IsNotNull(model, nameof(model));
            _schemaOrchestrator = EnsureArg.IsNotNull(schemaOrchestrator, nameof(schemaOrchestrator));
            _shardMap = EnsureArg.IsNotNull(shardMap, nameof(shardMap));
            _dictionaries = EnsureArg.IsNotNull(dictionaries, nameof(dictionaries));
            _readiness = EnsureArg.IsNotNull(readiness, nameof(readiness));
            _configuration = EnsureArg.IsNotNull(configuration?.Value, nameof(configuration));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));

            // New system and quantity code ids are copied to every shard before the catalog model caches them.
            model.StringIdResolvedFromDatabase = _dictionaries.PushStringId;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (_configuration.DisabledOperations.Count > 0)
            {
                _logger.LogWarning("Sharded mode doesn't support these operations yet, so they are turned off: {Operations}.", string.Join(", ", _configuration.DisabledOperations));
            }

            TimeSpan delay = TimeSpan.FromSeconds(5);
            bool schemasReady = false;

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (!schemasReady)
                    {
                        await _schemaOrchestrator.EnsureSchemasAsync(stoppingToken);
                        schemasReady = true;
                    }

                    await _readiness.CatalogInitialized.WaitAsync(stoppingToken);
                    await _shardMap.InitializeAsync(stoppingToken);
                    await _dictionaries.SyncAllAsync(stoppingToken);

                    _readiness.SetReady();
                    _logger.LogInformation("Sharding is ready (shard map version {Version}).", _shardMap.Current?.MapVersion);

                    await RefreshCapabilityStatementAsync(_mediator, _contextAccessor, _logger, stoppingToken);
                    return;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Sharding startup failed; retrying in {Delay}.", delay);
                }

                try
                {
                    await Task.Delay(delay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
            }
        }

        /// <summary>
        /// A capability statement built before sharding was ready couldn't search stored profiles, so it may lack the
        /// profiles and implementation guides it instantiates. Rebuild those parts now rather than at the next periodic rebuild.
        /// </summary>
        internal static async Task RefreshCapabilityStatementAsync(
            IMediator mediator,
            RequestContextAccessor<IFhirRequestContext> contextAccessor,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            try
            {
                contextAccessor.RequestContext = new FhirRequestContext(
                    method: nameof(RefreshCapabilityStatementAsync),
                    uriString: "https://localhost/system/capability-rebuild",
                    baseUriString: "https://localhost/",
                    correlationId: Guid.NewGuid().ToString(),
                    requestHeaders: new Dictionary<string, StringValues>(),
                    responseHeaders: new Dictionary<string, StringValues>())
                {
                    IsBackgroundTask = true,
                };

                await mediator.PublishAsync(new RebuildCapabilityStatement(RebuildPart.Instantiates), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Failed to refresh the capability statement after sharding became ready.");
            }
        }
    }
}
