// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search
{
    /// <summary>
    /// Unit tests for the diagnostic Query Store circuit breaker in <see cref="QueryStoreDiagnostics"/>.
    /// The breaker suspends Query Store enrichment after a run of consecutive failures so a truly
    /// overloaded database is not compounded by diagnostic load, while slow-query warnings keep flowing.
    /// The breaker state is process-global static, so these tests reset it before each case and run
    /// sequentially within this single class.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class QueryStoreDiagnosticsCircuitBreakerTests
    {
        public QueryStoreDiagnosticsCircuitBreakerTests()
        {
            // RecordQueryStoreSuccess zeroes both the consecutive-failure counter and the open deadline,
            // giving every test a clean, closed breaker regardless of prior test state.
            QueryStoreDiagnostics.RecordQueryStoreSuccess();
        }

        [Fact]
        public void GivenClosedBreaker_WhenTryEnter_ThenReturnsTrue()
        {
            Assert.True(QueryStoreDiagnostics.TryEnterQueryStoreCircuit());
        }

        [Theory]
        [InlineData(QueryStoreDiagnostics.QueryStoreCircuitBreakerFailureThreshold - 1, true)] // just below threshold: breaker stays closed
        [InlineData(QueryStoreDiagnostics.QueryStoreCircuitBreakerFailureThreshold, false)] // reaches threshold: breaker opens
        public void GivenConsecutiveFailures_WhenTryEnter_ThenBreakerOpensOnlyAtThreshold(int failureCount, bool expectedCanEnter)
        {
            for (int i = 0; i < failureCount; i++)
            {
                QueryStoreDiagnostics.RecordQueryStoreFailure();
            }

            Assert.Equal(expectedCanEnter, QueryStoreDiagnostics.TryEnterQueryStoreCircuit());
        }

        [Fact]
        public void GivenFailuresBelowThreshold_WhenSuccessRecorded_ThenFailureCountResets()
        {
            // Accumulate failures just short of tripping, record a success, then accumulate the same
            // number again. Because the success reset the counter, the breaker must remain closed.
            for (int i = 0; i < QueryStoreDiagnostics.QueryStoreCircuitBreakerFailureThreshold - 1; i++)
            {
                QueryStoreDiagnostics.RecordQueryStoreFailure();
            }

            QueryStoreDiagnostics.RecordQueryStoreSuccess();

            for (int i = 0; i < QueryStoreDiagnostics.QueryStoreCircuitBreakerFailureThreshold - 1; i++)
            {
                QueryStoreDiagnostics.RecordQueryStoreFailure();
            }

            Assert.True(QueryStoreDiagnostics.TryEnterQueryStoreCircuit());
        }

        [Fact]
        public void GivenOpenBreaker_WhenSuccessRecorded_ThenBreakerCloses()
        {
            for (int i = 0; i < QueryStoreDiagnostics.QueryStoreCircuitBreakerFailureThreshold; i++)
            {
                QueryStoreDiagnostics.RecordQueryStoreFailure();
            }

            Assert.False(QueryStoreDiagnostics.TryEnterQueryStoreCircuit());

            QueryStoreDiagnostics.RecordQueryStoreSuccess();

            Assert.True(QueryStoreDiagnostics.TryEnterQueryStoreCircuit());
        }

        [Fact]
        public void GivenOpenBreaker_WhenWithinCooldown_ThenTryEnterReturnsFalse()
        {
            QueryStoreDiagnostics.SetQueryStoreCircuitStateForTests(
                QueryStoreDiagnostics.QueryStoreCircuitBreakerFailureThreshold,
                DateTime.UtcNow.Add(QueryStoreDiagnostics.QueryStoreCircuitBreakerCooldown).Ticks);

            Assert.False(QueryStoreDiagnostics.TryEnterQueryStoreCircuit());
        }

        [Fact]
        public void GivenOpenBreaker_WhenCooldownElapsed_ThenBreakerClosesAndLookupsResume()
        {
            QueryStoreDiagnostics.SetQueryStoreCircuitStateForTests(
                QueryStoreDiagnostics.QueryStoreCircuitBreakerFailureThreshold,
                DateTime.UtcNow.AddSeconds(-1).Ticks);

            // Cooldown has elapsed: the first caller atomically clears the open deadline, closing the
            // breaker so lookups resume (subject to the concurrency gate).
            Assert.True(QueryStoreDiagnostics.TryEnterQueryStoreCircuit());
            Assert.Equal(0, QueryStoreDiagnostics.GetQueryStoreCircuitOpenUntilTicksForTests());
        }

        [Fact]
        public void GivenClosedBreakerAfterCooldown_WhenNextFailureRecorded_ThenBreakerReopens()
        {
            QueryStoreDiagnostics.SetQueryStoreCircuitStateForTests(
                QueryStoreDiagnostics.QueryStoreCircuitBreakerFailureThreshold,
                DateTime.UtcNow.AddSeconds(-1).Ticks);

            // Cooldown elapsed: the breaker closes and the next lookup is allowed through...
            Assert.True(QueryStoreDiagnostics.TryEnterQueryStoreCircuit());

            // ...but because the failure counter is still at threshold, a single failure re-opens it.
            QueryStoreDiagnostics.RecordQueryStoreFailure();

            Assert.False(QueryStoreDiagnostics.TryEnterQueryStoreCircuit());
        }
    }
}
