// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using EnsureThat;
using Medino;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Health;
using Microsoft.Health.Encryption.Customer.Health;
using Microsoft.Health.Extensions.DependencyInjection;
using Microsoft.Health.Fhir.Api.Features.Health;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Operations.JobMonitor;
using Microsoft.Health.Fhir.Core.Features.Operations.JobMonitor.Messages;
using Microsoft.Health.Fhir.Core.Features.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Search.SemanticSearch;
using Microsoft.Health.Fhir.Core.Logging.Metrics;
using Microsoft.Health.Fhir.Core.Messages.Search;
using Microsoft.Health.Fhir.Core.Messages.Storage;
using Microsoft.Health.Fhir.Core.Registration;
using Microsoft.Health.Fhir.SqlServer.Features.Health;
using Microsoft.Health.Fhir.SqlServer.Features.Operations;
using Microsoft.Health.Fhir.SqlServer.Features.Operations.Import;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.SemanticSearch;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Registry;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding;
using Microsoft.Health.Fhir.SqlServer.Features.Watchdogs;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.JobManagement;
using Microsoft.Health.SqlServer.Api.Registration;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Schema.Model;
using Microsoft.Health.SqlServer.Registration;

namespace Microsoft.Extensions.DependencyInjection
{
    public static class FhirServerBuilderSqlServerRegistrationExtensions
    {
        public static IFhirServerBuilder AddSqlServer(this IFhirServerBuilder fhirServerBuilder, Action<SqlServerDataStoreConfiguration> configureSqlAction = null)
        {
            EnsureArg.IsNotNull(fhirServerBuilder, nameof(fhirServerBuilder));
            IServiceCollection services = fhirServerBuilder.Services;

            services.AddSqlServerConnection(configureSqlAction);
            services.AddSqlServerManagement<SchemaVersion>();
            services.AddSqlServerApi();

            services.Add(provider => new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max))
                .Singleton()
                .AsSelf()
                .AsImplementedInterfaces();

            services.Add(provider =>
                {
                    var config = new FhirSqlServerConfiguration();
                    provider.GetService<IConfiguration>().GetSection("FhirSqlServer").Bind(config);
                    if (config.EnableInstantDateTimeRewriter &&
                        !provider.GetRequiredService<IOptions<CoreFeatureConfiguration>>().Value.EnableSearchParameterTemporalClassification)
                    {
                        provider.GetRequiredService<ILogger<FhirSqlServerConfiguration>>().LogWarning(
                            "FhirSqlServer:EnableInstantDateTimeRewriter is enabled, but FhirServer:CoreFeatures:EnableSearchParameterTemporalClassification is disabled. Instant searches will use existing SQL.");
                    }

                    if (config.EnableScalarTemporalEqualityRewriter &&
                        !provider.GetRequiredService<IOptions<CoreFeatureConfiguration>>().Value.EnableSearchParameterTemporalClassification)
                    {
                        provider.GetRequiredService<ILogger<FhirSqlServerConfiguration>>().LogWarning(
                            "FhirSqlServer:EnableScalarTemporalEqualityRewriter is enabled, but FhirServer:CoreFeatures:EnableSearchParameterTemporalClassification is disabled. Calendar date searches will use existing SQL.");
                    }

                    return config;
                })
                .Singleton()
                .AsSelf();

            services.AddSingleton<IParameterStore, SqlServerParameterStore>();

            services.Add<SqlServerSearchParameterStatusDataStore>()
                .Singleton()
                .AsSelf()
                .ReplaceService<ISearchParameterStatusDataStore>();

            services.Add<SearchParameterToSearchValueTypeMap>()
                .Singleton()
                .AsSelf();

            services.RemoveServiceTypeExact<QueryPlanReuseChecker, INotificationHandler<SearchParametersInitializedNotification>>()
                .Add<QueryPlanReuseChecker>()
                .Singleton()
                .AsSelf()
                .AsService<IHostedService>()
                .AsService<IQueryPlanReuseChecker>()
                .AsService<INotificationHandler<SearchParametersInitializedNotification>>();

