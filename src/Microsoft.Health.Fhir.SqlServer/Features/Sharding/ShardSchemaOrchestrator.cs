// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Medallion.Threading.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Schema.Manager;
using Microsoft.Health.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Brings every existing shard database to the current schema version. It never creates databases.
    /// </summary>
    internal sealed class ShardSchemaOrchestrator
    {
        internal const string SchemaUpgradeLockName = "FhirShardSchemaUpgrade";

        private static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(30);

        private readonly IShardContextProvider _shards;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<ShardSchemaOrchestrator> _logger;

        public ShardSchemaOrchestrator(IShardContextProvider shards, ILoggerFactory loggerFactory)
        {
            _shards = EnsureArg.IsNotNull(shards, nameof(shards));
            _loggerFactory = EnsureArg.IsNotNull(loggerFactory, nameof(loggerFactory));
            _logger = loggerFactory.CreateLogger<ShardSchemaOrchestrator>();
        }

        /// <summary>
        /// Upgrades (when <c>SqlServer:Initialize</c> is set) or verifies every shard schema, in parallel.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task.</returns>
        public Task EnsureSchemasAsync(CancellationToken cancellationToken)
            => Task.WhenAll(_shards.Shards.Select(shard => EnsureSchemaAsync(shard, cancellationToken)));

        private async Task EnsureSchemaAsync(ShardContext shard, CancellationToken cancellationToken)
        {
            using var transactionHandler = new SqlTransactionHandler();
            SqlConnectionWrapperFactory wrapperFactory = shard.CreateConnectionWrapperFactory(transactionHandler);
            var schemaStore = new SchemaManagerDataStore(wrapperFactory, shard.Configuration, _loggerFactory.CreateLogger<SchemaManagerDataStore>());

            if (!shard.Configuration.Value.Initialize)
            {
                await VerifyAsync(shard, schemaStore, cancellationToken);
                return;
            }

            await using SqlConnection lockConnection = await shard.ConnectionBuilder.GetSqlConnectionAsync(cancellationToken: cancellationToken);
            await lockConnection.OpenAsync(cancellationToken);
            var upgradeLock = new SqlDistributedLock(SchemaUpgradeLockName, lockConnection);
            await using SqlDistributedLockHandle handle = await upgradeLock.AcquireAsync(LockTimeout, cancellationToken);

            var runner = new SchemaUpgradeRunner(
                new ScriptProvider<SchemaVersion>(),
                new BaseScriptProvider(),
                _loggerFactory.CreateLogger<SchemaUpgradeRunner>(),
                wrapperFactory,
                schemaStore);

            if (!await schemaStore.BaseSchemaExistsAsync(cancellationToken))
            {
                _logger.LogInformation("Applying the base schema to shard {ShardId}.", shard.Id);
                await runner.ApplyBaseSchemaAsync(cancellationToken);
            }

            int current = await schemaStore.GetCurrentSchemaVersionAsync(cancellationToken);
            if (current == 0)
            {
                _logger.LogInformation("Applying the full schema {Version} to shard {ShardId}.", SchemaVersionConstants.Max, shard.Id);
                await runner.ApplySchemaAsync(SchemaVersionConstants.Max, applyFullSchemaSnapshot: true, cancellationToken);
            }
            else
            {
                for (int version = current + 1; version <= SchemaVersionConstants.Max; version++)
                {
                    _logger.LogInformation("Upgrading shard {ShardId} to schema {Version}.", shard.Id, version);
                    await runner.ApplySchemaAsync(version, applyFullSchemaSnapshot: false, cancellationToken);
                }
            }

            await VerifyAsync(shard, schemaStore, cancellationToken);
        }

        private async Task VerifyAsync(ShardContext shard, SchemaManagerDataStore schemaStore, CancellationToken cancellationToken)
        {
            int version = await schemaStore.GetCurrentSchemaVersionAsync(cancellationToken);
            if (version < SchemaVersionConstants.Sharding)
            {
                throw new InvalidOperationException(
                    $"Shard {shard.Id} is at schema version {version}; sharding needs {SchemaVersionConstants.Sharding} or later. Set SqlServer:Initialize to upgrade it.");
            }

            _logger.LogInformation("Shard {ShardId} is at schema version {Version}.", shard.Id, version);
        }
    }
}
