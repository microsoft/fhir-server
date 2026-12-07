// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Schema;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Creates and caches per-shard <see cref="ISqlConnectionBuilder"/>, <see cref="ISqlRetryService"/>, and
    /// <see cref="SqlStoreClient"/> instances inheriting authentication and retry settings from the control DB configuration.
    /// When sharding is disabled or no separate shard connection strings are configured, delegates to the control DB services.
    /// </summary>
    public sealed class ShardSqlClientFactory : IShardSqlClientFactory
    {
        private readonly ISqlConnectionBuilder _controlConnectionBuilder;
        private readonly ISqlRetryService _controlSqlRetryService;
        private readonly SqlStoreClient _controlStoreClient;
        private readonly ShardClientEntry[] _shards;

        /// <summary>
        /// Initializes a new instance of the <see cref="ShardSqlClientFactory"/> class.
        /// </summary>
        /// <param name="shardingConfiguration">The sharding configuration.</param>
        /// <param name="baseSqlConfiguration">The control DB SQL Server configuration whose auth and timeout settings are inherited by shards.</param>
        /// <param name="sqlRetryServiceOptions">The SQL retry service options.</param>
        /// <param name="sqlRetryServiceDelegateOptions">The custom retry delegate options.</param>
        /// <param name="coreFeatureConfiguration">The core feature configuration.</param>
        /// <param name="controlConnectionBuilder">The control DB connection builder.</param>
        /// <param name="controlSqlRetryService">The control DB SQL retry service.</param>
        /// <param name="sqlRetryLogicBaseProvider">The SqlClient retry provider shared with the control DB.</param>
        /// <param name="schemaInformation">The schema version information.</param>
        /// <param name="loggerFactory">The logger factory.</param>
        public ShardSqlClientFactory(
            IOptions<SqlServerShardingConfiguration> shardingConfiguration,
            IOptions<SqlServerDataStoreConfiguration> baseSqlConfiguration,
            IOptions<SqlRetryServiceOptions> sqlRetryServiceOptions,
            SqlRetryServiceDelegateOptions sqlRetryServiceDelegateOptions,
            IOptions<CoreFeatureConfiguration> coreFeatureConfiguration,
            ISqlConnectionBuilder controlConnectionBuilder,
            ISqlRetryService controlSqlRetryService,
            SqlRetryLogicBaseProvider sqlRetryLogicBaseProvider,
            SchemaInformation schemaInformation,
            ILoggerFactory loggerFactory)
        {
            SqlServerShardingConfiguration shardingConfig = EnsureArg.IsNotNull(shardingConfiguration?.Value, nameof(shardingConfiguration));
            SqlServerDataStoreConfiguration baseConfig = EnsureArg.IsNotNull(baseSqlConfiguration?.Value, nameof(baseSqlConfiguration));
            EnsureArg.IsNotNull(sqlRetryServiceOptions, nameof(sqlRetryServiceOptions));
            EnsureArg.IsNotNull(sqlRetryServiceDelegateOptions, nameof(sqlRetryServiceDelegateOptions));
            EnsureArg.IsNotNull(coreFeatureConfiguration, nameof(coreFeatureConfiguration));
            _controlConnectionBuilder = EnsureArg.IsNotNull(controlConnectionBuilder, nameof(controlConnectionBuilder));
            _controlSqlRetryService = EnsureArg.IsNotNull(controlSqlRetryService, nameof(controlSqlRetryService));
            EnsureArg.IsNotNull(sqlRetryLogicBaseProvider, nameof(sqlRetryLogicBaseProvider));
            EnsureArg.IsNotNull(loggerFactory, nameof(loggerFactory));

            ILogger<SqlStoreClient> storeClientLogger = loggerFactory.CreateLogger<SqlStoreClient>();
            _controlStoreClient = new SqlStoreClient(_controlSqlRetryService, storeClientLogger, schemaInformation);

            shardingConfig.Validate();

            IsEnabled = shardingConfig.Enabled;
            ShardCount = shardingConfig.EffectiveShardCount;

            if (shardingConfig.UseSeparateShardConnections)
            {
                ILogger<ShardSqlClientFactory> factoryLogger = loggerFactory.CreateLogger<ShardSqlClientFactory>();

                _shards = new ShardClientEntry[ShardCount];
                for (int shardId = 0; shardId < ShardCount; shardId++)
                {
                    string shardConnectionString = shardingConfig.GetShardConnectionString(shardId, baseConfig.ConnectionString);
                    if (shardingConfig.TransactionMode == ShardTransactionMode.Elastic2PC)
                    {
                        shardConnectionString = EnsureEnlistEnabled(shardConnectionString);
                    }

                    SqlServerDataStoreConfiguration shardConfig = CloneConfigurationForShard(baseConfig, shardConnectionString);
                    IOptions<SqlServerDataStoreConfiguration> shardOptions = Options.Create(shardConfig);

                    var connectionBuilder = new DefaultSqlConnectionBuilder(shardOptions, sqlRetryLogicBaseProvider);
                    var retryService = new SqlRetryService(
                        connectionBuilder,
                        shardOptions,
                        sqlRetryServiceOptions,
                        sqlRetryServiceDelegateOptions,
                        coreFeatureConfiguration);
                    var storeClient = new SqlStoreClient(retryService, storeClientLogger, schemaInformation);

                    _shards[shardId] = new ShardClientEntry(connectionBuilder, retryService, storeClient);
                }

                factoryLogger.LogInformation(
                    "Initialized SQL Server sharding client factory with {ShardCount} shard(s).",
                    ShardCount);
            }
        }

        /// <inheritdoc />
        public bool IsEnabled { get; }

        /// <inheritdoc />
        public int ShardCount { get; }

        /// <inheritdoc />
        public ISqlConnectionBuilder GetConnectionBuilder(int shardId)
        {
            ValidateShardId(shardId);
            return _shards != null ? _shards[shardId].ConnectionBuilder : _controlConnectionBuilder;
        }

        /// <inheritdoc />
        public ISqlRetryService GetSqlRetryService(int shardId)
        {
            ValidateShardId(shardId);
            return _shards != null ? _shards[shardId].SqlRetryService : _controlSqlRetryService;
        }

        /// <summary>
        /// Gets the cached <see cref="SqlStoreClient"/> targeting the specified zero-based shard.
        /// </summary>
        /// <param name="shardId">The zero-based shard identifier.</param>
        /// <returns>The shard's store client.</returns>
        internal SqlStoreClient GetStoreClient(int shardId)
        {
            ValidateShardId(shardId);
            return _shards != null ? _shards[shardId].StoreClient : _controlStoreClient;
        }

        /// <inheritdoc />
        SqlStoreClient IShardSqlClientFactory.GetStoreClient(int shardId) => GetStoreClient(shardId);

        internal static string EnsureEnlistEnabled(string connectionString)
        {
            EnsureArg.IsNotNullOrWhiteSpace(connectionString, nameof(connectionString));

            var builder = new SqlConnectionStringBuilder(connectionString);
            if (builder.Enlist)
            {
                return connectionString;
            }

            builder.Enlist = true;
            return builder.ConnectionString;
        }

        internal static SqlServerDataStoreConfiguration CloneConfigurationForShard(
            SqlServerDataStoreConfiguration source,
            string shardConnectionString)
        {
            EnsureArg.IsNotNull(source, nameof(source));
            EnsureArg.IsNotNullOrWhiteSpace(shardConnectionString, nameof(shardConnectionString));

            var cloned = new SqlServerDataStoreConfiguration
            {
                ConnectionString = shardConnectionString,
                Initialize = false,
                AllowDatabaseCreation = false,
                Retry = source.Retry,
                SchemaOptions = source.SchemaOptions,
                TerminateWhenSchemaVersionUpdatedTo = source.TerminateWhenSchemaVersionUpdatedTo,
                StatementTimeout = source.StatementTimeout,
                CommandTimeout = source.CommandTimeout,
                MaxPoolSize = source.MaxPoolSize,
                Region = source.Region,
            };

#pragma warning disable CS0618 // Preserve obsolete Managed Identity configuration properties for backwards compatibility when cloning control DB settings to shards.
            cloned.AuthenticationType = source.AuthenticationType;
            cloned.ManagedIdentityClientId = source.ManagedIdentityClientId;
#pragma warning restore CS0618

            return cloned;
        }

        private void ValidateShardId(int shardId)
        {
            if (shardId < 0 || shardId >= ShardCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(shardId),
                    shardId,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Shard ID must be between 0 and {0}.",
                        ShardCount - 1));
            }
        }

        private sealed class ShardClientEntry
        {
            public ShardClientEntry(
                ISqlConnectionBuilder connectionBuilder,
                ISqlRetryService sqlRetryService,
                SqlStoreClient storeClient)
            {
                ConnectionBuilder = connectionBuilder;
                SqlRetryService = sqlRetryService;
                StoreClient = storeClient;
            }

            public ISqlConnectionBuilder ConnectionBuilder { get; }

            public ISqlRetryService SqlRetryService { get; }

            public SqlStoreClient StoreClient { get; }
        }
    }
}
