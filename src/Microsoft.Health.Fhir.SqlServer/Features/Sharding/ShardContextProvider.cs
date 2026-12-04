// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Schema;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Builds one <see cref="ShardContext"/> per configured shard, cloning the catalog's SQL settings with the shard's connection string.
    /// </summary>
    internal sealed class ShardContextProvider : IShardContextProvider
    {
        private readonly Dictionary<short, ShardContext> _shardsById;

        /// <summary>
        /// Initializes a new instance of the <see cref="ShardContextProvider"/> class.
        /// </summary>
        public ShardContextProvider(
            IOptions<ShardingConfiguration> shardingConfiguration,
            IOptions<SqlServerDataStoreConfiguration> catalogConfiguration,
            SqlRetryLogicBaseProvider retryLogicProvider,
            IOptions<SqlRetryServiceOptions> retryServiceOptions,
            SqlRetryServiceDelegateOptions retryServiceDelegateOptions,
            IOptions<CoreFeatureConfiguration> coreFeatureConfiguration,
            SchemaInformation schemaInformation,
            ILoggerFactory loggerFactory)
        {
            EnsureArg.IsNotNull(shardingConfiguration?.Value, nameof(shardingConfiguration));
            EnsureArg.IsNotNull(catalogConfiguration?.Value, nameof(catalogConfiguration));
            EnsureArg.IsNotNull(retryLogicProvider, nameof(retryLogicProvider));
            EnsureArg.IsNotNull(retryServiceOptions, nameof(retryServiceOptions));
            EnsureArg.IsNotNull(retryServiceDelegateOptions, nameof(retryServiceDelegateOptions));
            EnsureArg.IsNotNull(coreFeatureConfiguration, nameof(coreFeatureConfiguration));
            EnsureArg.IsNotNull(schemaInformation, nameof(schemaInformation));
            EnsureArg.IsNotNull(loggerFactory, nameof(loggerFactory));

            IReadOnlyList<ShardConfiguration> ordered = shardingConfiguration.Value.OrderShardsById();
            var shards = new List<ShardContext>(ordered.Count);
            for (int ordinal = 0; ordinal < ordered.Count; ordinal++)
            {
                ShardConfiguration shard = ordered[ordinal];
                IOptions<SqlServerDataStoreConfiguration> options = Options.Create(CloneForShard(catalogConfiguration.Value, shard.ConnectionString, shardingConfiguration.Value.ShardMaxPoolSize));
                var connectionBuilder = new DefaultSqlConnectionBuilder(options, retryLogicProvider);
                var retryService = new SqlRetryService(connectionBuilder, options, retryServiceOptions, retryServiceDelegateOptions, coreFeatureConfiguration);
                var storeClient = new SqlStoreClient(retryService, loggerFactory.CreateLogger<SqlStoreClient>(), schemaInformation);
                shards.Add(new ShardContext(shard.Id, ordinal, options, connectionBuilder, retryLogicProvider, retryService, storeClient));
            }

            Shards = shards;
            _shardsById = shards.ToDictionary(s => s.Id);
        }

        /// <inheritdoc />
        public IReadOnlyList<ShardContext> Shards { get; }

        /// <inheritdoc />
        public ShardContext GetShard(short shardId)
        {
            if (!_shardsById.TryGetValue(shardId, out ShardContext shard))
            {
                throw new InvalidOperationException($"Shard {shardId} isn't configured.");
            }

            return shard;
        }

        /// <inheritdoc />
        public ShardScope CreateScope(short shardId, IServiceProvider services) => new(GetShard(shardId), services);

        /// <summary>
        /// Copies the catalog's SQL settings for a shard. Shard databases are never created by the server.
        /// </summary>
        /// <param name="source">The catalog settings.</param>
        /// <param name="connectionString">The shard connection string.</param>
        /// <param name="maxPoolSize">The shard's maximum pool size. When <c>null</c>, the catalog's is used.</param>
        /// <returns>The shard settings.</returns>
        internal static SqlServerDataStoreConfiguration CloneForShard(SqlServerDataStoreConfiguration source, string connectionString, int? maxPoolSize = null)
        {
            EnsureArg.IsNotNull(source, nameof(source));
            EnsureArg.IsNotNullOrWhiteSpace(connectionString, nameof(connectionString));

#pragma warning disable CS0618 // Type or member is obsolete
            return new SqlServerDataStoreConfiguration
            {
                ConnectionString = connectionString,
                Initialize = source.Initialize,
                AllowDatabaseCreation = false,
                AuthenticationType = source.AuthenticationType,
                ManagedIdentityClientId = source.ManagedIdentityClientId,
                Retry = source.Retry,
                SchemaOptions = source.SchemaOptions,
                TerminateWhenSchemaVersionUpdatedTo = source.TerminateWhenSchemaVersionUpdatedTo,
                StatementTimeout = source.StatementTimeout,
                CommandTimeout = source.CommandTimeout,
                MaxPoolSize = maxPoolSize ?? source.MaxPoolSize,
                Region = source.Region,
            };
#pragma warning restore CS0618 // Type or member is obsolete
        }
    }
}
