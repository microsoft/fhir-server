// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Medino;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Caching;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Partitions;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Features.Caching;
using Microsoft.Health.Fhir.SqlServer.Features.Partitions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.ValueSets;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Client;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search
{
    /// <summary>
    /// Unit tests for SqlServerSearchService.
    /// Tests core functionality including sorting, surrogate ID ranges, and resource type queries.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class SqlServerSearchServiceTests
    {
        private readonly ISearchOptionsFactory _searchOptionsFactory;
        private readonly IFhirDataStore _fhirDataStore;
        private readonly ISqlServerFhirModel _model;
        private readonly SearchParamTableExpressionQueryGeneratorFactory _queryGeneratorFactory;
        private readonly ISqlRetryService _sqlRetryService;
        private readonly SchemaInformation _schemaInformation;
        private readonly ICompressedRawResourceConverter _compressedRawResourceConverter;
        private readonly RequestContextAccessor<IFhirRequestContext> _requestContextAccessor;
        private readonly ISqlQueryHashCalculator _queryHashCalculator;
        private readonly ScopedCache<SkewedSearchParameters> _skewedSearchParameters;
        private readonly ScopedCache<ExistingResourceSearchParamStats> _existingStats;
        private readonly ScopedCache<CustomQueryProcedures> _customQueries;
        private readonly ScopedCache<DatabaseParameters> _databaseParameters;
        private readonly SqlServerSearchService _searchService;
        private readonly CoreFeatureConfiguration _coreFeatureConfiguration = new CoreFeatureConfiguration();

        public SqlServerSearchServiceTests()
        {
            _searchOptionsFactory = Substitute.For<ISearchOptionsFactory>();
            _fhirDataStore = Substitute.For<IFhirDataStore>();
            _model = Substitute.For<ISqlServerFhirModel>();
            _queryGeneratorFactory = new SearchParamTableExpressionQueryGeneratorFactory(new SearchParameterToSearchValueTypeMap());
            _sqlRetryService = Substitute.For<ISqlRetryService>();
            _compressedRawResourceConverter = Substitute.For<ICompressedRawResourceConverter>();
            _requestContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            _requestContextAccessor.RequestContext.Partition.Returns(new SqlPartitionInfo { Id = "partition-a", Database = "database-a" });
            _queryHashCalculator = Substitute.For<ISqlQueryHashCalculator>();
            _skewedSearchParameters = new ScopedCache<SkewedSearchParameters>(TestPartitionCache<SkewedSearchParameters>.Returning(SkewedSearchParameters.None), _requestContextAccessor);
            _existingStats = new ScopedCache<ExistingResourceSearchParamStats>(TestPartitionCache<ExistingResourceSearchParamStats>.Returning(new ExistingResourceSearchParamStats([])), _requestContextAccessor);
            _customQueries = new ScopedCache<CustomQueryProcedures>(
                TestPartitionCache<CustomQueryProcedures>.Returning(CustomQueryProcedures.Create([])),
                _requestContextAccessor);
            _databaseParameters = new ScopedCache<DatabaseParameters>(
                TestPartitionCache<DatabaseParameters>.Returning(DatabaseParameters.Empty),
                _requestContextAccessor);

            var config = new SqlServerDataStoreConfiguration
            {
                CommandTimeout = TimeSpan.FromSeconds(30),
            };

            var fhirConfig = new FhirSqlServerConfiguration();

            _schemaInformation = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max);

            // Create concrete instances of rewriters with required dependencies
            var sqlRootExpressionRewriter = new SqlRootExpressionRewriter(_queryGeneratorFactory);
            var chainFlatteningRewriter = new ChainFlatteningRewriter(_queryGeneratorFactory);
            var sortRewriter = new SortRewriter(_queryGeneratorFactory);
            var partitionEliminationRewriter = new PartitionEliminationRewriter(_model, () => Substitute.For<ISearchParameterDefinitionManager>());
            var compartmentDefinitionManager = Substitute.For<ICompartmentDefinitionManager>();
            var searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
            var compartmentSearchRewriter = new SqlCompartmentSearchRewriter(
                new Lazy<ICompartmentDefinitionManager>(() => compartmentDefinitionManager),
                new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager));
            var smartCompartmentSearchRewriter = new SmartCompartmentSearchRewriter(
                compartmentSearchRewriter,
                new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager),
                Options.Create(new CoreFeatureConfiguration()));

            _searchService = new SqlServerSearchService(
                _searchOptionsFactory,
                _fhirDataStore,
                _model,
                sqlRootExpressionRewriter,
                new InstantDateTimeRewriter(),
                chainFlatteningRewriter,
                sortRewriter,
                partitionEliminationRewriter,
                compartmentSearchRewriter,
                smartCompartmentSearchRewriter,
                _queryGeneratorFactory,
                _sqlRetryService,
                Options.Create(config),
                fhirConfig,
                new ScopedCache<SchemaInformation>(TestPartitionCache<SchemaInformation>.Returning(_schemaInformation), _requestContextAccessor),
                _requestContextAccessor,
                _compressedRawResourceConverter,
                _queryHashCalculator,
                _skewedSearchParameters,
                _existingStats,
                _customQueries,
                _databaseParameters,
                Options.Create(_coreFeatureConfiguration),
                NullLogger<SqlServerSearchService>.Instance);
        }

        [Theory]
        [InlineData(3, 4)]
        [InlineData(1000, 1001)]
        [InlineData(1000, int.MaxValue)]
        public async Task GivenIncludesReplayExceedingConfiguredPageLimit_WhenSearched_ThenRejectedBeforeSql(int configuredLimit, int replaySize)
        {
            // Arrange
            _coreFeatureConfiguration.MaxItemCountPerSearch = configuredLimit;
            var options = new SearchOptions
            {
                MaxItemCount = 1,
                Sort = Array.Empty<(SearchParameterInfo, Core.Features.Search.SortOrder)>(),
                UnsupportedSearchParams = Array.Empty<Tuple<string, string>>(),
                IncludesContinuationToken = new IncludesContinuationToken(
                    new object[] { (short)10, 100L, 300L, null, null, false, null, null, replaySize }).ToJson(),
            };

            // Act and Assert
            await Assert.ThrowsAsync<BadRequestException>(() => _searchService.SearchAsync(options, CancellationToken.None));
            Assert.Empty(_sqlRetryService.ReceivedCalls());
        }

        [Theory]
        [InlineData("[10,100,300,null,null,false,null,null,3]")]
        [InlineData("[10,100,300,10,250,true,null,null,3]")]
        public async Task GivenIncludesCountWithoutIncludeExpressions_WhenSearched_ThenZeroIsReturnedWithoutSql(string includesToken)
        {
            // Arrange
            var options = new SearchOptions
            {
                CountOnly = true,
                MaxItemCount = 1,
                Sort = Array.Empty<(SearchParameterInfo, Core.Features.Search.SortOrder)>(),
                UnsupportedSearchParams = Array.Empty<Tuple<string, string>>(),
                IncludesContinuationToken = includesToken,
            };

            // Act
            SearchResult result = await _searchService.SearchAsync(options, CancellationToken.None);

            // Assert
            Assert.Equal(0, result.TotalCount);
            Assert.Empty(result.Results);
            Assert.Null(result.IncludesContinuationToken);
            Assert.Empty(_sqlRetryService.ReceivedCalls());
        }

        [Fact]
        public async Task GivenIncludesCountWithInvalidIncludesToken_WhenSearched_ThenRejectedBeforeSql()
        {
            // Arrange
            var options = new SearchOptions
            {
                CountOnly = true,
                MaxItemCount = 1,
                Sort = Array.Empty<(SearchParameterInfo, Core.Features.Search.SortOrder)>(),
                UnsupportedSearchParams = Array.Empty<Tuple<string, string>>(),
                IncludesContinuationToken = "not-a-token",
            };

            // Act and Assert
            await Assert.ThrowsAsync<BadRequestException>(() => _searchService.SearchAsync(options, CancellationToken.None));
            Assert.Empty(_sqlRetryService.ReceivedCalls());
        }

        [Theory]
        [InlineData("[0,0]")]
        [InlineData("[-1,0]")]
        [InlineData("[151,0]")]
        public async Task GivenAContinuationTokenWithAnOutOfRangeResourceTypeId_WhenSearched_ThenRejectedBeforeSql(string continuationToken)
        {
            // Arrange
            _model.ResourceTypeIdRange.Returns(((short)1, (short)150));
            var options = new SearchOptions
            {
                MaxItemCount = 10,
                Sort = Array.Empty<(SearchParameterInfo, Core.Features.Search.SortOrder)>(),
                UnsupportedSearchParams = Array.Empty<Tuple<string, string>>(),
                ContinuationToken = continuationToken,
            };

            // Act and Assert
            await Assert.ThrowsAsync<BadRequestException>(() => _searchService.SearchAsync(options, CancellationToken.None));
            Assert.Empty(_sqlRetryService.ReceivedCalls());
        }

        [Theory]
        [InlineData(SqlErrorCodes.TimeoutExpired)]
        [InlineData(1222)]
        [InlineData(701)]
        [InlineData(1105)]
        [InlineData(1204)]
        [InlineData(8645)]
        [InlineData(8651)]
        [InlineData(10928)]
        [InlineData(10929)]
        [InlineData(40501)]
        [InlineData(49918)]
        public async Task GivenIncludesCountWithTerminalSqlException_WhenSearched_ThenKnownFailureIsTranslated(int sqlErrorCode)
        {
            // Arrange
            var sqlException = CreateSqlException(sqlErrorCode, "terminal include count failure");
            var searchService = CreateSearchService(CreateConcreteModel(_sqlRetryService));
            _sqlRetryService.ExecuteSql(
                Arg.Any<Func<SqlConnection, CancellationToken, SqlException, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<Func<SqlException, bool>>())
                .Returns(_ => throw sqlException);

            var options = CreateIncludesCountOptions(CreateIncludesExpression(CreateInclude("Patient", "Observation", reversed: false, iterate: false)));

            // Act
            Exception exception;
            if (sqlErrorCode is SqlErrorCodes.TimeoutExpired or 1222)
            {
                exception = await Assert.ThrowsAsync<RequestTimeoutException>(() => searchService.SearchAsync(options, CancellationToken.None));
            }
            else
            {
                exception = await Assert.ThrowsAsync<ServiceUnavailableException>(() => searchService.SearchAsync(options, CancellationToken.None));
            }

            // Assert
            Assert.Same(sqlException, exception.InnerException);
            Assert.Equal(
                sqlErrorCode is SqlErrorCodes.TimeoutExpired or 1222
                    ? Microsoft.Health.Fhir.SqlServer.Resources.ExecutionTimeoutExpired
                    : Microsoft.Health.Fhir.SqlServer.Resources.IncludesCountResourceExhausted,
                exception.Message);
            Assert.Equal(sqlErrorCode, ((SqlException)exception.InnerException).Number);
            await _sqlRetryService.Received(1)
                .ExecuteSql(
                    Arg.Any<Func<SqlConnection, CancellationToken, SqlException, Task>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>(),
                    Arg.Is<Func<SqlException, bool>>(shouldNotRetry =>
                        shouldNotRetry != null &&
                        shouldNotRetry(sqlException) == (sqlErrorCode != SqlErrorCodes.TimeoutExpired && sqlErrorCode != 1222)));
        }

        [Theory]
        [InlineData(102)]
        [InlineData(229)]
        [InlineData(1205)]
        [InlineData(8623)]
        public async Task GivenIncludesCountWithUnrecognizedSqlException_WhenSearched_ThenOriginalExceptionIsPreserved(int sqlErrorCode)
        {
            // Arrange
            var sqlException = CreateSqlException(sqlErrorCode, "unrelated include count failure");
            var searchService = CreateSearchService(CreateConcreteModel(_sqlRetryService));
            _sqlRetryService.ExecuteSql(
                Arg.Any<Func<SqlConnection, CancellationToken, SqlException, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<Func<SqlException, bool>>())
                .Returns(_ => throw sqlException);

            var options = CreateIncludesCountOptions(CreateIncludesExpression(CreateInclude("Patient", "Observation", reversed: false, iterate: false)));

            // Act
            var exception = await Assert.ThrowsAsync<SqlException>(() => searchService.SearchAsync(options, CancellationToken.None));

            // Assert
            Assert.Same(sqlException, exception);
            Assert.Equal(sqlErrorCode, exception.Number);
            await _sqlRetryService.Received(1)
                .ExecuteSql(
                    Arg.Any<Func<SqlConnection, CancellationToken, SqlException, Task>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>(),
                    Arg.Is<Func<SqlException, bool>>(shouldNotRetry =>
                        shouldNotRetry != null && !shouldNotRetry(sqlException)));
        }

        [Theory]
        [InlineData(SqlErrorCodes.TimeoutExpired)]
        [InlineData(701)]
        public async Task GivenNonCountIncludesSearchWithTerminalSqlException_WhenSearched_ThenOriginalSqlExceptionIsPreserved(int sqlErrorCode)
        {
            // Arrange
            var sqlException = CreateSqlException(sqlErrorCode, "non-count include failure");
            var searchService = CreateSearchService(CreateConcreteModel(_sqlRetryService));
            _sqlRetryService.ExecuteSql(
                Arg.Any<Func<SqlConnection, CancellationToken, SqlException, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<Func<SqlException, bool>>())
                .Returns(_ => throw sqlException);

            var options = CreateIncludesCountOptions(CreateIncludesExpression(CreateInclude("Patient", "Observation", reversed: false, iterate: false)), countOnly: false);

            // Act
            var exception = await Assert.ThrowsAsync<SqlException>(() => searchService.SearchAsync(options, CancellationToken.None));

            // Assert
            Assert.Same(sqlException, exception);
            Assert.Equal(sqlErrorCode, exception.Number);
            await _sqlRetryService.Received(1)
                .ExecuteSql(
                    Arg.Any<Func<SqlConnection, CancellationToken, SqlException, Task>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>(),
                    Arg.Is<Func<SqlException, bool>>(shouldNotRetry =>
                        shouldNotRetry != null && !shouldNotRetry(sqlException)));
        }

        [Theory]
        [InlineData(SqlErrorCodes.TimeoutExpired)]
        [InlineData(701)]
        public async Task GivenRegularCountSearchWithTerminalSqlException_WhenSearched_ThenOriginalSqlExceptionIsPreserved(int sqlErrorCode)
        {
            // Arrange
            var sqlException = CreateSqlException(sqlErrorCode, "regular count failure");
            var searchService = CreateSearchService(CreateConcreteModel(_sqlRetryService));
            _sqlRetryService.ExecuteSql(
                Arg.Any<Func<SqlConnection, CancellationToken, SqlException, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>())
                .Returns(_ => throw sqlException);

            var options = new SearchOptions
            {
                CountOnly = true,
                MaxItemCount = 11,
                Sort = Array.Empty<(SearchParameterInfo, Core.Features.Search.SortOrder)>(),
                UnsupportedSearchParams = Array.Empty<Tuple<string, string>>(),
            };

            // Act
            var exception = await Assert.ThrowsAsync<SqlException>(() => searchService.SearchAsync(options, CancellationToken.None));

            // Assert
            Assert.Same(sqlException, exception);
            Assert.Equal(sqlErrorCode, exception.Number);
        }

        [Fact]
        public async Task GivenCountOnlyIncludesSearch_WhenOperationIsCanceled_ThenCancellationIsPreserved()
        {
            // Arrange
            using var cts = new CancellationTokenSource();
            var searchService = CreateSearchService(CreateConcreteModel(_sqlRetryService));
            var operationCanceledException = new OperationCanceledException(cts.Token);
            _sqlRetryService.ExecuteSql(
                Arg.Any<Func<SqlConnection, CancellationToken, SqlException, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<Func<SqlException, bool>>())
                .Returns(_ => throw operationCanceledException);

            var options = CreateIncludesCountOptions(CreateIncludesExpression(CreateInclude("Patient", "Observation", reversed: false, iterate: false)));

            // Act
            var exception = await Assert.ThrowsAsync<OperationCanceledException>(() => searchService.SearchAsync(options, cts.Token));

            // Assert
            Assert.Same(operationCanceledException, exception);
            Assert.Equal(cts.Token, exception.CancellationToken);
        }

        [Theory]
        [InlineData("partition-a", "FROM [database-a].[dbo].[Resource]", false)]
        [InlineData("partition-b", "FROM [database-b].[dbo].[Resource]", false)]
        [InlineData(null, "FROM dbo.Resource", false)]
        [InlineData("partition-a", "FROM [database-a].[dbo].[Resource]", true)]
        [InlineData("partition-b", "FROM [database-b].[dbo].[Resource]", true)]
        [InlineData(null, "FROM dbo.Resource", true)]
        public async Task GivenRequestPartition_WhenSearchSqlIsGenerated_ThenConfiguredDatabaseIsUsed(string partitionId, string expectedTable, bool includesOperation)
        {
            // Arrange
            var context = Substitute.For<IFhirRequestContext>();
            context.Partition.Returns(partitionId == null ? null : new SqlPartitionInfo { Id = partitionId, Database = partitionId.Replace("partition", "database", StringComparison.Ordinal) });
            _requestContextAccessor.RequestContext.Returns(context);
            _schemaInformation.Current = SchemaVersionConstants.Max;
            var service = CreateSearchService(CreateConcreteModel(_sqlRetryService));
            service.StoredProcedureLayerIsEnabled = false;
            ExecuteSqlCallbacks();
            string generatedSql = null;
            var stopBeforeExecution = new OperationCanceledException("Query captured before database execution.");
            _queryHashCalculator.CalculateHash(Arg.Any<string>()).Returns(call =>
            {
                generatedSql = call.Arg<string>();
                throw stopBeforeExecution;
            });
            var options = includesOperation
                ? CreateIncludesCountOptions(CreateIncludesExpression(CreateInclude("Patient", "Observation", reversed: false, iterate: false)))
                : new SearchOptions { CountOnly = true, Sort = [], UnsupportedSearchParams = [] };

            // Act
            var exception = await Assert.ThrowsAsync<OperationCanceledException>(() => service.SearchAsync(options, CancellationToken.None));

            // Assert
            Assert.Same(stopBeforeExecution, exception);
            Assert.NotNull(generatedSql);
            Assert.Contains(expectedTable, generatedSql, StringComparison.Ordinal);
            if (partitionId != null)
            {
                Assert.DoesNotContain("dbo.", generatedSql, StringComparison.Ordinal);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenNoConfiguredPartitions_WhenSearchSqlIsGenerated_ThenTwoPartTableNamesAreUsed(bool includesOperation)
        {
            // Arrange
            var context = Substitute.For<IFhirRequestContext>();
            context.Partition.Returns((IPartitionInfo)null);
            _requestContextAccessor.RequestContext.Returns(context);
            _schemaInformation.Current = SchemaVersionConstants.Max;
            var service = CreateSearchService(CreateConcreteModel(_sqlRetryService));
            service.StoredProcedureLayerIsEnabled = false;
            ExecuteSqlCallbacks();
            string generatedSql = null;
            var stopBeforeExecution = new OperationCanceledException("Query captured before database execution.");
            _queryHashCalculator.CalculateHash(Arg.Any<string>()).Returns(call =>
            {
                generatedSql = call.Arg<string>();
                throw stopBeforeExecution;
            });
            var options = includesOperation
                ? CreateIncludesCountOptions(CreateIncludesExpression(CreateInclude("Patient", "Observation", reversed: false, iterate: false)))
                : new SearchOptions { CountOnly = true, Sort = [], UnsupportedSearchParams = [] };

            // Act
            var exception = await Assert.ThrowsAsync<OperationCanceledException>(() => service.SearchAsync(options, CancellationToken.None));

            // Assert
            Assert.Same(stopBeforeExecution, exception);
            Assert.Contains("FROM dbo.Resource", generatedSql, StringComparison.Ordinal);
            Assert.DoesNotContain("[dbo]", generatedSql, StringComparison.Ordinal);
        }

        [Fact]
        public async Task GivenChangingRequestContexts_WhenGeneratingQueries_ThenPartitionDatabaseIsNotRetainedBetweenRequests()
        {
            // Arrange
            _schemaInformation.Current = SchemaVersionConstants.Max;
            var service = CreateSearchService(CreateConcreteModel(_sqlRetryService));
            service.StoredProcedureLayerIsEnabled = false;
            ExecuteSqlCallbacks();
            string generatedSql = null;
            _queryHashCalculator.CalculateHash(Arg.Any<string>()).Returns(call =>
            {
                generatedSql = call.Arg<string>();
                throw new OperationCanceledException("Query captured before database execution.");
            });
            var options = new SearchOptions { CountOnly = true, Sort = [], UnsupportedSearchParams = [] };

            foreach (var (partitionId, table) in new[]
            {
                ("partition-a", "[database-a].[dbo].[Resource]"),
                ("partition-b", "[database-b].[dbo].[Resource]"),
                (null, "dbo.Resource"),
            })
            {
                var context = partitionId == null ? null : Substitute.For<IFhirRequestContext>();
                if (context != null)
                {
                    context.Partition.Returns(new SqlPartitionInfo { Id = partitionId, Database = partitionId.Replace("partition", "database", StringComparison.Ordinal) });
                }

                _requestContextAccessor.RequestContext.Returns(context);

                // Act
                await Assert.ThrowsAsync<OperationCanceledException>(() => service.SearchAsync(options, CancellationToken.None));

                // Assert
                Assert.Contains("FROM " + table, generatedSql, StringComparison.Ordinal);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenPartitionsOnDifferentSchemaVersions_WhenSearchSqlIsGenerated_ThenEachPartitionsSchemaIsUsed(bool includesOperation)
        {
            // Arrange
            var schemas = new Dictionary<string, SchemaInformation>
            {
                ["partition-a"] = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max) { Current = SchemaVersionConstants.Max },
                ["partition-b"] = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max) { Current = SchemaVersionConstants.SearchParameterHashSchemaVersion - 1 },
            };
            var schemaCache = new ScopedCache<SchemaInformation>(
                new TestPartitionCache<SchemaInformation>((partition, _, _) => new ValueTask<SchemaInformation>(schemas[partition.Id])),
                _requestContextAccessor);
            var service = CreateSearchService(CreateConcreteModel(_sqlRetryService), schemaInformation: schemaCache);
            service.StoredProcedureLayerIsEnabled = false;
            ExecuteSqlCallbacks();
            string generatedSql = null;
            _queryHashCalculator.CalculateHash(Arg.Any<string>()).Returns(call =>
            {
                generatedSql = call.Arg<string>();
                throw new OperationCanceledException("Query captured before database execution.");
            });

            var sqlByPartition = new Dictionary<string, string>();
            foreach (string partitionId in schemas.Keys)
            {
                var context = Substitute.For<IFhirRequestContext>();
                context.Partition.Returns(new SqlPartitionInfo { Id = partitionId, Database = partitionId.Replace("partition", "database", StringComparison.Ordinal) });
                _requestContextAccessor.RequestContext.Returns(context);
                var options = includesOperation
                    ? CreateIncludesCountOptions(CreateIncludesExpression(CreateInclude("Patient", "Observation", reversed: false, iterate: false)), countOnly: false)
                    : new SearchOptions { MaxItemCount = 10, Sort = [], UnsupportedSearchParams = [], ResourceVersionTypes = ResourceVersionType.Latest };

                // Act
                generatedSql = null;
                await Assert.ThrowsAsync<OperationCanceledException>(() => service.SearchAsync(options, CancellationToken.None));
                sqlByPartition[partitionId] = generatedSql;
            }

            // Assert: the SearchParamHash column exists only from SearchParameterHashSchemaVersion on.
            Assert.Contains("SearchParamHash", sqlByPartition["partition-a"], StringComparison.Ordinal);
            Assert.DoesNotContain("SearchParamHash", sqlByPartition["partition-b"], StringComparison.Ordinal);
        }

        private void ExecuteSqlCallbacks()
        {
            _sqlRetryService.ExecuteSql(
                Arg.Any<Func<SqlConnection, CancellationToken, SqlException, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<Func<SqlException, bool>>())
                .Returns(async call =>
                {
                    using var connection = new SqlConnection();
                    await call.ArgAt<Func<SqlConnection, CancellationToken, SqlException, Task>>(0)(connection, call.Arg<CancellationToken>(), null);
                });
        }

        // The guard must fail closed only when a compartment-bound caller reaches other resources (include or chain)
        // without a compartment authorization context; plain searches and non-compartment callers must proceed.
        [Theory]
        [InlineData("include", true, "Patient")]
        [InlineData("chain", true, "Patient")]
        [InlineData("none", false, "Patient")]
        [InlineData("include", false, null)]
        public async Task GivenCompartmentBoundCallerWithoutCompartmentScope_WhenSearchIsRun_ThenGuardFailsClosedOnlyForChainOrInclude(string shape, bool shouldThrow, string compartmentResourceType)
        {
            // Arrange
            var fhirRequestContext = Substitute.For<IFhirRequestContext>();
            fhirRequestContext.Properties.Returns(new Dictionary<string, object>());
            fhirRequestContext.AccessControlContext.Returns(new AccessControlContext { CompartmentResourceType = compartmentResourceType });
            fhirRequestContext.Partition.Returns((IPartitionInfo)null);
            _requestContextAccessor.RequestContext.Returns(fhirRequestContext);

            var searchService = CreateSearchService(CreateConcreteModel(_sqlRetryService));
            var options = CreateIncludesCountOptions(CreateGuardTestExpression(shape));

            if (shouldThrow)
            {
                // Act
                await Assert.ThrowsAsync<InvalidOperationException>(() => searchService.SearchAsync(options, CancellationToken.None));

                // Assert
                await _sqlRetryService.DidNotReceiveWithAnyArgs().ExecuteSql(
                    Arg.Any<Func<SqlConnection, CancellationToken, SqlException, Task>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>(),
                    Arg.Any<Func<SqlException, bool>>());
            }
            else
            {
                // Act
                Exception exception = await Record.ExceptionAsync(() => searchService.SearchAsync(options, CancellationToken.None));

                // Assert
                Assert.IsNotType<InvalidOperationException>(exception);
            }
        }

        private static SqlServerFhirModel CreateConcreteModel(ISqlRetryService sqlRetryService)
        {
            var schemaInfo = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max)
            {
                Current = SchemaVersionConstants.Max,
            };

            var model = new SqlServerFhirModel(
                schemaInfo,
                Substitute.For<ISearchParameterDefinitionManager>(),
                () => Substitute.For<FilebasedSearchParameterStatusDataStore>(Substitute.For<ISearchParameterDefinitionManager>(), Substitute.For<IModelInfoProvider>()),
                Options.Create(new SecurityConfiguration()),
                Substitute.For<IScopeProvider<SqlConnectionWrapperFactory>>(),
                Substitute.For<IMediator>(),
                sqlRetryService,
                ResourceIdPolicy.Standard,
                NullLogger<SqlServerFhirModel>.Instance);

            typeof(SqlServerFhirModel)
                .GetField("_resourceTypeToId", BindingFlags.NonPublic | BindingFlags.Instance)
                ?.SetValue(model, new Dictionary<string, short>(StringComparer.Ordinal)
                {
                    ["Patient"] = 1,
                    ["Observation"] = 2,
                });

            typeof(SqlServerFhirModel)
                .GetField("_resourceTypeIdToTypeName", BindingFlags.NonPublic | BindingFlags.Instance)
                ?.SetValue(model, new Dictionary<short, string>
                {
                    [1] = "Patient",
                    [2] = "Observation",
                });

            typeof(SqlServerFhirModel)
                .GetField("_highestInitializedVersion", BindingFlags.NonPublic | BindingFlags.Instance)
                ?.SetValue(model, schemaInfo.Current);

            typeof(SqlServerFhirModel)
                .GetField("_resourceTypeIdRange", BindingFlags.NonPublic | BindingFlags.Instance)
                ?.SetValue(model, ((short)1, (short)2));

            typeof(SqlServerFhirModel)
                .GetField("_searchParamUriToId", BindingFlags.NonPublic | BindingFlags.Instance)
                ?.SetValue(model, new Dictionary<Uri, short>
                {
                    [new Uri("http://hl7.org/fhir/SearchParameter/reference")] = 40,
                });

            return model;
        }

        [Fact]
        public async Task GivenTheCustomQueryCacheFailsToLoad_WhenSearching_ThenSearchContinuesWithoutCustomQueries()
        {
            // Arrange
            var failingCache = new ScopedCache<CustomQueryProcedures>(
                new TestPartitionCache<CustomQueryProcedures>((_, _, _) => throw new InvalidOperationException("load failed")),
                _requestContextAccessor);
            SqlServerSearchService searchService = CreateSearchService(CreateConcreteModel(_sqlRetryService), failingCache);

            // Act
            CustomQueryProcedures customQueries = await searchService.GetCustomQueriesAsync(CancellationToken.None);

            // Assert
            Assert.Null(customQueries);
        }

        [Fact]
        public async Task GivenTheSearchIsCancelled_WhenLoadingCustomQueries_ThenTheCancellationPropagates()
        {
            // Arrange
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            var cancellingCache = new ScopedCache<CustomQueryProcedures>(
                new TestPartitionCache<CustomQueryProcedures>((_, _, ct) => throw new OperationCanceledException(ct)),
                _requestContextAccessor);
            SqlServerSearchService searchService = CreateSearchService(CreateConcreteModel(_sqlRetryService), cancellingCache);

            // Act / Assert
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => searchService.GetCustomQueriesAsync(cancellation.Token));
        }

        [Theory]
        [InlineData("http://hl7.org/fhir/SearchParameter/skewed", false, false)]
        [InlineData("http://hl7.org/fhir/SearchParameter/other", false, true)]
        [InlineData("http://hl7.org/fhir/SearchParameter/skewed", true, true)] // until skewed parameters load, plans are reused
        public async Task GivenSkewedSearchParameters_WhenCheckingQueryPlanReuse_ThenOnlyASearchOnASkewedParameterDoesNotReuseThePlan(string searchParameterUrl, bool loadFails, bool expected)
        {
            // Arrange
            var skewedSearchParameters = new ScopedCache<SkewedSearchParameters>(
                new TestPartitionCache<SkewedSearchParameters>((_, _, _) => loadFails
                    ? throw new InvalidOperationException("load failed")
                    : new ValueTask<SkewedSearchParameters>(new SkewedSearchParameters(["http://hl7.org/fhir/SearchParameter/skewed"]))),
                _requestContextAccessor);
            SqlServerSearchService searchService = CreateSearchService(CreateConcreteModel(_sqlRetryService), skewedSearchParameters: skewedSearchParameters);
            var searchOptions = new SearchOptions
            {
                Sort = Array.Empty<(SearchParameterInfo, Core.Features.Search.SortOrder)>(),
                SearchParameters = [new SearchParameterInfo("code", "code", SearchParamType.Token, new Uri(searchParameterUrl))],
            };

            // Act
            bool canReuseQueryPlan = await searchService.CanReuseQueryPlanAsync(searchOptions, CancellationToken.None);

            // Assert
            Assert.Equal(expected, canReuseQueryPlan);
        }

        [Theory]
        [InlineData(5001, null, null, true)] // defaults: threshold 5000 ms, logging enabled
        [InlineData(5000, null, null, false)] // must exceed the threshold
        [InlineData(1500, 1000d, null, true)] // threshold from dbo.Parameters
        [InlineData(6000, 10000d, null, false)]
        [InlineData(6000, null, 0d, false)] // logging turned off
        public void GivenAQueryDuration_WhenCheckingIfLongRunning_ThenTheThresholdAndFlagFromParametersApply(long elapsedMilliseconds, double? threshold, double? enabled, bool expected)
        {
            // Arrange
            var numbers = new Dictionary<string, double>();
            if (threshold.HasValue)
            {
                numbers[SqlServerSearchService.LongRunningQueryDetailsThresholdId] = threshold.Value;
            }

            if (enabled.HasValue)
            {
                numbers[SqlServerSearchService.LongRunningQueryDetailsParameterId] = enabled.Value;
            }

            // Act
            bool isLongRunning = SqlServerSearchService.IsLongRunning(new DatabaseParameters(numbers, new Dictionary<string, string>()), elapsedMilliseconds);

            // Assert
            Assert.Equal(expected, isLongRunning);
        }

        private SqlServerSearchService CreateSearchService(
            ISqlServerFhirModel model,
            ScopedCache<CustomQueryProcedures> customQueries = null,
            ScopedCache<SkewedSearchParameters> skewedSearchParameters = null,
            ScopedCache<SchemaInformation> schemaInformation = null)
        {
            var sqlRootExpressionRewriter = new SqlRootExpressionRewriter(_queryGeneratorFactory);
            var chainFlatteningRewriter = new ChainFlatteningRewriter(_queryGeneratorFactory);
            var sortRewriter = new SortRewriter(_queryGeneratorFactory);
            var compartmentDefinitionManager = Substitute.For<ICompartmentDefinitionManager>();
            var searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
            searchParameterDefinitionManager.GetSearchParameter(KnownResourceTypes.Resource, SearchParameterNames.ResourceType)
                .Returns(SearchParameterInfo.ResourceTypeSearchParameter);
            var partitionEliminationRewriter = new PartitionEliminationRewriter(model, () => searchParameterDefinitionManager);
            var compartmentSearchRewriter = new SqlCompartmentSearchRewriter(
                new Lazy<ICompartmentDefinitionManager>(() => compartmentDefinitionManager),
                new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager));
            var smartCompartmentSearchRewriter = new SmartCompartmentSearchRewriter(
                compartmentSearchRewriter,
                new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager),
                Options.Create(new CoreFeatureConfiguration()));

            return new SqlServerSearchService(
                _searchOptionsFactory,
                _fhirDataStore,
                model,
                sqlRootExpressionRewriter,
                new InstantDateTimeRewriter(),
                chainFlatteningRewriter,
                sortRewriter,
                partitionEliminationRewriter,
                compartmentSearchRewriter,
                smartCompartmentSearchRewriter,
                _queryGeneratorFactory,
                _sqlRetryService,
                Options.Create(new SqlServerDataStoreConfiguration { CommandTimeout = TimeSpan.FromSeconds(30) }),
                new FhirSqlServerConfiguration(),
                schemaInformation ?? new ScopedCache<SchemaInformation>(TestPartitionCache<SchemaInformation>.Returning(_schemaInformation), _requestContextAccessor),
                _requestContextAccessor,
                _compressedRawResourceConverter,
                _queryHashCalculator,
                skewedSearchParameters ?? _skewedSearchParameters,
                _existingStats,
                customQueries ?? _customQueries,
                _databaseParameters,
                Options.Create(_coreFeatureConfiguration),
                NullLogger<SqlServerSearchService>.Instance);
        }

        private static SearchOptions CreateIncludesCountOptions(Expression includeExpression, bool countOnly = true)
        {
            return new SearchOptions
            {
                CountOnly = countOnly,
                Expression = includeExpression,
                IncludeCount = 10,
                MaxItemCount = 11,
                IncludesContinuationToken = new IncludesContinuationToken(new object[] { (short)10, 100L, 300L, null, null, false, null, null, 3 }).ToJson(),
                Sort = Array.Empty<(SearchParameterInfo, Core.Features.Search.SortOrder)>(),
                UnsupportedSearchParams = Array.Empty<Tuple<string, string>>(),
                ResourceVersionTypes = ResourceVersionType.Latest,
            };
        }

        private static IncludeExpression CreateInclude(string sourceType, string targetType, bool reversed, bool iterate)
        {
            var parameter = new SearchParameterInfo("reference", "reference", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/reference"), null, null, [targetType]);
            return new IncludeExpression([sourceType], parameter, sourceType, targetType, null, wildCard: false, reversed: reversed, iterate: iterate);
        }

        /// <summary>
        /// Builds the search expression in the same shape the search layer hands to the SQL data store: a
        /// Core <see cref="Expression"/>. SqlServerSearchService owns the translation into a SqlRootExpression,
        /// so the test must not pre-translate it.
        /// </summary>
        private static Expression CreateIncludesExpression(params IncludeExpression[] includes)
        {
            return Expression.And(
                new Expression[]
                {
                    Expression.SearchParameter(
                        SearchParameterInfo.ResourceTypeSearchParameter,
                        Expression.Equals(FieldName.TokenCode, null, "Patient")),
                }.Concat(includes).ToArray());
        }

        private static Expression CreateGuardTestExpression(string shape)
        {
            switch (shape)
            {
                case "include":
                    return CreateIncludesExpression(CreateInclude("Patient", "Observation", reversed: false, iterate: false));
                case "chain":
                    var reference = new SearchParameterInfo("subject", "subject", SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"), null, null, ["Patient"]);
                    return Expression.And(
                        Expression.SearchParameter(
                            SearchParameterInfo.ResourceTypeSearchParameter,
                            Expression.Equals(FieldName.TokenCode, null, "Patient")),
                        Expression.Chained(
                            ["Observation"],
                            reference,
                            ["Patient"],
                            true,
                            Expression.SearchParameter(
                                SearchParameterInfo.ResourceTypeSearchParameter,
                                Expression.Equals(FieldName.TokenCode, null, "Observation"))));
                case "none":
                    return CreateIncludesExpression();
                default:
                    throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
            }
        }

        private static SqlException CreateSqlException(int number, string message)
        {
            return SqlExceptionFactory.GetSqlException(number, message);
        }

        [Fact]
        public void Constructor_WithNullSearchOptionsFactory_ThrowsArgumentNullException()
        {
            // Arrange
            var queryGeneratorFactory = new SearchParamTableExpressionQueryGeneratorFactory(new SearchParameterToSearchValueTypeMap());
            var sqlRootExpressionRewriter = new SqlRootExpressionRewriter(queryGeneratorFactory);
            var chainFlatteningRewriter = new ChainFlatteningRewriter(queryGeneratorFactory);
            var sortRewriter = new SortRewriter(queryGeneratorFactory);
            var model = Substitute.For<ISqlServerFhirModel>();
            var schemaInfo = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max);
            var partitionEliminationRewriter = new PartitionEliminationRewriter(model, () => Substitute.For<ISearchParameterDefinitionManager>());
            var compartmentDefinitionManager = Substitute.For<ICompartmentDefinitionManager>();
            var searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
            var compartmentSearchRewriter = new SqlCompartmentSearchRewriter(
                new Lazy<ICompartmentDefinitionManager>(() => compartmentDefinitionManager),
                new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager));
            var smartCompartmentSearchRewriter = new SmartCompartmentSearchRewriter(
                compartmentSearchRewriter,
                new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager),
                Options.Create(new CoreFeatureConfiguration()));

            // Act & Assert
            var ex = Assert.Throws<ArgumentNullException>(() =>
            {
                _ = new SqlServerSearchService(
                    null,
                    _fhirDataStore,
                    model,
                    sqlRootExpressionRewriter,
                    new InstantDateTimeRewriter(),
                    chainFlatteningRewriter,
                    sortRewriter,
                    partitionEliminationRewriter,
                    compartmentSearchRewriter,
                    smartCompartmentSearchRewriter,
                    queryGeneratorFactory,
                    _sqlRetryService,
                    Options.Create(new SqlServerDataStoreConfiguration()),
                    new FhirSqlServerConfiguration(),
                    new ScopedCache<SchemaInformation>(TestPartitionCache<SchemaInformation>.Returning(schemaInfo), _requestContextAccessor),
                    _requestContextAccessor,
                    _compressedRawResourceConverter,
                    _queryHashCalculator,
                    _skewedSearchParameters,
                    _existingStats,
                    _customQueries,
                    _databaseParameters,
                    Options.Create(new CoreFeatureConfiguration()),
                    NullLogger<SqlServerSearchService>.Instance);
            });

            Assert.NotNull(ex);
        }

        [Fact]
        public void Constructor_WithNullSqlRetryService_ThrowsArgumentNullException()
        {
            // Arrange
            var queryGeneratorFactory = new SearchParamTableExpressionQueryGeneratorFactory(new SearchParameterToSearchValueTypeMap());
            var sqlRootExpressionRewriter = new SqlRootExpressionRewriter(queryGeneratorFactory);
            var chainFlatteningRewriter = new ChainFlatteningRewriter(queryGeneratorFactory);
            var sortRewriter = new SortRewriter(queryGeneratorFactory);
            var model = Substitute.For<ISqlServerFhirModel>();
            var schemaInfo = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max);
            var partitionEliminationRewriter = new PartitionEliminationRewriter(model, () => Substitute.For<ISearchParameterDefinitionManager>());
            var compartmentDefinitionManager = Substitute.For<ICompartmentDefinitionManager>();
            var searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
            var compartmentSearchRewriter = new SqlCompartmentSearchRewriter(
                new Lazy<ICompartmentDefinitionManager>(() => compartmentDefinitionManager),
                new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager));
            var smartCompartmentSearchRewriter = new SmartCompartmentSearchRewriter(
                compartmentSearchRewriter,
                new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager),
                Options.Create(new CoreFeatureConfiguration()));

            // Act & Assert
            var ex = Assert.Throws<ArgumentNullException>(() =>
            {
                _ = new SqlServerSearchService(
                    _searchOptionsFactory,
                    _fhirDataStore,
                    model,
                    sqlRootExpressionRewriter,
                    new InstantDateTimeRewriter(),
                    chainFlatteningRewriter,
                    sortRewriter,
                    partitionEliminationRewriter,
                    compartmentSearchRewriter,
                    smartCompartmentSearchRewriter,
                    queryGeneratorFactory,
                    null,
                    Options.Create(new SqlServerDataStoreConfiguration()),
                    new FhirSqlServerConfiguration(),
                    new ScopedCache<SchemaInformation>(TestPartitionCache<SchemaInformation>.Returning(schemaInfo), _requestContextAccessor),
                    _requestContextAccessor,
                    _compressedRawResourceConverter,
                    _queryHashCalculator,
                    _skewedSearchParameters,
                    _existingStats,
                    _customQueries,
                    _databaseParameters,
                    Options.Create(new CoreFeatureConfiguration()),
                    NullLogger<SqlServerSearchService>.Instance);
            });

            Assert.NotNull(ex);
        }

        [Fact]
        public void Constructor_WithNullSchemaInformation_ThrowsArgumentNullException()
        {
            // Arrange
            var queryGeneratorFactory = new SearchParamTableExpressionQueryGeneratorFactory(new SearchParameterToSearchValueTypeMap());
            var sqlRootExpressionRewriter = new SqlRootExpressionRewriter(queryGeneratorFactory);
            var chainFlatteningRewriter = new ChainFlatteningRewriter(queryGeneratorFactory);
            var sortRewriter = new SortRewriter(queryGeneratorFactory);
            var model = Substitute.For<ISqlServerFhirModel>();
            var schemaInfo = new SchemaInformation(SchemaVersionConstants.Min, SchemaVersionConstants.Max);
            var partitionEliminationRewriter = new PartitionEliminationRewriter(model, () => Substitute.For<ISearchParameterDefinitionManager>());
            var compartmentDefinitionManager = Substitute.For<ICompartmentDefinitionManager>();
            var searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
            var compartmentSearchRewriter = new SqlCompartmentSearchRewriter(
                new Lazy<ICompartmentDefinitionManager>(() => compartmentDefinitionManager),
                new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager));
            var smartCompartmentSearchRewriter = new SmartCompartmentSearchRewriter(
                compartmentSearchRewriter,
                new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager),
                Options.Create(new CoreFeatureConfiguration()));

            // Act & Assert
            var ex = Assert.Throws<ArgumentNullException>(() =>
            {
                _ = new SqlServerSearchService(
                    _searchOptionsFactory,
                    _fhirDataStore,
                    model,
                    sqlRootExpressionRewriter,
                    new InstantDateTimeRewriter(),
                    chainFlatteningRewriter,
                    sortRewriter,
                    partitionEliminationRewriter,
                    compartmentSearchRewriter,
                    smartCompartmentSearchRewriter,
                    queryGeneratorFactory,
                    _sqlRetryService,
                    Options.Create(new SqlServerDataStoreConfiguration()),
                    new FhirSqlServerConfiguration(),
                    null,
                    _requestContextAccessor,
                    _compressedRawResourceConverter,
                    _queryHashCalculator,
                    _skewedSearchParameters,
                    _existingStats,
                    _customQueries,
                    _databaseParameters,
                    Options.Create(new CoreFeatureConfiguration()),
                    NullLogger<SqlServerSearchService>.Instance);
            });

            Assert.NotNull(ex);
        }

        [Fact]
        public void Constructor_WithValidDependencies_InitializesSuccessfully()
        {
            // Assert - Service was initialized successfully in constructor
            Assert.NotNull(_searchService);
            Assert.NotNull(_searchService.Model);
            Assert.True(_searchService.StoredProcedureLayerIsEnabled);
        }

        [Fact]
        public void StoredProcedureLayerIsEnabled_DefaultsToTrue()
        {
            // Assert
            Assert.True(_searchService.StoredProcedureLayerIsEnabled);
        }

        [Fact]
        public void StoredProcedureLayerIsEnabled_CanBeSetToFalse()
        {
            // Act
            _searchService.StoredProcedureLayerIsEnabled = false;

            // Assert
            Assert.False(_searchService.StoredProcedureLayerIsEnabled);

            // Cleanup
            _searchService.StoredProcedureLayerIsEnabled = true;
        }

        [Fact]
        public void Model_Property_ReturnsInjectedModel()
        {
            // Act
            var model = _searchService.Model;

            // Assert
            Assert.Same(_model, model);
        }

        public static IEnumerable<object[]> SingleColumnTableData()
        {
            yield return new object[] { VLatest.TokenSearchParam.TableName, VLatest.TokenSearchParam.Code.Metadata.Name };
            yield return new object[] { VLatest.StringSearchParam.TableName, VLatest.StringSearchParam.Text.Metadata.Name };
            yield return new object[] { VLatest.ReferenceSearchParam.TableName, VLatest.ReferenceSearchParam.ReferenceResourceId.Metadata.Name };
        }

        [Theory]
        [MemberData(nameof(SingleColumnTableData))]
        public void GetKeyColumns_ForSingleColumnTable_ReturnsOnlyExpectedColumn(string tableName, string expectedColumn)
        {
            // Act
            var columns = SqlServerSearchService.GetKeyColumns(tableName);

            // Assert
            Assert.Contains(expectedColumn, columns);
            Assert.Single(columns);
        }

        public static IEnumerable<object[]> TwoColumnTableData()
        {
            yield return new object[] { VLatest.DateTimeSearchParam.TableName, VLatest.DateTimeSearchParam.StartDateTime.Metadata.Name, VLatest.DateTimeSearchParam.EndDateTime.Metadata.Name };
            yield return new object[] { VLatest.NumberSearchParam.TableName, VLatest.NumberSearchParam.LowValue.Metadata.Name, VLatest.NumberSearchParam.HighValue.Metadata.Name };
            yield return new object[] { VLatest.QuantitySearchParam.TableName, VLatest.QuantitySearchParam.LowValue.Metadata.Name, VLatest.QuantitySearchParam.HighValue.Metadata.Name };
        }

        [Theory]
        [MemberData(nameof(TwoColumnTableData))]
        public void GetKeyColumns_ForTwoColumnTable_ReturnsBothExpectedColumns(string tableName, string column1, string column2)
        {
            // Act
            var columns = SqlServerSearchService.GetKeyColumns(tableName);

            // Assert
            Assert.Contains(column1, columns);
            Assert.Contains(column2, columns);
            Assert.Equal(2, columns.Count);
        }

        [Theory]
        [InlineData("dbo.UnknownTable")] // NotExists expressions resolve to no known table — stats must be skipped
        [InlineData(null)]
        public void GetKeyColumns_ForUnknownOrNullTable_ReturnsEmptySet(string tableName)
        {
            // Act
            var columns = SqlServerSearchService.GetKeyColumns(tableName);

            // Assert
            Assert.Empty(columns);
        }

        [Fact]
        public void CollectNotExistsLeaves_WithResourceSurrogateId_DetectsSurrogateIdAndMissingParam()
        {
            // Arrange: NotExists predicate with MissingSearchParameterExpression + ResourceSurrogateId constraint
            var genderParam = new SearchParameterInfo("gender", "gender");
            var missingExpr = Expression.MissingSearchParameter(genderParam, false);
            var surrogateIdExpr = Expression.SearchParameter(
                SqlSearchParameters.ResourceSurrogateIdParameter,
                Expression.GreaterThanOrEqual(SqlFieldName.ResourceSurrogateId, null, 100L));

            var predicate = Expression.And(missingExpr, surrogateIdExpr);

            var missingParams = new List<MissingSearchParameterExpression>();
            var resourceTypeIds = new HashSet<short>();
            bool foundSurrogateId = false;

            // Act
            SqlServerSearchService.ResourceSearchParamStats.CollectNotExistsLeaves(
                predicate, missingParams, resourceTypeIds, null, ref foundSurrogateId);

            // Assert
            Assert.Single(missingParams);
            Assert.Equal("gender", missingParams[0].Parameter.Name);
            Assert.True(foundSurrogateId, "Should detect ResourceSurrogateId constraint");
        }

        [Fact]
        public void CollectNotExistsLeaves_WithoutResourceSurrogateId_DoesNotSetSurrogateIdFlag()
        {
            // Arrange: NotExists predicate with only MissingSearchParameterExpression
            var genderParam = new SearchParameterInfo("gender", "gender");
            var missingExpr = Expression.MissingSearchParameter(genderParam, false);

            var missingParams = new List<MissingSearchParameterExpression>();
            var resourceTypeIds = new HashSet<short>();
            bool foundSurrogateId = false;

            // Act
            SqlServerSearchService.ResourceSearchParamStats.CollectNotExistsLeaves(
                missingExpr, missingParams, resourceTypeIds, null, ref foundSurrogateId);

            // Assert
            Assert.Single(missingParams);
            Assert.Equal("gender", missingParams[0].Parameter.Name);
            Assert.False(foundSurrogateId, "Should not detect ResourceSurrogateId when absent");
        }

        [Fact]
        public void CollectNotExistsLeaves_AmbiguousSameTablePredicates_CollectsMultipleMissingParams()
        {
            // Arrange: Two MissingSearchParameterExpression nodes in the same predicate (ambiguous)
            var genderParam = new SearchParameterInfo("gender", "gender");
            var codeParam = new SearchParameterInfo("code", "code");
            var missing1 = Expression.MissingSearchParameter(genderParam, false);
            var missing2 = Expression.MissingSearchParameter(codeParam, false);

            var predicate = Expression.And(missing1, missing2);

            var missingParams = new List<MissingSearchParameterExpression>();
            var resourceTypeIds = new HashSet<short>();
            bool foundSurrogateId = false;

            // Act
            SqlServerSearchService.ResourceSearchParamStats.CollectNotExistsLeaves(
                predicate, missingParams, resourceTypeIds, null, ref foundSurrogateId);

            // Assert: Two missing params collected — ProcessNotExistsForStats would skip this (ambiguous)
            Assert.Equal(2, missingParams.Count);
            Assert.False(foundSurrogateId);
        }

        [Fact]
        public void CollectNotExistsLeaves_MixedPredicates_CollectsAllLeafTypes()
        {
            // Arrange: MissingSearchParameterExpression + unrelated param + ResourceSurrogateId
            var genderParam = new SearchParameterInfo("gender", "gender");
            var missingExpr = Expression.MissingSearchParameter(genderParam, false);

            var otherParam = new SearchParameterInfo("active", "active");
            var otherExpr = Expression.SearchParameter(
                otherParam,
                Expression.StringEquals(FieldName.TokenCode, null, "true", false));

            var surrogateIdExpr = Expression.SearchParameter(
                SqlSearchParameters.ResourceSurrogateIdParameter,
                Expression.GreaterThanOrEqual(SqlFieldName.ResourceSurrogateId, null, 100L));

            var predicate = Expression.And(missingExpr, otherExpr, surrogateIdExpr);

            var missingParams = new List<MissingSearchParameterExpression>();
            var resourceTypeIds = new HashSet<short>();
            bool foundSurrogateId = false;

            // Act
            SqlServerSearchService.ResourceSearchParamStats.CollectNotExistsLeaves(
                predicate, missingParams, resourceTypeIds, null, ref foundSurrogateId);

            // Assert
            Assert.Single(missingParams);
            Assert.Equal("gender", missingParams[0].Parameter.Name);
            Assert.True(foundSurrogateId);
        }

        [Fact]
        public void ApplyDateEqualitySemantics_WhenContainmentEnabledAndScalarOff_PassesExpressionThroughUnchanged()
        {
            SearchParameterExpression containment = BuildExactDayCalendarDateEquality();

            Expression result = SqlServerSearchService.ApplyDateEqualitySemantics(containment, enableFhirDateContainment: true, enableScalarTemporalRewriter: false);

            // Behavior unique to this combination: no rewriter runs, so Core's containment range reaches SQL
            // by reference. The no-overlap / no-union semantics are already covered by the flag matrix below.
            Assert.Same(containment, result);
        }

        [Fact]
        public void ApplyDateEqualitySemantics_WhenExpressionIsNull_ReturnsNull()
        {
            // The null guard short-circuits before either flag is read, so one combination proves the contract
            // the caller relies on: a filterless search passes its null expression straight through.
            Assert.Null(SqlServerSearchService.ApplyDateEqualitySemantics(null, enableFhirDateContainment: true, enableScalarTemporalRewriter: true));
        }

        [Theory]
        [InlineData(true, true, true, false)]
        [InlineData(false, true, false, false)]
        [InlineData(true, false, true, true)]
        [InlineData(false, false, false, true)]
        public void DateEqualityPipeline_AcrossFlagMatrix_AppliesExpectedSemanticsAndNeverUnions(
            bool enableScalarTemporalRewriter,
            bool enableFhirDateContainment,
            bool expectScalarDayPredicate,
            bool expectLegacyOverlap)
        {
            SearchParameterExpression query = BuildExactDayCalendarDateEquality();

            Expression result = SqlServerSearchService.ApplyDateEqualitySemantics(
                query, enableFhirDateContainment, enableScalarTemporalRewriter);

            bool hasScalarDayPredicate = ContainsPredicate(
                result,
                e => e is BinaryExpression { FieldName: SqlFieldName.DateTimeIsLongerThanADay, BinaryOperator: BinaryOperator.Equal, Value: false });
            bool hasOverlapPredicate = ContainsPredicate(
                result,
                e => e is BinaryExpression { FieldName: FieldName.DateTimeStart, BinaryOperator: BinaryOperator.LessThanOrEqual });

            Assert.Equal(expectScalarDayPredicate, hasScalarDayPredicate);
            Assert.Equal(expectLegacyOverlap, hasOverlapPredicate);
            Assert.False(ContainsPredicate(result, e => e is UnionExpression), "No date-equality flag combination may emit a temporal UNION.");
        }

        private static SearchParameterExpression BuildExactDayCalendarDateEquality()
        {
            var dateParam = new SearchParameterInfo(
                "payment-date",
                "payment-date",
                SearchParamType.Date,
                new Uri("http://hl7.org/fhir/SearchParameter/ClaimResponse-payment-date"),
                expression: "ClaimResponse.payment.date",
                baseResourceTypes: new[] { "ClaimResponse" })
            {
                IsSystemDefined = true,
                TemporalType = TemporalType.Date,
            };

            // Exact UTC calendar day (end-of-day to the tick) so the scalar-temporal rewriter collapses it.
            var lo = new DateTimeOffset(1990, 5, 15, 0, 0, 0, TimeSpan.Zero);
            var hi = new DateTimeOffset(1990, 5, 15, 23, 59, 59, TimeSpan.Zero).AddTicks(9999999);

            return Expression.SearchParameter(
                dateParam,
                Expression.And(
                    Expression.GreaterThanOrEqual(FieldName.DateTimeStart, null, lo),
                    Expression.LessThanOrEqual(FieldName.DateTimeEnd, null, hi)));
        }

        private static bool ContainsPredicate(Expression expression, Func<Expression, bool> predicate)
        {
            if (expression == null)
            {
                return false;
            }

            if (predicate(expression))
            {
                return true;
            }

            switch (expression)
            {
                case SearchParameterExpression searchParameter:
                    return ContainsPredicate(searchParameter.Expression, predicate);
                case MultiaryExpression multiary:
                    return multiary.Expressions.Any(e => ContainsPredicate(e, predicate));
                case UnionExpression union:
                    return union.Expressions.Any(e => ContainsPredicate(e, predicate));
                default:
                    return false;
            }
        }
    }
}