            services.Add<SqlServerFhirDataStore>()
                .Scoped()
                .AsSelf()
                .AsImplementedInterfaces();

            services.Add<SqlDeletionServiceDataStoreFactory>()
                .Scoped()
                .AsSelf()
                .AsImplementedInterfaces();

            services.Add<SqlServerFhirOperationDataStore>()
                .Scoped()
                .AsSelf()
                .AsImplementedInterfaces();

            services.Add<SqlQueryHashCalculator>()
                .Singleton()
                .AsImplementedInterfaces();

            services.Add<SqlServerSearchService>()
                .Scoped()
                .AsSelf()
                .AsImplementedInterfaces();

            services.Add<SqlApproximateVectorSearchProvider>()
                .Singleton()
                .AsSelf()
                .AsImplementedInterfaces();

            AddSqlServerTableRowParameterGenerators(services);

            services.Add<SearchParamTableExpressionQueryGeneratorFactory>()
                .Singleton()
                .AsSelf();

            services.Add<SqlRootExpressionRewriter>()
                .Singleton()
                .AsSelf();

            services.Add<InstantDateTimeRewriter>()
                .Singleton()
                .AsSelf();

            services.Add<ChainFlatteningRewriter>()
                .Singleton()
                .AsSelf();

            services.Add<SortRewriter>()
                .Singleton()
                .AsSelf();

            services.Add<PartitionEliminationRewriter>()
                .Singleton()
                .AsSelf();

            services.Add<SqlServerSortingValidator>()
                .Singleton()
                .AsSelf()
                .AsImplementedInterfaces();

            services.Add<SqlServerFhirModel>()
                .Singleton()
                .AsSelf()
                .AsImplementedInterfaces();

            services.Add<SchemaUpgradedHandler>()
                .Transient()
                .AsImplementedInterfaces();

            services.Add<SqlServerSearchParameterValidator>()
                .Singleton()
                .AsSelf()
                .AsImplementedInterfaces();

            services.Add<SqlQueueClient>()
                .Singleton()
                .AsSelf()
                .AsImplementedInterfaces();

            services.Add<SqlImporter>()
                .Transient()
                .AsSelf()
                .AsImplementedInterfaces();

            services.Add<CompressedRawResourceConverter>()
                .Transient()
                .AsSelf()
                .AsImplementedInterfaces();

            services.Add<PurgeOperationCapabilityProvider>()
                .Transient()
                .AsImplementedInterfaces();

            services.Add(typeof(SqlExceptionActionProcessor<,>))
                .Transient()
                .AsSelf()
                .AsService(typeof(IRequestExceptionAction<,>));

            services.Add<SqlCompartmentSearchRewriter>()
                .Singleton()
                .AsSelf()
                .AsService<CompartmentSearchRewriter>();

            services.Add<SmartCompartmentSearchRewriter>()
                            .Singleton()
                            .AsSelf();

            services.Add<SqlStoreClient>()
                .Singleton()
                .AsSelf();

            services.AddSingleton<ValueCache<CustomerKeyHealth>>();

            services.Add<SqlStatusReporter>()
                .Singleton()
                .AsSelf()
                .AsImplementedInterfaces();

            // Watchdogs
            services.Add<DefragWatchdog>().Singleton().AsSelf();
            services.Add<CleanupEventLogWatchdog>().Singleton().AsSelf();
            services.Add<InvisibleHistoryCleanupWatchdog>().Singleton().AsSelf();
            services.Add<ExpiredResourceCleanupWatchdog>().Singleton().AsSelf();
            services.Add<GeoReplicationLagWatchdog>().Singleton().AsSelf();
            services.Add<JobMonitorWatchdog>().Singleton().AsSelf();
            services.Add<TransactionWatchdog>().Scoped().AsSelf();

