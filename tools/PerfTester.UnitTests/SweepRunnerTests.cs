// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------
using Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PerfTester.UnitTests
{
    public class SweepRunnerTests
    {
        private static readonly MixEntry[] Mix =
        {
            new() { Name = "Read", Category = "SinglePatient", Kind = CallKind.Get, Weight = 3, Query = "Patient/{patientId}" },
            new() { Name = "Transaction", Category = "Bundle", Kind = CallKind.Transaction, Weight = 1 },
        };

        [Fact]
        public async Task GivenAFakeServer_WhenAStepRuns_ThenOnlyMeasuredCallsAreRecordedAndEveryWorkerIsUsed()
        {
            var factory = new RequestFactory(TestSamples.Pools(), new TransactionConfig(), 0.5);
            int inFlight = 0;
            int maxInFlight = 0;
            long calls = 0;

            async Task<CallOutcome> ExecuteAsync(GeneratedRequest request, CancellationToken cancellationToken)
            {
                int now = Interlocked.Increment(ref inFlight);
                InterlockedMax(ref maxInFlight, now);
                await Task.Delay(5, cancellationToken);
                Interlocked.Decrement(ref inFlight);
                Interlocked.Increment(ref calls);
                return new CallOutcome(request.CallType, request.Category, request.IsTransaction, 5, 200, null, 0, 0);
            }

            var before = DateTimeOffset.UtcNow;
            var result = await SweepRunner.RunStepAsync(ExecuteAsync, factory, new WorkloadMix(Mix), 8, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(1), 7, TextWriter.Null, TestContext.Current.CancellationToken);

            Assert.True(result.MeasureStartedUtc >= before.AddMilliseconds(250), "The measured window must start after warm-up.");
            Assert.True(result.MeasureEndedUtc - result.MeasureStartedUtc >= TimeSpan.FromMilliseconds(900));
            Assert.Equal(8, result.Concurrency);
            Assert.Equal(8, maxInFlight);
            Assert.True(result.Total.Completed > 0);
            Assert.True(result.Total.Completed < Interlocked.Read(ref calls), "Warm-up calls must not be recorded.");
            Assert.Equal(result.Total.Completed, result.Total.Succeeded);
            Assert.Equal(
                new[] { "Read", "Transaction.CrossShard", "Transaction.SameShard" },
                result.CallTypes.Select(c => c.Name).Order(StringComparer.Ordinal));
        }

        [Fact]
        public async Task GivenAnExecutorThatThrows_WhenAStepRuns_ThenTheFailureSurfacesWithoutWaitingForTheDuration()
        {
            var factory = new RequestFactory(TestSamples.Pools(), new TransactionConfig(), 0);
            var started = System.Diagnostics.Stopwatch.StartNew();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => SweepRunner.RunStepAsync(
                (_, _) => throw new InvalidOperationException("boom"),
                factory,
                new WorkloadMix(Mix),
                4,
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(30),
                7,
                TextWriter.Null,
                TestContext.Current.CancellationToken));

            Assert.Equal("boom", ex.Message);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(10));
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int current;
            while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
            {
            }
        }
    }
}
