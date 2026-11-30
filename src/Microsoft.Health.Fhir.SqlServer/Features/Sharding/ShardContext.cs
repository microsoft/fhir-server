// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// The process-wide data access objects of one shard database.
    /// </summary>
    internal sealed class ShardContext
    {
        private readonly SqlRetryLogicBaseProvider _retryLogicProvider;

        internal ShardContext(
            short id,
            int ordinal,
            IOptions<SqlServerDataStoreConfiguration> configuration,
            ISqlConnectionBuilder connectionBuilder,
            SqlRetryLogicBaseProvider retryLogicProvider,
            ISqlRetryService retryService,
            SqlStoreClient storeClient)
        {
            Id = id;
            Ordinal = ordinal;
            Configuration = EnsureArg.IsNotNull(configuration, nameof(configuration));
            ConnectionBuilder = EnsureArg.IsNotNull(connectionBuilder, nameof(connectionBuilder));
            _retryLogicProvider = EnsureArg.IsNotNull(retryLogicProvider, nameof(retryLogicProvider));
            RetryService = EnsureArg.IsNotNull(retryService, nameof(retryService));
            StoreClient = EnsureArg.IsNotNull(storeClient, nameof(storeClient));
        }

        /// <summary>
        /// Gets the shard id.
        /// </summary>
        public short Id { get; }

        /// <summary>
        /// Gets the position of the shard in the shards ordered by id.
        /// </summary>
        public int Ordinal { get; }

        /// <summary>
        /// Gets the SQL configuration of the shard database.
        /// </summary>
        public IOptions<SqlServerDataStoreConfiguration> Configuration { get; }

        /// <summary>
        /// Gets the connection builder of the shard database.
        /// </summary>
        public ISqlConnectionBuilder ConnectionBuilder { get; }

        /// <summary>
        /// Gets the retry service of the shard database.
        /// </summary>
        public ISqlRetryService RetryService { get; }

        /// <summary>
        /// Gets the store client of the shard database.
        /// </summary>
        public SqlStoreClient StoreClient { get; }

        /// <summary>
        /// Creates a connection wrapper factory bound to a transaction handler.
        /// </summary>
        /// <param name="transactionHandler">The transaction handler.</param>
        /// <returns>The factory.</returns>
        public SqlConnectionWrapperFactory CreateConnectionWrapperFactory(SqlTransactionHandler transactionHandler)
            => new(transactionHandler, ConnectionBuilder, _retryLogicProvider, Configuration);
    }
}
