// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.FhirPackages;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.FhirPackages;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.JobManagement;
using Microsoft.Health.Test.Utilities;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.FhirPackages
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.BackgroundJobs)]
    public class FhirPackageInstallJobTests
    {
        private const string UrlA = "https://example.org/SearchParameter/a";
        private const string UrlB = "https://example.org/SearchParameter/b";
        private static readonly DateTimeOffset LastUpdated = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        private readonly IFhirPackageAcquirer _acquirer = Substitute.For<IFhirPackageAcquirer>();
        private readonly IFhirPackageInstaller _installer = Substitute.For<IFhirPackageInstaller>();
        private readonly IFhirPackageInstallVerifier _verifier = Substitute.For<IFhirPackageInstallVerifier>();
        private readonly ISearchParameterStatusManager _statusManager = Substitute.For<ISearchParameterStatusManager>();
        private readonly ISqlRetryService _sqlRetryService = Substitute.For<ISqlRetryService>();
        private readonly ISearchParameterDefinitionManager _definitions = Substitute.For<ISearchParameterDefinitionManager>();
        private readonly FhirPackageInstallJobConfiguration _configuration = new FhirPackageInstallJobConfiguration
        {
            CacheUpdateMaxWaitMultiplier = 1,
            ActiveHostsEventsMultiplier = 1,
        };

        private readonly FhirPackageEntry _entryA = new FhirPackageEntry("package/a.json", KnownResourceTypes.SearchParameter, "{}");
        private readonly FhirPackageEntry _entryB = new FhirPackageEntry("package/b.json", KnownResourceTypes.SearchParameter, "{}");
        private readonly FhirPackage _package;
        private readonly IServiceProvider _services;
        private readonly FhirPackageInstallJob _job;

        public FhirPackageInstallJobTests()
        {
            _package = new FhirPackage(
                new FhirPackageDescriptor("example.package", "1.0.0", "sha512-test"),
                new[] { _entryA, _entryB, new FhirPackageEntry("package/profile.json", "StructureDefinition", "{}") });
            _definitions.AllSearchParameters.Returns(Array.Empty<SearchParameterInfo>());
            _definitions.SearchParameterHashMap.Returns(new Dictionary<string, string>());
            _acquirer.AcquireAsync("example.package", "1.0.0", "trusted", Arg.Any<CancellationToken>()).Returns(_package);
            _sqlRetryService.ExecuteReaderAsync(
                    Arg.Any<SqlCommand>(),
                    Arg.Any<Func<SqlDataReader, DateTime>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>())
                .Returns(new[] { new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified) });

            _services = new ServiceCollection()
                .AddSingleton(_acquirer)
                .AddSingleton(_installer)
                .AddSingleton(_verifier)
                .AddSingleton(_definitions)
                .BuildServiceProvider();
            var operations = new OperationsConfiguration
            {
                FhirPackageInstall = _configuration,
            };
            _job = new FhirPackageInstallJob(
                _services,
                _statusManager,
                _sqlRetryService,
                Options.Create(operations),
                Options.Create(new CoreFeatureConfiguration { SearchParameterCacheRefreshIntervalSeconds = 1 }),
                NullLogger<FhirPackageInstallJob>.Instance);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(1)]
        public async Task GivenAWorkerClockSkew_WhenWaitingForConvergence_ThenCutoffsUseTheSqlClock(int skewDays)
        {
            // Arrange
            DateTime sqlNow = DateTime.UtcNow.AddDays(skewDays);
            DateTime nextSqlNow = sqlNow.AddSeconds(30);
            _configuration.CacheUpdateMaxWaitMultiplier = 3;
            _verifier.InspectAsync(_package, Arg.Any<CancellationToken>()).Returns(Installed());
            _sqlRetryService.ExecuteReaderAsync(
                    Arg.Is<SqlCommand>(cmd => cmd.CommandText == "SELECT GETUTCDATE()"),
                    Arg.Any<Func<SqlDataReader, DateTime>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>(),
                    false)
                .Returns(new[] { sqlNow }, new[] { nextSqlNow });
            string proof = LastUpdated.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture) +
                "|" + SearchParameterCacheFingerprint.Calculate(_definitions);
            _statusManager.CheckCacheConsistencyAsync(
                    Arg.Any<DateTime>(),
                    Arg.Any<DateTime>(),
                    Arg.Any<CancellationToken>(),
                    SearchParameterCacheFingerprint.UpdateProcessName)
                .Returns(
                    new CacheConsistencyResult { IsConsistent = false },
                    new CacheConsistencyResult { IsConsistent = true, SearchParameterVersion = proof });

            // Act
            FhirPackageInstallJobResult result = await ExecuteAsync();

            // Assert
            Assert.Equal(FhirPackageInstallJobState.Converged, result.State);
            await _statusManager.Received(1).CheckCacheConsistencyAsync(
                sqlNow, sqlNow.AddSeconds(-18), Arg.Any<CancellationToken>(), SearchParameterCacheFingerprint.UpdateProcessName);
            await _statusManager.Received(1).CheckCacheConsistencyAsync(
                sqlNow, nextSqlNow.AddSeconds(-18), Arg.Any<CancellationToken>(), SearchParameterCacheFingerprint.UpdateProcessName);
        }

        [Fact]
        public async Task GivenMinimumHostWindow_WhenWaitingForTwoProofs_ThenTheEarlierProofIsRetained()
        {
            // Arrange
            DateTime firstPoll = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
            DateTime firstProof = firstPoll.AddMilliseconds(500);
            DateTime secondProof = firstProof.AddSeconds(1);
            DateTime secondPoll = firstPoll.AddSeconds(2);
            _configuration.ActiveHostsEventsMultiplier = 1;
            _configuration.CacheUpdateMaxWaitMultiplier = 3;
            var job = new FhirPackageInstallJob(
                _services,
                _statusManager,
                _sqlRetryService,
                Options.Create(new OperationsConfiguration { FhirPackageInstall = _configuration }),
                Options.Create(new CoreFeatureConfiguration { SearchParameterCacheRefreshIntervalSeconds = 1, SearchParameterCacheRefreshMaxInitialDelaySeconds = 0 }),
                NullLogger<FhirPackageInstallJob>.Instance);
            _verifier.InspectAsync(_package, Arg.Any<CancellationToken>()).Returns(Installed());
            _sqlRetryService.ExecuteReaderAsync(
                    Arg.Any<SqlCommand>(),
                    Arg.Any<Func<SqlDataReader, DateTime>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>(),
                    false)
                .Returns(new[] { firstPoll }, new[] { secondPoll });
            string proof = LastUpdated.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture) +
                "|" + SearchParameterCacheFingerprint.Calculate(_definitions);
            int calls = 0;
            _statusManager.CheckCacheConsistencyAsync(
                    Arg.Any<DateTime>(),
                    Arg.Any<DateTime>(),
                    Arg.Any<CancellationToken>(),
                    SearchParameterCacheFingerprint.UpdateProcessName)
                .Returns(call => new CacheConsistencyResult
                {
                    IsConsistent = ++calls > 1 && call.ArgAt<DateTime>(1) < firstProof && call.ArgAt<DateTime>(0) < firstProof,
                    SearchParameterVersion = proof,
                });

            // Act
            var result = JsonConvert.DeserializeObject<FhirPackageInstallJobResult>(await job.ExecuteAsync(Job(), CancellationToken.None));

            // Assert
            Assert.True(secondProof < secondPoll);
            Assert.Equal(FhirPackageInstallJobState.Converged, result.State);
            Assert.Equal(2, calls);
            await _statusManager.Received(1).CheckCacheConsistencyAsync(
                firstPoll, secondPoll.AddSeconds(-3), Arg.Any<CancellationToken>(), SearchParameterCacheFingerprint.UpdateProcessName);
        }

        [Fact]
        public async Task GivenAnIdleHostInItsInitialDelay_WhenWaitingForConvergence_ThenItsMissingProofPreventsEarlySuccess()
        {
            // Arrange
            DateTime hostEvent = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
            DateTime firstPoll = hostEvent.AddSeconds(12);
            _configuration.ActiveHostsEventsMultiplier = 9;
            _configuration.CacheUpdateMaxWaitMultiplier = 3;
            _verifier.InspectAsync(_package, Arg.Any<CancellationToken>()).Returns(Installed());
            _sqlRetryService.ExecuteReaderAsync(
                    Arg.Any<SqlCommand>(),
                    Arg.Any<Func<SqlDataReader, DateTime>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>(),
                    false)
                .Returns(new[] { firstPoll }, new[] { firstPoll.AddSeconds(1) });
            string proof = LastUpdated.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture) +
                "|" + SearchParameterCacheFingerprint.Calculate(_definitions);
            int calls = 0;
            _statusManager.CheckCacheConsistencyAsync(
                    Arg.Any<DateTime>(),
                    Arg.Any<DateTime>(),
                    Arg.Any<CancellationToken>(),
                    SearchParameterCacheFingerprint.UpdateProcessName)
                .Returns(call =>
                {
                    calls++;
                    bool idleHostIncluded = hostEvent > call.ArgAt<DateTime>(1);
                    return new CacheConsistencyResult
                    {
                        IsConsistent = !idleHostIncluded || calls > 1,
                        SearchParameterVersion = proof,
                    };
                });

            // Act
            FhirPackageInstallJobResult result = await ExecuteAsync();

            // Assert
            Assert.Equal(FhirPackageInstallJobState.Converged, result.State);
            Assert.Equal(2, calls);
            await _statusManager.Received(1).CheckCacheConsistencyAsync(
                firstPoll, firstPoll.AddSeconds(-24), Arg.Any<CancellationToken>(), SearchParameterCacheFingerprint.UpdateProcessName);
        }

        [Fact]
        public async Task GivenACommittedPackage_WhenTheJobRecovers_ThenItVerifiesWithoutWritingAgain()
        {
            // Arrange
            _verifier.InspectAsync(_package, Arg.Any<CancellationToken>()).Returns(Installed());
            SetCacheProof(LastUpdated, SearchParameterCacheFingerprint.Calculate(_definitions));

            // Act
            FhirPackageInstallJobResult result = await ExecuteAsync();

            // Assert
            Assert.Equal(FhirPackageInstallJobState.Converged, result.State);
            Assert.Equal(new[] { UrlA, UrlB }, result.SearchParameterUrls);
            Assert.Equal("sha512-test", result.Integrity);
            Assert.Contains(result.Issues, issue => issue.Diagnostics.Contains("StructureDefinition", StringComparison.Ordinal));
            await _installer.DidNotReceiveWithAnyArgs().InstallAsync(default, default);
            await _verifier.Received(2).InspectAsync(_package, Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenAPartiallyInstalledPackage_WhenTheJobRuns_ThenOnlyMissingEntriesAreWritten()
        {
            // Arrange
            _verifier.InspectAsync(_package, Arg.Any<CancellationToken>())
                .Returns(Inspection(_entryB), Installed());
            SetCacheProof(LastUpdated, SearchParameterCacheFingerprint.Calculate(_definitions));

            // Act
            FhirPackageInstallJobResult result = await ExecuteAsync();

            // Assert
            Assert.Equal(FhirPackageInstallJobState.Converged, result.State);
            await _installer.Received(1).ValidateAsync(_package, Arg.Any<CancellationToken>());
            await _installer.Received(1).InstallAsync(
                Arg.Is<FhirPackage>(p => p.ResourceEntries.Contains(_entryB) && !p.ResourceEntries.Contains(_entryA)),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenFinalInspectionTimesOut_WhenWaitingForConvergence_ThenTheCommittedStateIsRetryable()
        {
            // Arrange
            var failure = new SearchParameterCacheRefreshTimeoutException("cache refresh lock timed out");
            _verifier.InspectAsync(_package, Arg.Any<CancellationToken>())
                .Returns(
                    _ => Task.FromResult(Installed()),
                    _ => Task.FromException<FhirPackageInstallInspection>(failure));
            SetCacheProof(LastUpdated, SearchParameterCacheFingerprint.Calculate(_definitions));

            // Act
            JobExecutionException exception = await Assert.ThrowsAsync<JobExecutionException>(
                () => _job.ExecuteAsync(Job(), CancellationToken.None));

            // Assert
            var result = Assert.IsType<FhirPackageInstallJobResult>(exception.Error);
            Assert.Equal(FhirPackageInstallJobState.Committed, result.State);
            Assert.True(result.IsRetryable);
            Assert.False(exception.IsCustomerCaused);
            Assert.Same(failure, exception.InnerException);
        }

        [Fact]
        public async Task GivenAnInvalidPackage_WhenTheJobRuns_ThenValidationPrecedesInspection()
        {
            // Arrange
            var failure = new FhirPackageException(OperationOutcomeConstants.IssueType.Conflict, "system-defined URL");
            _installer.ValidateAsync(_package, Arg.Any<CancellationToken>()).Returns<Task>(_ => throw failure);

            // Act
            JobExecutionException exception = await Assert.ThrowsAsync<JobExecutionException>(() => _job.ExecuteAsync(Job(), CancellationToken.None));

            // Assert
            var result = Assert.IsType<FhirPackageInstallJobResult>(exception.Error);
            Assert.False(result.IsRetryable);
            Assert.True(exception.IsCustomerCaused);
            await _verifier.DidNotReceiveWithAnyArgs().InspectAsync(default, default);
            await _installer.DidNotReceiveWithAnyArgs().InstallAsync(default, default);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GivenARefreshLockTimeoutBeforeVerification_WhenTheJobRuns_ThenItIsRetryable(bool duringWrite)
        {
            // Arrange
            var failure = new SearchParameterCacheRefreshTimeoutException("cache refresh lock timed out");
            if (duringWrite)
            {
                _verifier.InspectAsync(_package, Arg.Any<CancellationToken>()).Returns(Inspection(_entryA));
                _installer.InstallAsync(Arg.Any<FhirPackage>(), Arg.Any<CancellationToken>())
                    .Returns<Task<FhirPackageInstallResult>>(_ => throw failure);
            }
            else
            {
                _verifier.InspectAsync(_package, Arg.Any<CancellationToken>())
                    .Returns<Task<FhirPackageInstallInspection>>(_ => throw failure);
            }

            // Act
            JobExecutionException exception = await Assert.ThrowsAsync<JobExecutionException>(() => _job.ExecuteAsync(Job(), CancellationToken.None));

            // Assert
            var result = Assert.IsType<FhirPackageInstallJobResult>(exception.Error);
            Assert.Equal(FhirPackageInstallJobState.Verifying, result.State);
            Assert.True(result.IsRetryable);
            Assert.False(exception.IsCustomerCaused);
            Assert.Same(failure, exception.InnerException);
        }

        [Fact]
        public async Task GivenAnUnexpectedInspectionFailure_WhenWaitingForConvergence_ThenItPropagates()
        {
            // Arrange
            var failure = new InvalidOperationException("unexpected failure");
            _verifier.InspectAsync(_package, Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(Installed()), _ => Task.FromException<FhirPackageInstallInspection>(failure));
            SetCacheProof(LastUpdated, SearchParameterCacheFingerprint.Calculate(_definitions));

            // Act
            InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => _job.ExecuteAsync(Job(), CancellationToken.None));

            // Assert
            Assert.Same(failure, exception);
        }

        [Fact]
        public async Task GivenAConcurrentInstall_WhenTheWriteConflicts_ThenTheJobRechecksAndWritesOnlyWhatRemains()
        {
            // Arrange
            _verifier.InspectAsync(_package, Arg.Any<CancellationToken>())
                .Returns(Inspection(_entryA, _entryB), Inspection(_entryB), Installed());
            int calls = 0;
            _installer.InstallAsync(Arg.Any<FhirPackage>(), Arg.Any<CancellationToken>())
                .Returns(_ => ++calls == 1
                    ? throw new FhirPackageWriteConflictException("concurrent write", isRetryable: false)
                    : Task.FromResult<FhirPackageInstallResult>(null));
            SetCacheProof(LastUpdated, SearchParameterCacheFingerprint.Calculate(_definitions));

            // Act
            FhirPackageInstallJobResult result = await ExecuteAsync();

            // Assert
            Assert.Equal(FhirPackageInstallJobState.Converged, result.State);
            await _installer.Received(2).InstallAsync(Arg.Any<FhirPackage>(), Arg.Any<CancellationToken>());
            await _installer.Received(1).InstallAsync(
                Arg.Is<FhirPackage>(p => p.ResourceEntries.Contains(_entryB) && !p.ResourceEntries.Contains(_entryA)),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task GivenAnotherWorkerFinishedBeforeDataArrived_WhenTheStoreIsNoLongerEmpty_ThenTheJobRecovers()
        {
            // Arrange
            _verifier.InspectAsync(_package, Arg.Any<CancellationToken>()).Returns(Inspection(_entryA), Installed());
            _installer.InstallAsync(Arg.Any<FhirPackage>(), Arg.Any<CancellationToken>())
                .Returns<Task<FhirPackageInstallResult>>(_ => throw new FhirPackageStoreNotEmptyException("example.package", "1.0.0"));
            SetCacheProof(LastUpdated, SearchParameterCacheFingerprint.Calculate(_definitions));

            // Act
            FhirPackageInstallJobResult result = await ExecuteAsync();

            // Assert
            Assert.Equal(FhirPackageInstallJobState.Converged, result.State);
        }

        [Fact]
        public async Task GivenAConflictWithNoConcurrentProgress_WhenTheJobRuns_ThenTheOriginalFailureIsReported()
        {
            // Arrange
            _verifier.InspectAsync(_package, Arg.Any<CancellationToken>()).Returns(Inspection(_entryA));
            _installer.InstallAsync(Arg.Any<FhirPackage>(), Arg.Any<CancellationToken>())
                .Returns<Task<FhirPackageInstallResult>>(_ => throw new FhirPackageWriteConflictException("different definition", isRetryable: false));

            // Act
            JobExecutionException exception = await Assert.ThrowsAsync<JobExecutionException>(() => _job.ExecuteAsync(Job(), CancellationToken.None));

            // Assert
            var result = Assert.IsType<FhirPackageInstallJobResult>(exception.Error);
            Assert.False(result.IsRetryable);
            Assert.Equal(FhirPackageInstallJobState.Verifying, result.State);
            Assert.Contains("different definition", result.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GivenAnOldWatermarkOrDifferentCache_WhenWaitingForConvergence_ThenTheCommittedJobTimesOut(bool oldWatermark)
        {
            // Arrange
            _verifier.InspectAsync(_package, Arg.Any<CancellationToken>()).Returns(Installed());
            SetCacheProof(
                oldWatermark ? LastUpdated.AddTicks(-1) : LastUpdated,
                oldWatermark ? SearchParameterCacheFingerprint.Calculate(_definitions) : "a-different-cache");

            // Act
            JobExecutionException exception = await Assert.ThrowsAsync<JobExecutionException>(() => _job.ExecuteAsync(Job(), CancellationToken.None));

            // Assert
            var result = Assert.IsType<FhirPackageInstallJobResult>(exception.Error);
            Assert.Equal(FhirPackageInstallJobState.Committed, result.State);
            Assert.True(result.IsRetryable);
            Assert.Contains("timed out", result.Message, StringComparison.Ordinal);
            await _installer.DidNotReceiveWithAnyArgs().InstallAsync(default, default);
        }

        [Fact]
        public async Task GivenATransientAcquisitionFailure_WhenTheJobRuns_ThenItReportsARetryableFailure()
        {
            // Arrange
            _acquirer.AcquireAsync("example.package", "1.0.0", "trusted", Arg.Any<CancellationToken>())
                .Returns<Task<FhirPackage>>(_ => throw new FhirPackageAcquisitionException("registry unavailable", isRetryable: true));

            // Act
            JobExecutionException exception = await Assert.ThrowsAsync<JobExecutionException>(() => _job.ExecuteAsync(Job(), CancellationToken.None));

            // Assert
            var result = Assert.IsType<FhirPackageInstallJobResult>(exception.Error);
            Assert.True(result.IsRetryable);
            Assert.Equal(FhirPackageInstallJobState.Verifying, result.State);
            await _installer.DidNotReceiveWithAnyArgs().InstallAsync(default, default);
        }

        [Fact]
        public async Task GivenANonRetryableOperatorAcquisitionFailure_WhenTheJobRuns_ThenItIsNotCustomerCaused()
        {
            // Arrange
            _acquirer.AcquireAsync("example.package", "1.0.0", "trusted", Arg.Any<CancellationToken>())
                .Returns<Task<FhirPackage>>(_ => throw new FhirPackageAcquisitionException("invalid source policy", isRetryable: false, isCustomerCaused: false));

            // Act
            JobExecutionException exception = await Assert.ThrowsAsync<JobExecutionException>(() => _job.ExecuteAsync(Job(), CancellationToken.None));

            // Assert
            var result = Assert.IsType<FhirPackageInstallJobResult>(exception.Error);
            Assert.False(result.IsRetryable);
            Assert.False(exception.IsCustomerCaused);
        }

        [Theory]
        [InlineData(1205, true, false)]
        [InlineData(18456, false, false)]
        [InlineData(1205, true, true)]
        [InlineData(18456, false, true)]
        public async Task GivenASqlFailure_WhenTheJobRuns_ThenItReportsRetryabilityAndTheLastVerifiedState(
            int errorNumber,
            bool retryable,
            bool afterCommit)
        {
            // Arrange
            var failure = SqlExceptionFactory.GetSqlException(errorNumber, "SQL failure");
            if (afterCommit)
            {
                _verifier.InspectAsync(_package, Arg.Any<CancellationToken>()).Returns(Installed());
                _statusManager.CheckCacheConsistencyAsync(
                        Arg.Any<DateTime>(),
                        Arg.Any<DateTime>(),
                        Arg.Any<CancellationToken>(),
                        SearchParameterCacheFingerprint.UpdateProcessName)
                    .Returns<Task<CacheConsistencyResult>>(_ => throw failure);
            }
            else
            {
                _verifier.InspectAsync(_package, Arg.Any<CancellationToken>())
                    .Returns<Task<FhirPackageInstallInspection>>(_ => throw failure);
            }

            // Act
            JobExecutionException exception = await Assert.ThrowsAsync<JobExecutionException>(() => _job.ExecuteAsync(Job(), CancellationToken.None));

            // Assert
            var result = Assert.IsType<FhirPackageInstallJobResult>(exception.Error);
            Assert.Equal(retryable, result.IsRetryable);
            Assert.Equal(afterCommit ? FhirPackageInstallJobState.Committed : FhirPackageInstallJobState.Verifying, result.State);
            Assert.False(exception.IsCustomerCaused);
            Assert.Same(failure, exception.InnerException);
        }

        [Fact]
        public async Task GivenCancellationDuringAcquisition_WhenTheJobRuns_ThenCancellationPropagatesWithoutWriting()
        {
            // Arrange
            using var source = new CancellationTokenSource();
            await source.CancelAsync();
            _acquirer.AcquireAsync("example.package", "1.0.0", "trusted", source.Token)
                .Returns(Task.FromCanceled<FhirPackage>(source.Token));

            // Act and assert
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _job.ExecuteAsync(Job(), source.Token));
            await _installer.DidNotReceiveWithAnyArgs().InstallAsync(default, default);
        }

        private static JobInfo Job() => new JobInfo
        {
            Id = 42,
            Definition = JsonConvert.SerializeObject(new FhirPackageInstallJobDefinition
            {
                PackageId = "example.package",
                Version = "1.0.0",
                Source = "trusted",
            }),
        };

        private static FhirPackageInstallInspection Inspection(params FhirPackageEntry[] missing) =>
            new FhirPackageInstallInspection(new[] { UrlA, UrlB }, missing, LastUpdated);

        private static FhirPackageInstallInspection Installed() => Inspection();

        private async Task<FhirPackageInstallJobResult> ExecuteAsync() =>
            JsonConvert.DeserializeObject<FhirPackageInstallJobResult>(await _job.ExecuteAsync(Job(), CancellationToken.None));

        private void SetCacheProof(DateTimeOffset version, string fingerprint)
        {
            string value = version.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture) + "|" + fingerprint;
            _statusManager.CheckCacheConsistencyAsync(
                    Arg.Any<DateTime>(),
                    Arg.Any<DateTime>(),
                    Arg.Any<CancellationToken>(),
                    SearchParameterCacheFingerprint.UpdateProcessName)
                .Returns(new CacheConsistencyResult { IsConsistent = true, ActiveHosts = 2, ConvergedHosts = 2, SearchParameterVersion = value });
        }
    }
}
