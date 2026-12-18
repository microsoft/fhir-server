// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Caching;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.UnitTests.Features.Caching;
using Microsoft.Health.Fhir.SqlServer.Features.Partitions;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.Registration;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Configs;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class SqlRetryServiceUnitTests
    {
        private readonly ISqlConnectionBuilder _sqlConnectionBuilder;
        private readonly IOptions<SqlServerDataStoreConfiguration> _sqlServerDataStoreConfiguration;
        private readonly IOptions<CoreFeatureConfiguration> _coreFeatureConfiguration;

        private readonly RequestContextAccessor<IFhirRequestContext> _fhirRequestContextAccessor;
        private readonly PartitionCache<DatabaseParameters> _databaseParameters = TestPartitionCache<DatabaseParameters>.Returning(DatabaseParameters.Empty);

        public SqlRetryServiceUnitTests()
        {
            _sqlConnectionBuilder = Substitute.For<ISqlConnectionBuilder>();
            _sqlServerDataStoreConfiguration = Options.Create(new SqlServerDataStoreConfiguration
            {
                CommandTimeout = TimeSpan.FromSeconds(300),
            });
            _coreFeatureConfiguration = Options.Create(new CoreFeatureConfiguration());
            _fhirRequestContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            _fhirRequestContextAccessor.RequestContext.Returns(new FhirRequestContext("default", "default", "default", "default", new Dictionary<string, StringValues>(), new Dictionary<string, StringValues>()));
        }

        [Theory]
        [InlineData("database-a", "dbo.GetResources", "[database-a].[dbo].[GetResources]")]
        [InlineData("database.b", "dbo.MergeResources", "[database.b].[dbo].[MergeResources]")]
        [InlineData("database]; SELECT 1;--", "dbo.EnqueueJobs", "[database]]; SELECT 1;--].[dbo].[EnqueueJobs]")]
        [InlineData("database-a", "CustomQuery_123", "[database-a].[dbo].[CustomQuery_123]")]
        [InlineData("database-a", "[dbo].[Procedure.with]]bracket]", "[database-a].[dbo].[Procedure.with]]bracket]")]
        [InlineData(null, "dbo.GetResources", "dbo.GetResources")]
        public async Task GivenPartitionContext_WhenExecutingStoredProcedure_ThenCommandTargetsConfiguredDatabase(string databaseName, string procedureName, string expectedName)
        {
            // Arrange
            var accessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            accessor.RequestContext.Returns(_ => null);
            if (databaseName != null)
            {
                var context = Substitute.For<IFhirRequestContext>();
                context.Partition.Returns(new SqlPartitionInfo { Id = "partition-a", Database = databaseName });
                accessor.RequestContext.Returns(context);
            }

            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                Options.Create(new SqlRetryServiceOptions { MaxRetries = 1 }),
                new SqlRetryServiceDelegateOptions(),
                _coreFeatureConfiguration,
                accessor,
                _databaseParameters);
            var stop = new OperationCanceledException("Stop before opening the connection.");
            _sqlConnectionBuilder.GetSqlConnectionAsync(Arg.Any<bool>(), Arg.Any<string>())
                .Returns(Task.FromException<SqlConnection>(stop));
            using var command = new SqlCommand(procedureName) { CommandType = CommandType.StoredProcedure, CommandTimeout = 70 };
            command.Parameters.AddWithValue("@Id", "resource-id");

            // Act
            var exception = await Assert.ThrowsAsync<OperationCanceledException>(() => service.ExecuteSql(
                command,
                (_, _) => Task.CompletedTask,
                NullLogger.Instance,
                null,
                CancellationToken.None));

            // Assert
            Assert.Same(stop, exception);
            Assert.Equal(expectedName, command.CommandText);
            Assert.Equal(CommandType.StoredProcedure, command.CommandType);
            Assert.Equal("resource-id", command.Parameters["@Id"].Value);
            Assert.Equal(70, command.CommandTimeout);
        }

        [Theory]
        [InlineData(0.49, 2, false)]
        [InlineData(0.995, 1, true)]
        [InlineData(0.5, 1, false)]
        [InlineData(0.5, 2, true)]
        [InlineData(0.9, 1, false)]
        [InlineData(0.9, 2, true)]
        [InlineData(0.9, 10, true)]
        [InlineData(0.9, 11, false)]
        public void GivenAReplicaTrafficRatio_WhenChoosingAConnection_ThenAboutThatShareOfReadsUsesTheReplica(double ratio, long usageCount, bool expectedReadOnly)
        {
            Assert.Equal(expectedReadOnly, SqlRetryService.UseReadOnlyConnection(ratio, usageCount));
        }

        [Theory]
        [InlineData("replica", true)]
        [InlineData("primary", false)]
        public async Task GivenEachPartitionHasItsOwnReplicaTrafficRatio_WhenReading_ThenTheRequestPartitionsRatioIsUsed(string partitionId, bool expectedReadOnly)
        {
            // Arrange: only the "replica" partition sends its reads to the replica.
            var parameters = new TestPartitionCache<DatabaseParameters>((partition, _, _) => new ValueTask<DatabaseParameters>(
                new DatabaseParameters(new Dictionary<string, double> { [SqlRetryService.ReplicaTrafficRatioParameterId] = partition?.Id == "replica" ? 1 : 0 }, new Dictionary<string, string>())));
            var service = CreateServiceForPartition(partitionId, parameters, new CoreFeatureConfiguration { SupportsSqlReplicas = true });
            var stop = new OperationCanceledException("Stop before opening the connection.");
            _sqlConnectionBuilder.GetSqlConnectionAsync(Arg.Any<bool>(), Arg.Any<string>()).Returns(Task.FromException<SqlConnection>(stop));
            using var command = new SqlCommand("dbo.GetResources");

            // Act
            await Assert.ThrowsAsync<OperationCanceledException>(() => service.ExecuteSql(command, (_, _) => Task.CompletedTask, NullLogger.Instance, null, CancellationToken.None, isReadOnly: true));

            // Assert
            Assert.Equal((partitionId, true), Assert.Single(parameters.Loads));
            await _sqlConnectionBuilder.Received(1).GetSqlConnectionAsync(expectedReadOnly, Arg.Any<string>());
        }

        [Theory]
        [InlineData(null, 1)]
        [InlineData("not a connection string", 0)]
        public async Task GivenAPartitionsEventLogConnectionString_WhenLoggingAnEvent_ThenTheEventGoesToThatDatabaseOtherwiseThePartitionDatabase(string eventLogConnectionString, int expectedPartitionConnections)
        {
            // Arrange: an invalid connection string fails before connecting; logging swallows the error.
            var strings = new Dictionary<string, string>();
            if (eventLogConnectionString != null)
            {
                strings[SqlRetryService.EventLogConnectionStringParameterId] = eventLogConnectionString;
            }

            var parameters = TestPartitionCache<DatabaseParameters>.Returning(new DatabaseParameters(new Dictionary<string, double>(), strings));
            var service = CreateServiceForPartition("partition-a", parameters, new CoreFeatureConfiguration());
            _sqlConnectionBuilder.GetSqlConnectionAsync(Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<SqlConnection>(new InvalidOperationException("Stop before connecting.")));

            // Act
            await service.TryLogEvent("process", "Warn", "text", null, CancellationToken.None);

            // Assert
            Assert.Equal(("partition-a", true), Assert.Single(parameters.Loads));
            await _sqlConnectionBuilder.Received(expectedPartitionConnections).GetSqlConnectionAsync(Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenNonCmkConnectionFailure_WhenExecutingSql_ThenOriginalExceptionIsPreserved()
        {
            // Arrange
            var failure = SqlExceptionFactory.GetSqlException(18456, "Login failed.");
            _sqlConnectionBuilder.GetSqlConnectionAsync(Arg.Any<bool>(), Arg.Any<string>())
                .Returns(Task.FromException<SqlConnection>(failure));
            var service = SqlRetryService.GetInstance(_sqlConnectionBuilder, _fhirRequestContextAccessor, maxRetries: 1);
            using var command = new SqlCommand("SELECT 1");

            // Act
            var exception = await Assert.ThrowsAsync<SqlException>(() => service.ExecuteSql(
                command, (_, _) => Task.CompletedTask, NullLogger.Instance, null, CancellationToken.None));

            // Assert
            Assert.Same(failure, exception);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenRetriableCmkConnectionFailure_WhenRetriesAreExhausted_ThenCustomerManagedKeyExceptionIsThrown(bool useConnectionDelegate)
        {
            // Arrange
            var failure = SqlExceptionFactory.GetSqlException(SqlErrorCodes.CannotConnectToDBInCurrentState, "Customer managed key is inaccessible.");
            var attempts = 0;
            _sqlConnectionBuilder.GetSqlConnectionAsync(Arg.Any<bool>(), Arg.Any<string>())
                .Returns(_ =>
                {
                    attempts++;
                    return Task.FromException<SqlConnection>(failure);
                });
            var options = new SqlRetryServiceOptions { MaxRetries = 2, RetryMillisecondsDelay = 0 };
            options.AddTransientErrors.Add(SqlErrorCodes.CannotConnectToDBInCurrentState);
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                Options.Create(options),
                new SqlRetryServiceDelegateOptions(),
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);
            using var command = new SqlCommand("SELECT 1");

            // Act
            var exception = await Assert.ThrowsAsync<CustomerManagedKeyException>(() => useConnectionDelegate
                ? service.ExecuteSql((_, _, _) => Task.CompletedTask, NullLogger.Instance, CancellationToken.None)
                : service.ExecuteSql(command, (_, _) => Task.CompletedTask, NullLogger.Instance, null, CancellationToken.None));

            // Assert
            Assert.Equal(2, attempts);
            Assert.Same(failure, exception.InnerException);
        }

        [Theory]
        [InlineData(SqlErrorCodes.KeyVaultCriticalError, false)]
        [InlineData(SqlErrorCodes.KeyVaultEncounteredError, false)]
        [InlineData(SqlErrorCodes.KeyVaultErrorObtainingInfo, false)]
        [InlineData(SqlErrorCodes.CannotConnectToDBInCurrentState, false)]
        [InlineData(SqlErrorCodes.CannotConnectToDBInCurrentState, true)]
        public async Task GivenCmkConnectionFailure_WhenExecutingSql_ThenCustomerManagedKeyExceptionIsThrown(int errorCode, bool useConnectionDelegate)
        {
            // Arrange
            var failure = SqlExceptionFactory.GetSqlException(errorCode, "Customer managed key is inaccessible.");
            _sqlConnectionBuilder.GetSqlConnectionAsync(Arg.Any<bool>(), Arg.Any<string>())
                .Returns(Task.FromException<SqlConnection>(failure));
            var service = SqlRetryService.GetInstance(_sqlConnectionBuilder, _fhirRequestContextAccessor, maxRetries: 1);
            using var command = new SqlCommand("SELECT 1");

            // Act
            var exception = await Assert.ThrowsAsync<CustomerManagedKeyException>(() => useConnectionDelegate
                ? service.ExecuteSql((_, _, _) => Task.CompletedTask, NullLogger.Instance, CancellationToken.None)
                : service.ExecuteSql(command, (_, _) => Task.CompletedTask, NullLogger.Instance, null, CancellationToken.None));

            // Assert
            Assert.Equal(Core.Resources.OperationFailedForCustomerManagedKey, exception.Message);
            Assert.Same(failure, exception.InnerException);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task GivenTooManyParameters_WhenExecutingSql_ThenRequestNotValidExceptionIsThrown(bool useConnectionDelegate, bool disableRetries)
        {
            // Arrange
            var failure = SqlExceptionFactory.GetSqlException(SqlErrorCodes.TooManyParameters, "Too many SQL parameters.");
            _sqlConnectionBuilder.GetSqlConnectionAsync(Arg.Any<bool>(), Arg.Any<string>())
                .Returns(Task.FromException<SqlConnection>(failure));
            var service = SqlRetryService.GetInstance(_sqlConnectionBuilder, _fhirRequestContextAccessor, maxRetries: 1);
            using var command = new SqlCommand("SELECT 1");

            // Act
            var exception = await Assert.ThrowsAsync<RequestNotValidException>(() => useConnectionDelegate
                ? service.ExecuteSql((_, _, _) => Task.CompletedTask, NullLogger.Instance, CancellationToken.None)
                : service.ExecuteSql(command, (_, _) => Task.CompletedTask, NullLogger.Instance, null, CancellationToken.None, disableRetries: disableRetries));

            // Assert
            Assert.Equal(Core.Resources.TooManyParameters, exception.Message);
        }

        [Fact]
        public void Constructor_WithNullConnectionBuilder_ShouldThrowArgumentNullException()
        {
            // Arrange
            var options = Options.Create(new SqlRetryServiceOptions());
            var delegateOptions = new SqlRetryServiceDelegateOptions();

            // Act & Assert
            Assert.Throws<ArgumentNullException>(() => new SqlRetryService(
                null,
                _sqlServerDataStoreConfiguration,
                options,
                delegateOptions,
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters));
        }

        [Fact]
        public void Constructor_WithNullOptions_ShouldThrowArgumentNullException()
        {
            // Arrange
            var delegateOptions = new SqlRetryServiceDelegateOptions();

            // Act & Assert
            Assert.Throws<ArgumentNullException>(() => new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                null,
                delegateOptions,
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters));
        }

        [Fact]
        public void Constructor_WithAddTransientErrors_ShouldAddToSet()
        {
            // Arrange
            var customErrorCode = 99999;
            var options = Options.Create(new SqlRetryServiceOptions());
            options.Value.AddTransientErrors.Add(customErrorCode);
            var delegateOptions = new SqlRetryServiceDelegateOptions();

            // Act
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                options,
                delegateOptions,
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);

            // Assert
            var transientErrors = GetPrivateFieldValue<HashSet<int>>(service, "_transientErrors");
            Assert.Contains(customErrorCode, transientErrors);
        }

        [Fact]
        public void Constructor_WithRemoveTransientErrors_ShouldRemoveFromSet()
        {
            // Arrange
            var errorCodeToRemove = 1205;
            var options = Options.Create(new SqlRetryServiceOptions());
            options.Value.RemoveTransientErrors.Add(errorCodeToRemove);
            var delegateOptions = new SqlRetryServiceDelegateOptions();

            // Act
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                options,
                delegateOptions,
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);

            // Assert
            var transientErrors = GetPrivateFieldValue<HashSet<int>>(service, "_transientErrors");
            Assert.DoesNotContain(errorCodeToRemove, transientErrors);
        }

        [Fact]
        public void Constructor_WithBothAddAndRemoveTransientErrors_ShouldApplyBoth()
        {
            // Arrange
            var customErrorCode = 99999;
            var errorCodeToRemove = 1205;
            var options = Options.Create(new SqlRetryServiceOptions());
            options.Value.AddTransientErrors.Add(customErrorCode);
            options.Value.RemoveTransientErrors.Add(errorCodeToRemove);
            var delegateOptions = new SqlRetryServiceDelegateOptions();

            // Act
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                options,
                delegateOptions,
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);

            // Assert
            var transientErrors = GetPrivateFieldValue<HashSet<int>>(service, "_transientErrors");
            Assert.Contains(customErrorCode, transientErrors);
            Assert.DoesNotContain(errorCodeToRemove, transientErrors);
        }

        [Theory]
        [InlineData(121, "an error occurred during the pre-login handshake with the server", true)]
        [InlineData(121, "An Error Occurred During The Pre-Login Handshake", true)]
        [InlineData(121, "some other error message", false)]
        [InlineData(18456, "Login failed for user 'test'", true)]
        public void DefaultIsExceptionRetriable_WithSqlException_ShouldReturnExpectedResult(int errorCode, string message, bool expectedResult)
        {
            // Arrange
            var sqlEx = CreateSqlException(errorCode, message);

            // Act
            var result = InvokeDefaultIsExceptionRetriable(sqlEx);

            // Assert
            Assert.Equal(expectedResult, result);
        }

        [Fact]
        public void DefaultIsExceptionRetriable_WithNonSqlException_ShouldReturnFalse()
        {
            // Arrange
            var ex = new InvalidOperationException("Test exception");

            // Act
            var result = InvokeDefaultIsExceptionRetriable(ex);

            // Assert
            Assert.False(result);
        }

        [Fact]
        public void IsRetriable_WithTransientSqlException_ShouldReturnTrue()
        {
            // Arrange
            var options = Options.Create(new SqlRetryServiceOptions());
            options.Value.AddTransientErrors.Add(99999);
            var delegateOptions = new SqlRetryServiceDelegateOptions();
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                options,
                delegateOptions,
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);

            var sqlEx = CreateSqlException(99999, "Custom transient error");

            // Act
            var result = InvokeIsRetriable(service, sqlEx);

            // Assert
            Assert.True(result);
        }

        [Fact]
        public void IsRetriable_WithSuppressedSqlException_ShouldReturnFalse()
        {
            // Arrange
            const int capacityErrorCode = 99999;
            var options = Options.Create(new SqlRetryServiceOptions());
            options.Value.AddTransientErrors.Add(capacityErrorCode);
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                options,
                new SqlRetryServiceDelegateOptions(),
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);
            var capacityException = CreateSqlException(capacityErrorCode, "Capacity error");
            var transientException = CreateSqlException(1205, "Transaction was deadlocked");
            Func<SqlException, bool> shouldNotRetry = ex => ex.Number == capacityErrorCode;

            // Act
            var shouldRetryCapacityError = InvokeIsRetriable(service, capacityException, shouldNotRetry);
            var shouldRetryDeadlock = InvokeIsRetriable(service, transientException, shouldNotRetry);

            // Assert
            Assert.False(shouldRetryCapacityError);
            Assert.True(shouldRetryDeadlock);
        }

        [Fact]
        public void IsRetriable_WithDefaultRetriableException_ShouldReturnTrue()
        {
            // Arrange
            var options = Options.Create(new SqlRetryServiceOptions());
            var delegateOptions = new SqlRetryServiceDelegateOptions();
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                options,
                delegateOptions,
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);

            var sqlEx = CreateSqlException(121, "an error occurred during the pre-login handshake");

            // Act
            var result = InvokeIsRetriable(service, sqlEx);

            // Assert
            Assert.True(result);
        }

        [Fact]
        public void IsRetriable_WithDefaultRetriableOff_ShouldIgnoreDefaultCheck()
        {
            // Arrange
            var options = Options.Create(new SqlRetryServiceOptions());
            var delegateOptions = new SqlRetryServiceDelegateOptions
            {
                DefaultIsExceptionRetriableOff = true,
            };
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                options,
                delegateOptions,
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);

            var sqlEx = CreateSqlException(121, "an error occurred during the pre-login handshake");

            // Act
            var result = InvokeIsRetriable(service, sqlEx);

            // Assert
            Assert.False(result);
        }

        [Fact]
        public void IsRetriable_WithCustomDelegateReturningTrue_ShouldReturnTrue()
        {
            // Arrange
            var options = Options.Create(new SqlRetryServiceOptions());
            var delegateOptions = new SqlRetryServiceDelegateOptions
            {
                CustomIsExceptionRetriable = ex => ex.Message.Contains("CustomRetriable"),
            };
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                options,
                delegateOptions,
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);

            var ex = new InvalidOperationException("CustomRetriable error");

            // Act
            var result = InvokeIsRetriable(service, ex);

            // Assert
            Assert.True(result);
        }

        [Fact]
        public void IsRetriable_WithCustomDelegateReturningFalse_ShouldCheckOtherConditions()
        {
            // Arrange
            var options = Options.Create(new SqlRetryServiceOptions());
            var delegateOptions = new SqlRetryServiceDelegateOptions
            {
                CustomIsExceptionRetriable = ex => false,
            };
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                options,
                delegateOptions,
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);

            var sqlEx = CreateSqlException(121, "an error occurred during the pre-login handshake");

            // Act
            var result = InvokeIsRetriable(service, sqlEx);

            // Assert
            Assert.True(result);
        }

        [Fact]
        public void IsRetriable_WithNonRetriableException_ShouldReturnFalse()
        {
            // Arrange
            var options = Options.Create(new SqlRetryServiceOptions());
            var delegateOptions = new SqlRetryServiceDelegateOptions();
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                options,
                delegateOptions,
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);

            var ex = new ArgumentNullException("test");

            // Act
            var result = InvokeIsRetriable(service, ex);

            // Assert
            Assert.False(result);
        }

        [Fact]
        public void IsRetriable_WithStandardDeadlockError_ShouldReturnTrue()
        {
            // Arrange
            var options = Options.Create(new SqlRetryServiceOptions());
            var delegateOptions = new SqlRetryServiceDelegateOptions();
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                options,
                delegateOptions,
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);

            var sqlEx = CreateSqlException(1205, "Transaction was deadlocked");

            // Act
            var result = InvokeIsRetriable(service, sqlEx);

            // Assert
            Assert.True(result);
        }

        [Fact]
        public void GetInstance_WithValidParameters_ShouldSetProperties()
        {
            // Arrange
            int expectedCommandTimeout = 100;
            int expectedMaxRetries = 3;
            int expectedRetryDelay = 1000;

            // Act
            var service = SqlRetryService.GetInstance(
                _sqlConnectionBuilder,
                _fhirRequestContextAccessor,
                expectedCommandTimeout,
                expectedMaxRetries,
                expectedRetryDelay);

            // Assert
            Assert.NotNull(service);
            var commandTimeout = GetPrivateFieldValue<int>(service, "_commandTimeout");
            var maxRetries = GetPrivateFieldValue<int>(service, "_maxRetries");
            var retryDelay = GetPrivateFieldValue<int>(service, "_retryMillisecondsDelay");

            Assert.Equal(expectedCommandTimeout, commandTimeout);
            Assert.Equal(expectedMaxRetries, maxRetries);
            Assert.Equal(expectedRetryDelay, retryDelay);
        }

        [Fact]
        public void GetInstance_WithDefaultParameters_ShouldSetDefaultValues()
        {
            // Act
            var service = SqlRetryService.GetInstance(_sqlConnectionBuilder, _fhirRequestContextAccessor);

            // Assert
            Assert.NotNull(service);
            var commandTimeout = GetPrivateFieldValue<int>(service, "_commandTimeout");
            var maxRetries = GetPrivateFieldValue<int>(service, "_maxRetries");
            var retryDelay = GetPrivateFieldValue<int>(service, "_retryMillisecondsDelay");

            Assert.Equal(300, commandTimeout);
            Assert.Equal(5, maxRetries);
            Assert.Equal(5000, retryDelay);
        }

        [Fact]
        public void GetInstance_WithNullConnectionBuilder_ShouldThrowArgumentNullException()
        {
            // Act & Assert
            Assert.Throws<ArgumentNullException>(() => SqlRetryService.GetInstance(null, _fhirRequestContextAccessor));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(1)]
        [InlineData(SqlRetryService.MinimumMaxPoolSize - 1)]
        [InlineData(30000)]
        public void Constructor_WithOutOfRangeMaxPoolSize_ShouldThrowArgumentOutOfRangeException(int maxPoolSize)
        {
            // Arrange
            var configuration = Options.Create(new SqlServerDataStoreConfiguration { MaxPoolSize = maxPoolSize });

            // Act & Assert
            Assert.Throws<ArgumentOutOfRangeException>(() => new SqlRetryService(
                _sqlConnectionBuilder,
                configuration,
                Options.Create(new SqlRetryServiceOptions()),
                new SqlRetryServiceDelegateOptions(),
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters));
        }

        [Fact]
        public void Constructor_WithMinimumMaxPoolSize_ShouldSucceed()
        {
            // Arrange
            var configuration = Options.Create(new SqlServerDataStoreConfiguration { MaxPoolSize = SqlRetryService.MinimumMaxPoolSize });

            // Act
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                configuration,
                Options.Create(new SqlRetryServiceOptions()),
                new SqlRetryServiceDelegateOptions(),
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);

            // Assert
            Assert.Equal(SqlRetryService.MinimumMaxPoolSize, GetPrivateFieldValue<int?>(service, "_maxPoolSize"));
        }

        [Fact]
        public async Task ExecuteSql_WithMaxPoolSizeConfigured_ShouldApplyMaxPoolSizeToConnection()
        {
            // Arrange
            var configuration = Options.Create(new SqlServerDataStoreConfiguration { MaxPoolSize = 250 });
            using var connection = new SqlConnection("Data Source=localhost;Encrypt=True;Initial Catalog=fhir;Application Name=test");
            _sqlConnectionBuilder.GetSqlConnectionAsync(false, null).Returns(Task.FromResult(connection));
            var service = new SqlRetryService(
                _sqlConnectionBuilder,
                configuration,
                Options.Create(new SqlRetryServiceOptions { MaxRetries = 1 }),
                new SqlRetryServiceDelegateOptions(),
                _coreFeatureConfiguration,
                _fhirRequestContextAccessor,
                _databaseParameters);
            using var cancellationTokenSource = new CancellationTokenSource();
            await cancellationTokenSource.CancelAsync();

            // Act: the canceled token stops the connection from opening, after the pool size has been applied.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExecuteSql(
                (_, _, _) => Task.CompletedTask,
                NullLogger.Instance,
                cancellationTokenSource.Token));

            // Assert
            var builder = new SqlConnectionStringBuilder(connection.ConnectionString);
            Assert.Equal(250, builder.MaxPoolSize);
            Assert.Equal("fhir", builder.InitialCatalog);
            Assert.Equal("test", builder.ApplicationName);
        }

        [Fact]
        public void ApplyMaxPoolSize_WithValue_ShouldSetMaxPoolSizeAndPreserveOtherSettings()
        {
            // Arrange
            using var connection = new SqlConnection("Data Source=localhost;Encrypt=True;Initial Catalog=fhir;ApplicationIntent=ReadOnly;Application Name=MergeResources;Max Pool Size=100");

            // Act
            SqlRetryService.ApplyMaxPoolSize(connection, 400);

            // Assert
            var builder = new SqlConnectionStringBuilder(connection.ConnectionString);
            Assert.Equal(400, builder.MaxPoolSize);
            Assert.Equal("localhost", builder.DataSource);
            Assert.Equal("fhir", builder.InitialCatalog);
            Assert.Equal(ApplicationIntent.ReadOnly, builder.ApplicationIntent);
            Assert.Equal("MergeResources", builder.ApplicationName);
        }

        [Fact]
        public void ApplyMaxPoolSize_WithoutValue_ShouldLeaveConnectionStringUnchanged()
        {
            // Arrange
            const string connectionString = "Data Source=localhost;Encrypt=True;Initial Catalog=fhir";
            using var connection = new SqlConnection(connectionString);

            // Act
            SqlRetryService.ApplyMaxPoolSize(connection, null);

            // Assert
            Assert.Equal(connectionString, connection.ConnectionString);
        }

        private SqlRetryService CreateServiceForPartition(string partitionId, PartitionCache<DatabaseParameters> parameters, CoreFeatureConfiguration coreFeatureConfiguration)
        {
            var context = Substitute.For<IFhirRequestContext>();
            context.Partition.Returns(new SqlPartitionInfo { Id = partitionId, Database = partitionId });
            var accessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
            accessor.RequestContext.Returns(context);

            return new SqlRetryService(
                _sqlConnectionBuilder,
                _sqlServerDataStoreConfiguration,
                Options.Create(new SqlRetryServiceOptions { MaxRetries = 1 }),
                new SqlRetryServiceDelegateOptions(),
                Options.Create(coreFeatureConfiguration),
                accessor,
                parameters);
        }

        private static T GetPrivateFieldValue<T>(object obj, string fieldName)
        {
            var field = obj.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
            if (field == null)
            {
                throw new ArgumentException($"Field '{fieldName}' not found");
            }

            return (T)field.GetValue(obj);
        }

        private static bool InvokeDefaultIsExceptionRetriable(Exception ex)
        {
            var method = typeof(SqlRetryService).GetMethod(
                "DefaultIsExceptionRetriable",
                BindingFlags.NonPublic | BindingFlags.Static);

            if (method == null)
            {
                throw new InvalidOperationException("Method 'DefaultIsExceptionRetriable' not found");
            }

            return (bool)method.Invoke(null, new object[] { ex });
        }

        private static bool InvokeIsRetriable(SqlRetryService service, Exception ex, Func<SqlException, bool> shouldNotRetry = null)
        {
            var method = typeof(SqlRetryService).GetMethod(
                "IsRetriable",
                BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                new[] { typeof(Exception), typeof(Func<SqlException, bool>) },
                null);

            if (method == null)
            {
                throw new InvalidOperationException("Method 'IsRetriable' not found");
            }

            return (bool)method.Invoke(service, new object[] { ex, shouldNotRetry });
        }

        private static SqlException CreateSqlException(int errorNumber, string message)
        {
            var error = Create<SqlError>(
                errorNumber,
                (byte)0,
                (byte)0,
                string.Empty,
                message,
                string.Empty,
                0,
                null);

            var errorCollection = Create<SqlErrorCollection>();
            typeof(SqlErrorCollection)
                .GetMethod("Add", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(errorCollection, new object[] { error });

            var exception = typeof(SqlException)
                .GetMethod(
                    "CreateException",
                    BindingFlags.NonPublic | BindingFlags.Static,
                    null,
                    CallingConventions.ExplicitThis,
                    new[] { typeof(SqlErrorCollection), typeof(string) },
                    new ParameterModifier[] { })
                .Invoke(null, new object[] { errorCollection, "7.0.0" }) as SqlException;

            return exception;
        }

        private static T Create<T>(params object[] p)
        {
            var ctors = typeof(T).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance);
            return (T)ctors.First(ctor => ctor.GetParameters().Length == p.Length).Invoke(p);
        }
    }
}
