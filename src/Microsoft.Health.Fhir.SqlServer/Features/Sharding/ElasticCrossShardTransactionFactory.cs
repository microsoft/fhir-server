// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Transactions;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.SqlServer;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Starts <see cref="ElasticCrossShardTransaction"/>s over the catalog and shard databases.
    /// </summary>
    internal sealed class ElasticCrossShardTransactionFactory : ICrossShardTransactionFactory
    {
        private static int _distributedTransactionsEnabled;

        private readonly IShardContextProvider _shards;
        private readonly ISqlConnectionBuilder _catalogConnectionBuilder;
        private readonly TimeSpan _timeout;
        private readonly ILogger<ElasticCrossShardTransaction> _logger;

        public ElasticCrossShardTransactionFactory(
            IShardContextProvider shards,
            ISqlConnectionBuilder catalogConnectionBuilder,
            IOptions<ShardingConfiguration> configuration,
            ILogger<ElasticCrossShardTransaction> logger)
        {
            _shards = EnsureArg.IsNotNull(shards, nameof(shards));
            _catalogConnectionBuilder = EnsureArg.IsNotNull(catalogConnectionBuilder, nameof(catalogConnectionBuilder));
            _timeout = TimeSpan.FromSeconds(EnsureArg.IsNotNull(configuration?.Value, nameof(configuration)).CrossShardTransactionTimeoutSeconds);
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
            EnableDistributedTransactions(_logger);
        }

        public ICrossShardTransaction Begin()
            => new ElasticCrossShardTransaction(
                shardId => shardId == ShardStoreProvider.CatalogShardId ? _catalogConnectionBuilder : _shards.GetShard(shardId).ConnectionBuilder,
                _timeout,
                _logger);

        // .NET promotes a transaction to a distributed one only when this is set. It can be set once per process, before any
        // distributed transaction starts.
        private static void EnableDistributedTransactions(ILogger logger)
        {
            if (!OperatingSystem.IsWindows() || Interlocked.Exchange(ref _distributedTransactionsEnabled, 1) == 1)
            {
                return;
            }

            try
            {
                TransactionManager.ImplicitDistributedTransactions = true;
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning(ex, "Could not enable distributed transactions.");
            }
        }
    }
}
