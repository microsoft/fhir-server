// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using EnsureThat;
using Medino;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Health.Abstractions.Features.Transactions;
using Microsoft.Health.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Messages.Search;
using Microsoft.Health.Fhir.Core.Messages.Storage;
using Microsoft.Health.Fhir.Core.Registration;
using Microsoft.Health.Fhir.SqlServer.Features.Sharding;
using Microsoft.Health.SqlServer.Configs;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// Registers patient-centric sharding (ADR 2611).
    /// </summary>
    public static class FhirServerBuilderSqlServerShardingRegistrationExtensions
    {
        /// <summary>
        /// Registers sharding when <c>SqlServer:Sharding:Enabled</c> is set. Otherwise it changes nothing. Call it after <c>AddSqlServer</c>.
        /// </summary>
        /// <param name="fhirServerBuilder">The FHIR server builder.</param>
        /// <param name="configuration">The configuration.</param>
        /// <returns>The builder.</returns>
        public static IFhirServerBuilder AddSqlServerSharding(this IFhirServerBuilder fhirServerBuilder, IConfiguration configuration)
        {
            EnsureArg.IsNotNull(fhirServerBuilder, nameof(fhirServerBuilder));
            EnsureArg.IsNotNull(configuration, nameof(configuration));

            var sharding = new ShardingConfiguration();
            configuration.GetSection(ShardingConfiguration.SectionName).Bind(sharding);
            if (!sharding.Enabled)
            {
                return fhirServerBuilder;
            }

            sharding.Validate();

            IServiceCollection services = fhirServerBuilder.Services;
            services.AddSingleton<IOptions<ShardingConfiguration>>(Options.Options.Create(sharding));

            if (!string.IsNullOrWhiteSpace(sharding.CatalogConnectionString))
            {
                services.PostConfigure<SqlServerDataStoreConfiguration>(c => c.ConnectionString = sharding.CatalogConnectionString);
            }

            services.Add<ShardCatalogStore>().Singleton().AsSelf().AsService<IShardCatalogStore>();
            services.Add<CatalogShardMap>().Singleton().AsSelf().AsService<IShardMap>();
            services.Add<ShardContextProvider>().Singleton().AsSelf().AsService<IShardContextProvider>();
            services.Add<ShardSchemaOrchestrator>().Singleton().AsSelf();

            services.RemoveServiceTypeExact<ShardReadiness, INotificationHandler<StorageInitializedNotification>>()
                .Add<ShardReadiness>()
                .Singleton()
                .AsSelf()
                .AsService<INotificationHandler<StorageInitializedNotification>>();

            services.RemoveServiceTypeExact<ShardDictionarySynchronizer, INotificationHandler<SearchParametersUpdatedNotification>>()
                .Add<ShardDictionarySynchronizer>()
                .Singleton()
                .AsSelf()
                .AsService<INotificationHandler<SearchParametersUpdatedNotification>>();

            services.Add<ShardStartupService>().Singleton().AsSelf().AsService<IHostedService>();

            services.Add<PrimaryPatientResolver>().Singleton().AsSelf();
            services.Add<ResourcePlacementPolicy>().Singleton().AsSelf();
            services.Add<ShardingMetrics>().Singleton().AsSelf();
            services.Add<ShardStoreProvider>().Scoped().AsSelf().AsService<IShardStoreProvider>();

            // Transactions enlist the catalog and shard writes in one cross-shard transaction (ADR 2611 section 5).
            services.AddHttpContextAccessor();
            services.Add<ShardingResponseHeaders>().Singleton().AsSelf();
            services.Add<ElasticCrossShardTransactionFactory>().Singleton().AsSelf().AsService<ICrossShardTransactionFactory>();
            services.RemoveAll<ITransactionHandler>();
            services.Add<ShardedTransactionHandler>().Scoped().AsSelf().AsService<ITransactionHandler>().AsService<ICrossShardTransactionContext>();

            // Writes go through the sharded store. SqlServerFhirDataStore stays registered as itself: it is the catalog's store.
            services.RemoveAll<IFhirDataStore>();
            services.Add<ShardedFhirDataStore>().Scoped().AsSelf().AsService<IFhirDataStore>();

            services.Add<ReplicaRepairWorker>().Singleton().AsSelf().AsService<IHostedService>();

            // The per-database watchdogs also run on every shard (ADR 2611 section 2).
            services.Add<ShardWatchdogs>().Singleton().AsSelf();

            // $import loads each batch into its home shards.
            services.RemoveAll<IImporter>();
            services.Add<ShardedImporter>().Transient().AsSelf().AsService<IImporter>();

            // Searches fan out to the shards that can hold results. SqlServerSearchService stays registered as itself.
            services.RemoveAll<ISearchService>();
            services.Add<ShardedSearchService>().Scoped().AsSelf().AsService<ISearchService>();

            return fhirServerBuilder;
        }
    }
}