            services.RemoveServiceTypeExact<JobMonitorMetricNotifier, INotificationHandler<JobMonitorMetricsNotification>>()
                    .Add<JobMonitorMetricNotifier>()
                    .Singleton()
                    .AsSelf()
                    .AsService<INotificationHandler<JobMonitorMetricsNotification>>();

            services.RemoveServiceTypeExact<WatchdogsBackgroundService, INotificationHandler<SearchParametersInitializedNotification>>() // Mediatr registers handlers as Transient by default, this extension ensures these aren't still there, only needed when service != Transient
                    .Add<WatchdogsBackgroundService>()
                    .Singleton()
                    .AsSelf() // this is needed to create the instance the delegates resolve
                    .AsService<IHostedService>()
                    .AsService<INotificationHandler<SearchParametersInitializedNotification>>();

            // services.AddSingleton(x => new SqlRetryServiceDelegateOptions() { CustomIsExceptionRetriable = ex => false }); // This is an example how to add custom retry test method.
            services.AddSingleton(x => new SqlRetryServiceDelegateOptions());
            services.AddSingleton<ISqlRetryService, SqlRetryService>();

            // Sharding (disabled by default via SqlServer:Sharding:Enabled = false)
            services.AddOptions<SqlServerShardingConfiguration>()
                .Configure<IServiceProvider>((config, provider) =>
                {
                    provider.GetService<IConfiguration>()?.GetSection(SqlServerShardingConfiguration.SectionName).Bind(config);
                });

            services.AddSingleton<IShardRouter, Sha256ShardRouter>();
            services.AddSingleton<IShardSqlClientFactory, ShardSqlClientFactory>();
            services.AddSingleton<IAppLevelTxPatchVerifier, AppLevelTxPatchVerifier>();
            services.AddSingleton<IShardTransactionFinalizer, SqlShardTransactionFinalizer>();
            services.AddSingleton<IGlobalTransactionStore, SqlGlobalTransactionStore>();
            services.AddSingleton<ParallelIndependentShardMergeCoordinator>();
            services.AddSingleton<AppLevelTransactionShardMergeCoordinator>();
            services.AddSingleton<IAppLevelTransactionSweeper>(provider => provider.GetRequiredService<AppLevelTransactionShardMergeCoordinator>());
            services.AddSingleton<IGlobalTransactionVisibilityProvider, CachedGlobalTransactionVisibilityProvider>();
            services.AddSingleton<IShardedMergeCoordinator>(provider =>
            {
                SqlServerShardingConfiguration shardingConfig = provider.GetRequiredService<IOptions<SqlServerShardingConfiguration>>().Value;
                return shardingConfig.IsAppLevelTxActive
                    ? provider.GetRequiredService<AppLevelTransactionShardMergeCoordinator>()
                    : provider.GetRequiredService<ParallelIndependentShardMergeCoordinator>();
            });

            IEnumerable<TypeRegistrationBuilder> jobs = services.TypesInSameAssemblyAs<ImportOrchestratorJob>()
                .AssignableTo<IJob>()
                .Transient()
                .AsSelf();

            foreach (TypeRegistrationBuilder job in jobs)
            {
                job.AsDelegate<Func<IJob>>();
            }

            return fhirServerBuilder;
        }

        internal static void AddSqlServerTableRowParameterGenerators(this IServiceCollection serviceCollection)
        {
            var types = typeof(SqlServerFhirDataStore).Assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract).ToArray();
            foreach (var type in types)
            {
                var interfaces = type.GetInterfaces().ToArray();

                foreach (var interfaceType in interfaces)
                {
                    if (interfaceType.IsGenericType && interfaceType.GetGenericTypeDefinition() == typeof(IStoredProcedureTableValuedParametersGenerator<,>))
                    {
                        serviceCollection.AddSingleton(type);
                    }

                    if (interfaceType.IsGenericType && interfaceType.GetGenericTypeDefinition() == typeof(ITableValuedParameterRowGenerator<,>))
                    {
                        serviceCollection.Add(type).Singleton().AsSelf().AsService(interfaceType);
                    }
                }
            }
        }
    }
}
