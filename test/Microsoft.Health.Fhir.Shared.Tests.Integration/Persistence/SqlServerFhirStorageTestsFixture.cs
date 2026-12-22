// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Azure.Identity;
using Medino;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Health.Abstractions.Features.Transactions;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Caching;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Access;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions.Parsers;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Extensions;
using Microsoft.Health.Fhir.SqlServer.Features.Partitions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.Registry;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.JobManagement;
using Microsoft.Health.JobManagement.UnitTests;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Schema.Manager;
using Microsoft.Health.SqlServer.Features.Storage;
using NSubstitute;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Tests.Integration.Persistence
{
    public class SqlServerFhirStorageTestsFixture : IServiceProvider, IAsyncLifetime
    {
        private const string LocalConnectionString = "server=(local);Integrated Security=true;TrustServerCertificate=True";
        private const string MasterDatabaseName = "master";

        private readonly string _initialConnectionString;
        private readonly IOptions<CoreFeatureConfiguration> _options;
        private readonly int _maximumSupportedSchemaVersion;
        private readonly string _databaseName;
        private readonly DatabasePartitioningOptions _partitionConfiguration;
        private readonly RequestContextAccessor<IFhirRequestContext> _fhirRequestContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();

        private IMediator _mediator;
        private SqlServerFhirDataStore _fhirDataStore;
        private IFhirOperationDataStore _fhirOperationDataStore;
        private SqlServerFhirOperationDataStore _sqlServerFhirOperationDataStore;
        private SqlServerFhirOperationDataStore _testSqlServerFhirOperationDataStore;
        private SqlServerFhirStorageTestHelper _testHelper;
        private SchemaUpgradeRunner _schemaUpgradeRunner;
        private FilebasedSearchParameterStatusDataStore _filebasedSearchParameterStatusDataStore;
        private ISearchService _searchService;
        private SearchParameterDefinitionManager _searchParameterDefinitionManager;
        private SupportedSearchParameterDefinitionManager _supportedSearchParameterDefinitionManager;
        private SearchParameterStatusManager _searchParameterStatusManager;
        private SqlQueueClient _sqlQueueClient;
        private TestQueueClient _testQueueClient;
        private FhirSqlServerConfiguration _fhirSqlConfiguration;

        public SqlServerFhirStorageTestsFixture()
            : this(SchemaVersionConstants.Max, GetDatabaseName())
        {
        }

        internal SqlServerFhirStorageTestsFixture(int maximumSupportedSchemaVersion, string databaseName, IOptions<CoreFeatureConfiguration> coreFeatures = null, DatabasePartitioningOptions partitionConfiguration = null)
        {
            _initialConnectionString = EnvironmentVariables.GetEnvironmentVariable(KnownEnvironmentVariableNames.SqlServerConnectionString);
            _maximumSupportedSchemaVersion = maximumSupportedSchemaVersion;
            _databaseName = databaseName;
            _partitionConfiguration = partitionConfiguration ?? new DatabasePartitioningOptions();
            TestConnectionString = new SqlConnectionStringBuilder(_initialConnectionString) { InitialCatalog = _databaseName, Encrypt = true }.ToString();

            var schemaOptions = new SqlServerSchemaOptions { AutomaticUpdatesEnabled = true };
            SqlServerDataStoreConfiguration = Options.Create(new SqlServerDataStoreConfiguration
            {
                ConnectionString = TestConnectionString,
                Initialize = true,
                SchemaOptions = schemaOptions,
                StatementTimeout = TimeSpan.FromMinutes(10),
                CommandTimeout = TimeSpan.FromMinutes(3),
            });

            SchemaInformation = new SchemaInformation(SchemaVersionConstants.Min, maximumSupportedSchemaVersion);

            // SupportsIncludes matches the production SQL configuration and enables the $includes continuation
            // path (IncludesContinuationToken); without it, include-paging tests can never receive a token.
            _options = coreFeatures ?? Options.Create(new CoreFeatureConfiguration { SupportsIncludes = true });
        }

        public string TestConnectionString { get; private set; }

        internal SqlServerFhirOperationDataStore SqlServerOperationDataStore => _sqlServerFhirOperationDataStore;

        internal SqlServerFhirOperationDataStore TestSqlServerOperationDataStore => _testSqlServerFhirOperationDataStore;

        internal SqlTransactionHandler SqlTransactionHandler { get; private set; }

        internal SqlConnectionWrapperFactory SqlConnectionWrapperFactory { get; private set; }

        internal SqlServerFhirDataStore SqlServerFhirDataStore => _fhirDataStore;

        internal IOptions<SqlServerDataStoreConfiguration> SqlServerDataStoreConfiguration { get; private set; }

        internal ISqlConnectionBuilder SqlConnectionBuilder { get; private set; }

        internal SqlRetryService SqlRetryService { get; private set; }

        internal SqlServerSearchParameterStatusDataStore SqlServerSearchParameterStatusDataStore { get; private set; }

        internal FilebasedSearchParameterStatusDataStore FilebasedSearchParameterStatusDataStore => _filebasedSearchParameterStatusDataStore;

        internal SqlServerFhirModel SqlServerFhirModel { get; private set; }

        internal SchemaInformation SchemaInformation { get; private set; }

        internal ISqlQueryHashCalculator SqlQueryHashCalculator { get; private set; }

        internal FakeTimeProvider CacheTimeProvider { get; } = new FakeTimeProvider();

        internal ScopedCache<CustomQueryProcedures> CustomQueries { get; private set; }

        internal ScopedCache<ExistingResourceSearchParamStats> ExistingStats { get; private set; }

        internal DatabaseParameterCache DatabaseParameterCache { get; private set; }

        internal ScopedCache<DatabaseParameters> Parameters { get; private set; }

        internal RequestContextAccessor<IFhirRequestContext> FhirRequestContextAccessor => _fhirRequestContextAccessor;

        internal SqlPartitionInfo GetPartition(string id) => new() { Id = id, Database = _partitionConfiguration.Partitions[id].Database };

        internal async Task<IReadOnlyCollection<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)>> GetStatsFromCacheAsync() =>
            (await ExistingStats.GetAsync()).Stats;

        internal async Task<IReadOnlyList<(string TableName, string ColumnName, short ResourceTypeId, short SearchParamId, short? ReferenceResourceTypeId)>> GetStatsFromDatabaseAsync()
        {
            using var cmd = new SqlCommand("dbo.GetResourceSearchParamStats") { CommandType = CommandType.StoredProcedure };
            return await cmd.ExecuteReaderAsync(SqlRetryService, ResourceSearchParamStatsCache.ReadStat, NullLogger.Instance, CancellationToken.None);
        }

        internal static string GetDatabaseName(string test = null)
        {
            return $"{ModelInfoProvider.Version}{(test == null ? string.Empty : $"_{test}")}_{DateTimeOffset.UtcNow.ToString("s").Replace("-", string.Empty).Replace(":", string.Empty)}_{Guid.NewGuid().ToString().Replace("-", string.Empty)}";
        }

        public async ValueTask InitializeAsync()
        {
            _mediator = Substitute.For<IMediator>();

            var scriptProvider = new ScriptProvider<SchemaVersion>();
            var baseScriptProvider = new BaseScriptProvider();
            SqlRetryLogicBaseProvider sqlRetryLogicBaseProvider = SqlConfigurableRetryFactory.CreateFixedRetryProvider(new SqlClientRetryOptions().Settings);

            SqlConnectionBuilder = new DefaultSqlConnectionBuilder(SqlServerDataStoreConfiguration, sqlRetryLogicBaseProvider);

            var sqlConnection = Substitute.For<ISqlConnectionBuilder>();

            sqlConnection.GetSqlConnectionAsync(Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).ReturnsForAnyArgs((x) => Task.FromResult(GetSqlConnection(TestConnectionString)));
            var sqlConnectionWrapperFactory = new SqlConnectionWrapperFactory(new SqlTransactionHandler(), SqlConnectionBuilder, sqlRetryLogicBaseProvider, SqlServerDataStoreConfiguration);
            var schemaManagerDataStore = new SchemaManagerDataStore(sqlConnectionWrapperFactory, SqlServerDataStoreConfiguration, NullLogger<SchemaManagerDataStore>.Instance);
            _schemaUpgradeRunner = new SchemaUpgradeRunner(scriptProvider, baseScriptProvider, NullLogger<SchemaUpgradeRunner>.Instance, sqlConnectionWrapperFactory, schemaManagerDataStore);

            var searchParameterComparer = Substitute.For<ISearchParameterComparer<SearchParameterInfo>>();
            var statusDataStore = Substitute.For<ISearchParameterStatusDataStore>();
            var fhirDataStore = Substitute.For<IFhirDataStore>();
            _searchParameterDefinitionManager = new SearchParameterDefinitionManager(
                ModelInfoProvider.Instance,
                _mediator,
                CreateMockedScopeExtensions.CreateMockScopeProvider(() => _searchService),
                searchParameterComparer,
                statusDataStore.CreateMockScopeProvider(),
                fhirDataStore.CreateMockScopeProvider(),
                NullLogger<SearchParameterDefinitionManager>.Instance,
                _options);

            _filebasedSearchParameterStatusDataStore = new FilebasedSearchParameterStatusDataStore(_searchParameterDefinitionManager, ModelInfoProvider.Instance);

            var securityConfiguration = new SecurityConfiguration { PrincipalClaims = { "oid" } };

            SqlTransactionHandler = new SqlTransactionHandler();
            SqlConnectionWrapperFactory = new SqlConnectionWrapperFactory(SqlTransactionHandler, SqlConnectionBuilder, sqlRetryLogicBaseProvider, SqlServerDataStoreConfiguration);
            _fhirRequestContextAccessor.RequestContext.Partition.Returns(new SqlPartitionInfo { Id = "application", Database = _databaseName });

            DatabaseParameterCache = new DatabaseParameterCache(SqlConnectionBuilder, NullLogger<DatabaseParameterCache>.Instance, CacheTimeProvider);
            Parameters = new ScopedCache<DatabaseParameters>(DatabaseParameterCache, _fhirRequestContextAccessor);
            var schemaVersionCache = new SchemaVersionCache(SqlConnectionBuilder, SqlServerDataStoreConfiguration, SchemaInformation, NullLogger<SchemaVersionCache>.Instance);
            var schemaVersions = new ScopedCache<SchemaInformation>(schemaVersionCache, _fhirRequestContextAccessor);
            var sqlSortingValidator = new SqlServerSortingValidator(schemaVersionCache, _fhirRequestContextAccessor);
            SqlRetryService = new SqlRetryService(SqlConnectionBuilder, SqlServerDataStoreConfiguration, Options.Create(new SqlRetryServiceOptions()), new SqlRetryServiceDelegateOptions(), Options.Create(new CoreFeatureConfiguration()), _fhirRequestContextAccessor, DatabaseParameterCache);

            var sqlServerFhirModel = new SqlServerFhirModel(
                SchemaInformation,
                _searchParameterDefinitionManager,
                () => _filebasedSearchParameterStatusDataStore,
                Options.Create(securityConfiguration),
                SqlConnectionWrapperFactory.CreateMockScopeProvider(),
                Substitute.For<IMediator>(),
                SqlRetryService,
                ResourceIdPolicy.Standard,
                NullLogger<SqlServerFhirModel>.Instance);
            SqlServerFhirModel = sqlServerFhirModel;

            // Create the real SqlQueueClient to use throughout the fixture
            var sqlQueueClient = new SqlQueueClient(SchemaInformation, SqlRetryService, NullLogger<SqlQueueClient>.Instance);
            _sqlQueueClient = sqlQueueClient;

            // TestQueueClient is still used by export tests
            _testQueueClient = new TestQueueClient();

            // Add custom logic to set up the AzurePipelinesCredential if we are running in Azure Pipelines
            string federatedClientID = EnvironmentVariables.GetEnvironmentVariable(KnownEnvironmentVariableNames.AzureSubscriptionClientId);
            string federatedTenantId = EnvironmentVariables.GetEnvironmentVariable(KnownEnvironmentVariableNames.AzureSubscriptionTenantId);
            string serviceConnectionId = EnvironmentVariables.GetEnvironmentVariable(KnownEnvironmentVariableNames.AzureSubscriptionServiceConnectionId);
            string systemAccessToken = EnvironmentVariables.GetEnvironmentVariable(KnownEnvironmentVariableNames.SystemAccessToken);

            if (!string.IsNullOrEmpty(federatedClientID) && !string.IsNullOrEmpty(federatedTenantId) && !string.IsNullOrEmpty(serviceConnectionId) && !string.IsNullOrEmpty(systemAccessToken))
            {
                AzurePipelinesCredential azurePipelinesCredential = new(federatedTenantId, federatedClientID, serviceConnectionId, systemAccessToken);
                SqlAuthenticationProvider.SetProvider(SqlAuthenticationMethod.ActiveDirectoryWorkloadIdentity, new SqlAzurePipelinesWorkloadIdentityAuthenticationProvider(azurePipelinesCredential));
            }

            _testHelper = new SqlServerFhirStorageTestHelper(_initialConnectionString, MasterDatabaseName, sqlServerFhirModel, SqlConnectionBuilder, _testQueueClient, SchemaInformation);
            await _testHelper.CreateAndInitializeDatabase(_databaseName, _maximumSupportedSchemaVersion, CancellationToken.None);

            var searchParameterToSearchValueTypeMap = new SearchParameterToSearchValueTypeMap();

            var serviceCollection = new ServiceCollection();
            serviceCollection.AddSqlServerTableRowParameterGenerators();
            serviceCollection.AddSingleton(sqlServerFhirModel);
            serviceCollection.AddSingleton<ISqlServerFhirModel>(sqlServerFhirModel);
            serviceCollection.AddSingleton(searchParameterToSearchValueTypeMap);
            var converter = (ICompressedRawResourceConverter)new CompressedRawResourceConverter();
            serviceCollection.AddSingleton(converter);

            ServiceProvider serviceProvider = serviceCollection.BuildServiceProvider();

            _supportedSearchParameterDefinitionManager = new SupportedSearchParameterDefinitionManager(_searchParameterDefinitionManager);

            SqlServerSearchParameterStatusDataStore = new SqlServerSearchParameterStatusDataStore(
                SqlRetryService,
                SchemaInformation,
                sqlServerFhirModel,
                _searchParameterDefinitionManager,
                NullLogger<SqlServerSearchParameterStatusDataStore>.Instance);

            var bundleConfiguration = new BundleConfiguration() { SupportsBundleOrchestrator = true };
            var bundleOptions = Substitute.For<IOptions<BundleConfiguration>>();
            bundleOptions.Value.Returns(bundleConfiguration);

            var bundleOrchestrator = new BundleOrchestrator(bundleOptions, NullLogger<BundleOrchestrator>.Instance);

            var importErrorSerializer = new Shared.Core.Features.Operations.Import.ImportErrorSerializer(new Hl7.Fhir.Serialization.FhirJsonSerializer());

            _fhirDataStore = new SqlServerFhirDataStore(
                sqlServerFhirModel,
                searchParameterToSearchValueTypeMap,
                _options,
                bundleOrchestrator,
                SqlRetryService,
                SqlConnectionWrapperFactory,
                SqlTransactionHandler,
                converter,
                NullLogger<SqlServerFhirDataStore>.Instance,
                schemaVersions,
                ModelInfoProvider.Instance,
                _fhirRequestContextAccessor,
                importErrorSerializer,
                new SqlStoreClient(SqlRetryService, NullLogger<SqlStoreClient>.Instance, SchemaInformation),
                Parameters);

            // Create operation data store with real SqlQueueClient for reindex tests
            _sqlServerFhirOperationDataStore = new SqlServerFhirOperationDataStore(sqlQueueClient, NullLoggerFactory.Instance);

            // Create operation data store with TestQueueClient for export tests
            _testSqlServerFhirOperationDataStore = new SqlServerFhirOperationDataStore(_testQueueClient, NullLoggerFactory.Instance);

            // Use the real SqlQueueClient for IFhirOperationDataStore
            _fhirOperationDataStore = _sqlServerFhirOperationDataStore;

            _fhirRequestContextAccessor.RequestContext.CorrelationId.Returns(Guid.NewGuid().ToString());
            _fhirRequestContextAccessor.RequestContext.RouteName.Returns("routeName");

            var searchableSearchParameterDefinitionManager = new SearchableSearchParameterDefinitionManager(_searchParameterDefinitionManager, _fhirRequestContextAccessor);
            var instanceConfiguration = new FhirServerInstanceConfiguration();
            var searchParameterExpressionParser = new SearchParameterExpressionParser(new ReferenceSearchValueParser(_fhirRequestContextAccessor, instanceConfiguration, ResourceIdPolicy.Standard));
            var expressionParser = new ExpressionParser(() => searchableSearchParameterDefinitionManager, searchParameterExpressionParser);

            var searchOptionsFactory = new SearchOptionsFactory(
                expressionParser,
                () => searchableSearchParameterDefinitionManager,
                _options,
                _fhirRequestContextAccessor,
                sqlSortingValidator,
                new ExpressionAccessControl(_fhirRequestContextAccessor),
                NullLogger<SearchOptionsFactory>.Instance);

            var searchParamTableExpressionQueryGeneratorFactory = new SearchParamTableExpressionQueryGeneratorFactory(searchParameterToSearchValueTypeMap);
            var sqlRootExpressionRewriter = new SqlRootExpressionRewriter(searchParamTableExpressionQueryGeneratorFactory);
            var chainFlatteningRewriter = new ChainFlatteningRewriter(searchParamTableExpressionQueryGeneratorFactory);
            var sortRewriter = new SortRewriter(searchParamTableExpressionQueryGeneratorFactory);
            var partitionEliminationRewriter = new PartitionEliminationRewriter(sqlServerFhirModel, () => searchableSearchParameterDefinitionManager);
            var compartmentDefinitionManager = new CompartmentDefinitionManager(ModelInfoProvider.Instance);
            compartmentDefinitionManager.StartAsync(CancellationToken.None).Wait();
            var compartmentSearchRewriter = new SqlCompartmentSearchRewriter(new Lazy<ICompartmentDefinitionManager>(() => compartmentDefinitionManager), new Lazy<ISearchParameterDefinitionManager>(() => _searchParameterDefinitionManager));
            var smartCompartmentSearchRewriter = new SmartCompartmentSearchRewriter(compartmentSearchRewriter, new Lazy<ISearchParameterDefinitionManager>(() => _searchParameterDefinitionManager), Options.Create(new CoreFeatureConfiguration()));

            _fhirSqlConfiguration = new FhirSqlServerConfiguration();
            ExistingStats = new ScopedCache<ExistingResourceSearchParamStats>(
                new ResourceSearchParamStatsCache(SqlConnectionBuilder, NullLogger<ResourceSearchParamStatsCache>.Instance),
                _fhirRequestContextAccessor);
            var skewedSearchParameters = new ScopedCache<SkewedSearchParameters>(
                new SkewedSearchParameterCache(SqlConnectionBuilder, _fhirSqlConfiguration, SqlServerDataStoreConfiguration, NullLogger<SkewedSearchParameterCache>.Instance),
                _fhirRequestContextAccessor);

            SqlQueryHashCalculator = new TestSqlHashCalculator();
            CustomQueries = new ScopedCache<CustomQueryProcedures>(
                new CustomQueryCache(SqlConnectionBuilder, NullLogger<CustomQueryCache>.Instance, CacheTimeProvider),
                _fhirRequestContextAccessor);

            _searchService = new SqlServerSearchService(
                searchOptionsFactory,
                _fhirDataStore,
                sqlServerFhirModel,
                sqlRootExpressionRewriter,
                new InstantDateTimeRewriter(),
                chainFlatteningRewriter,
                sortRewriter,
                partitionEliminationRewriter,
                compartmentSearchRewriter,
                smartCompartmentSearchRewriter,
                searchParamTableExpressionQueryGeneratorFactory,
                SqlRetryService,
                SqlServerDataStoreConfiguration,
                _fhirSqlConfiguration,
                schemaVersions,
                _fhirRequestContextAccessor,
                new CompressedRawResourceConverter(),
                SqlQueryHashCalculator,
                skewedSearchParameters,
                ExistingStats,
                CustomQueries,
                Parameters,
                _options,
                NullLogger<SqlServerSearchService>.Instance);

            ISearchParameterSupportResolver searchParameterSupportResolver = Substitute.For<ISearchParameterSupportResolver>();
            searchParameterSupportResolver.IsSearchParameterSupported(Arg.Any<SearchParameterInfo>()).Returns((true, false));

            _searchParameterStatusManager = new SearchParameterStatusManager(
                SqlServerSearchParameterStatusDataStore,
                _searchParameterDefinitionManager,
                searchParameterSupportResolver,
                _mediator,
                NullLogger<SearchParameterStatusManager>.Instance);

            _sqlQueueClient = new SqlQueueClient(SchemaInformation, SqlRetryService, NullLogger<SqlQueueClient>.Instance);

            await _searchParameterDefinitionManager.EnsureInitializedAsync(CancellationToken.None);
            await _searchParameterStatusManager.EnsureInitializedAsync(CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            await _testHelper.DeleteDatabase(_databaseName, CancellationToken.None);
        }

        internal async Task<T> RunInRequestScopeAsync<T>(IFhirRequestContext context, Func<Task<T>> operation)
        {
            var previousRequest = _fhirRequestContextAccessor.RequestContext;
            try
            {
                _fhirRequestContextAccessor.RequestContext = context;
                return await operation();
            }
            finally
            {
                _fhirRequestContextAccessor.RequestContext = previousRequest;
            }
        }

        protected SqlConnection GetSqlConnection(string connectionString)
        {
            var connectionBuilder = new SqlConnectionStringBuilder(connectionString);
            var result = new SqlConnection(connectionBuilder.ToString());
            return result;
        }

        object IServiceProvider.GetService(Type serviceType)
        {
            if (serviceType == typeof(IFhirDataStore))
            {
                return _fhirDataStore;
            }

            if (serviceType == typeof(IFhirOperationDataStore))
            {
                return _fhirOperationDataStore;
            }

            if (serviceType == typeof(SqlServerFhirOperationDataStore))
            {
                return _sqlServerFhirOperationDataStore;
            }

            if (serviceType == typeof(IFhirStorageTestHelper))
            {
                return _testHelper;
            }

            if (serviceType == typeof(ISqlServerFhirStorageTestHelper))
            {
                return _testHelper;
            }

            if (serviceType == typeof(ITransactionHandler))
            {
                return SqlTransactionHandler;
            }

            if (serviceType == typeof(ISearchParameterStatusDataStore))
            {
                return SqlServerSearchParameterStatusDataStore;
            }

            if (serviceType == typeof(FilebasedSearchParameterStatusDataStore))
            {
                return _filebasedSearchParameterStatusDataStore;
            }

            if (serviceType == typeof(ISearchService))
            {
                return _searchService;
            }

            if (serviceType == typeof(SearchParameterDefinitionManager))
            {
                return _searchParameterDefinitionManager;
            }

            if (serviceType == typeof(SupportedSearchParameterDefinitionManager))
            {
                return _supportedSearchParameterDefinitionManager;
            }

            if (serviceType == typeof(SchemaUpgradeRunner))
            {
                return _schemaUpgradeRunner;
            }

            if (serviceType == typeof(SearchParameterStatusManager))
            {
                return _searchParameterStatusManager;
            }

            if (serviceType == typeof(RequestContextAccessor<IFhirRequestContext>))
            {
                return _fhirRequestContextAccessor;
            }

            if (serviceType == typeof(IQueueClient))
            {
                return _sqlQueueClient;
            }

            if (serviceType == typeof(TestQueueClient))
            {
                return _testQueueClient;
            }

            if (serviceType == typeof(TestSqlHashCalculator))
            {
                return SqlQueryHashCalculator as TestSqlHashCalculator;
            }

            if (serviceType == typeof(ScopedCache<CustomQueryProcedures>))
            {
                return CustomQueries;
            }

            if (serviceType == typeof(FakeTimeProvider))
            {
                return CacheTimeProvider;
            }

            if (serviceType == typeof(FhirSqlServerConfiguration))
            {
                return _fhirSqlConfiguration;
            }

            return null;
        }
    }
}
