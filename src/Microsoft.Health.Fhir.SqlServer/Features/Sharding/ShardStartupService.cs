// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
        private readonly ILogger<ShardStartupService> _logger;

        public ShardStartupService(
            ShardSchemaOrchestrator schemaOrchestrator,
            CatalogShardMap shardMap,
            ShardDictionarySynchronizer dictionaries,
            ShardReadiness readiness,
            SqlServerFhirModel model,
            ILogger<ShardStartupService> logger)
        {
            EnsureArg.IsNotNull(model, nameof(model));
            _schemaOrchestrator = EnsureArg.IsNotNull(schemaOrchestrator, nameof(schemaOrchestrator));
            _shardMap = EnsureArg.IsNotNull(shardMap, nameof(shardMap));
            _dictionaries = EnsureArg.IsNotNull(dictionaries, nameof(dictionaries));
            _readiness = EnsureArg.IsNotNull(readiness, nameof(readiness));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));

            // New system and quantity code ids are copied to every shard before the catalog model caches them.
            model.StringIdResolvedFromDatabase = _dictionaries.PushStringId;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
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
    }
}
