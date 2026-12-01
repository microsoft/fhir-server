// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Features.Watchdogs;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Runs the per-database watchdogs on every shard (ADR 2611 section 2). Each shard has its own leases, in its own
    /// <c>dbo.WatchdogLeases</c>, so one instance per shard does the work. The catalog keeps its own watchdogs, and the
    /// watchdogs that act on the logical store (job monitor, expired-resource cleanup, geo-replication lag) run only there.
    /// </summary>
    internal sealed class ShardWatchdogs : IDisposable
    {
        private const int OrphanCleanupBatchSize = 1000;

        private readonly IShardContextProvider _shards;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<ShardWatchdogs> _logger;
        private readonly ILogger<TransactionWatchdog> _transactionLogger;
        private readonly ILogger<InvisibleHistoryCleanupWatchdog> _historyLogger;
        private readonly ILogger<CleanupEventLogWatchdog> _eventLogLogger;
        private readonly ILogger<DefragWatchdog> _defragLogger;
        private readonly ILogger<SqlQueueClient> _queueLogger;
        private readonly ILogger<OrphanCleanupWatchdog> _orphanLogger;
        private readonly List<IDisposable> _scopes = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="ShardWatchdogs"/> class.
        /// </summary>
        public ShardWatchdogs(IShardContextProvider shards, IServiceScopeFactory scopeFactory, ILoggerFactory loggerFactory)
        {
            _shards = EnsureArg.IsNotNull(shards, nameof(shards));
            _scopeFactory = EnsureArg.IsNotNull(scopeFactory, nameof(scopeFactory));
            EnsureArg.IsNotNull(loggerFactory, nameof(loggerFactory));
            _logger = loggerFactory.CreateLogger<ShardWatchdogs>();
            _transactionLogger = loggerFactory.CreateLogger<TransactionWatchdog>();
            _historyLogger = loggerFactory.CreateLogger<InvisibleHistoryCleanupWatchdog>();
            _eventLogLogger = loggerFactory.CreateLogger<CleanupEventLogWatchdog>();
            _defragLogger = loggerFactory.CreateLogger<DefragWatchdog>();
            _queueLogger = loggerFactory.CreateLogger<SqlQueueClient>();
            _orphanLogger = loggerFactory.CreateLogger<OrphanCleanupWatchdog>();
        }

        /// <summary>
        /// Starts the watchdogs of every shard.
        /// </summary>
        /// <param name="cancellationToken">Stops the watchdogs.</param>
        /// <returns>One task per watchdog. A task ends only when the watchdog stops or fails.</returns>
        public IReadOnlyList<Task> Start(CancellationToken cancellationToken)
        {
            var tasks = new List<Task>();
            foreach (ShardContext shard in _shards.Shards)
            {
                // The scope stays open while the watchdogs run: the transaction watchdog rolls transactions forward through the shard's store.
                IServiceScope services = _scopeFactory.CreateScope();
                _scopes.Add(services);
                ShardScope shardScope = _shards.CreateScope(shard.Id, services.ServiceProvider);
                _scopes.Add(shardScope);

                using (_logger.BeginScope(new Dictionary<string, object> { ["ShardId"] = shard.Id }))
                {
                    _logger.LogInformation("Starting the watchdogs of shard {ShardId}.", shard.Id);
                    tasks.Add(new TransactionWatchdog(
                        shardScope.DataStore,
                        services.ServiceProvider.GetRequiredService<IResourceWrapperFactory>(),
                        shard.RetryService,
                        _transactionLogger).ExecuteAsync(cancellationToken));
                    tasks.Add(new InvisibleHistoryCleanupWatchdog(shard.StoreClient, shard.RetryService, _historyLogger).ExecuteAsync(cancellationToken));
                    tasks.Add(new CleanupEventLogWatchdog(shard.RetryService, _eventLogLogger).ExecuteAsync(cancellationToken));

                    // Defrag tracks its work in the queue of the database it defragments.
                    var queue = new SqlQueueClient(shard.RetryService, _queueLogger);
                    tasks.Add(new DefragWatchdog(shard.RetryService, queue, _defragLogger).ExecuteAsync(cancellationToken));

                    // Each shard sweeps the routing rows it holds, checking them against their home shards.
                    IShardStoreProvider stores = services.ServiceProvider.GetRequiredService<IShardStoreProvider>();
                    ShardingConfiguration configuration = services.ServiceProvider.GetRequiredService<IOptions<ShardingConfiguration>>().Value;
                    var sweeper = new ShardOrphanSweeper(
                        stores.GetShard(shard.Id),
                        stores.GetShard,
                        services.ServiceProvider.GetRequiredService<IShardMap>(),
                        configuration.OrphanCleanupGracePeriodSeconds,
                        OrphanCleanupBatchSize,
                        configuration.OrphanCleanupScanLimit,
                        services.ServiceProvider.GetRequiredService<ShardingMetrics>(),
                        _orphanLogger);
                    tasks.Add(new OrphanCleanupWatchdog(sweeper, shard.RetryService, _orphanLogger).ExecuteAsync(cancellationToken));
                }
            }

            return tasks;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            for (int i = _scopes.Count - 1; i >= 0; i--)
            {
                _scopes[i].Dispose();
            }

            _scopes.Clear();
        }
    }
}
