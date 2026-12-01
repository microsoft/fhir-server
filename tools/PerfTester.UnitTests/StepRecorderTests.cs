// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------
using Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PerfTester.UnitTests
{
    public class StepRecorderTests
    {
        [Theory]
        [InlineData(50, 50)]
        [InlineData(95, 95)]
        [InlineData(99, 99)]
        [InlineData(100, 100)]
        [InlineData(0.5, 1)]
        public void GivenOneToOneHundred_WhenAPercentileIsTaken_ThenItIsTheNearestRank(double percentile, double expected)
        {
            double[] sorted = Enumerable.Range(1, 100).Select(i => (double)i).ToArray();

            Assert.Equal(expected, LatencySummary.Percentile(sorted, percentile));
        }

        [Fact]
        public void GivenMixedOutcomes_WhenRecorded_ThenResultsAreAggregatedPerCallTypeAndInTotal()
        {
            var recorder = new StepRecorder();
            for (int i = 1; i <= 10; i++)
            {
                recorder.Record(new CallOutcome("Read", "SinglePatient", false, i * 10, 200, null, 0, 0));
            }

            recorder.Record(new CallOutcome("Read", "SinglePatient", false, 5, 404, null, 0, 0));
            recorder.Record(new CallOutcome("Tx.CrossShard", "Bundle", true, 50, 200, null, 1, 2));
            recorder.Record(new CallOutcome("Tx.CrossShard", "Bundle", true, 60, 409, null, 2, 0));
            recorder.Record(new CallOutcome("Tx.CrossShard", "Bundle", true, 70, null, "timeout", 0, 0));

            var result = recorder.ToResult(concurrency: 32, measuredSeconds: 2);

            var read = Assert.Single(result.CallTypes, c => c.Name == "Read");
            Assert.Equal(11, read.Completed);
            Assert.Equal(10, read.Succeeded);
            Assert.Equal(5.5, read.ThroughputPerSecond);
            Assert.Equal(50, read.LatencyMs.P50);
            Assert.Equal(100, read.LatencyMs.Max);
            Assert.Equal(1, read.ErrorsByStatus["404"]);
            Assert.Equal(0, read.Aborted);

            var tx = Assert.Single(result.CallTypes, c => c.Name == "Tx.CrossShard");
            Assert.Equal(2, tx.Aborted);
            Assert.Equal(2, tx.RetriedCalls);
            Assert.Equal(3, tx.RetryAttempts);
            Assert.Equal(2, tx.ServerRetries);
            Assert.Equal(1, tx.ErrorsByStatus["409"]);
            Assert.Equal(1, tx.ErrorsByStatus["timeout"]);

            Assert.Equal(14, result.Total.Completed);
            Assert.Equal(11, result.Total.Succeeded);
            Assert.Equal(2, result.Total.Aborted);
            Assert.Equal(3, result.Total.ErrorsByStatus.Values.Sum());
            Assert.Equal(32, result.Concurrency);
        }

        [Fact]
        public void GivenBundlesWithAndWithoutShardingHeaders_WhenRecorded_ThenOnlyReportedValuesAreCountedAndSpansAreCompared()
        {
            var recorder = new StepRecorder();
            recorder.Record(new CallOutcome("Tx.CrossShard", "Bundle", true, 10, 200, null, 0, 1, IntendedShards: 2, ReportedShards: 2));
            recorder.Record(new CallOutcome("Tx.CrossShard", "Bundle", true, 10, 200, null, 0, 0, IntendedShards: 3, ReportedShards: 3));
            recorder.Record(new CallOutcome("Tx.CrossShard", "Bundle", true, 10, 200, null, 0, 2, IntendedShards: 3, ReportedShards: 2));
            recorder.Record(new CallOutcome("Tx.CrossShard", "Bundle", true, 10, 500, null, 0, 4, IntendedShards: 2, ReportedShards: 1));
            recorder.Record(new CallOutcome("Tx.SameShard", "Bundle", true, 10, 200, null, 0, null, IntendedShards: 1, ReportedShards: null));

            var result = recorder.ToResult(concurrency: 1, measuredSeconds: 1);

            var cross = Assert.Single(result.CallTypes, c => c.Name == "Tx.CrossShard");
            Assert.Equal(7, cross.ServerRetries);
            Assert.Equal(4, cross.ServerRetriesReportedCalls);
            Assert.Equal(3, cross.ShardSpanReportedCalls);
            Assert.Equal(1, cross.ShardSpanMismatches);
            Assert.Equal(new[] { "2->2", "3->2", "3->3" }, cross.ShardSpans.Keys);
            Assert.Equal("2->2:1;3->2:1;3->3:1 (mismatched 1/3)", ReportWriter.FormatShardSpans(cross));

            var same = Assert.Single(result.CallTypes, c => c.Name == "Tx.SameShard");
            Assert.Equal(0, same.ServerRetriesReportedCalls);
            Assert.Equal(ReportWriter.NotReported, ReportWriter.FormatServerRetries(same));
            Assert.Equal(ReportWriter.NotReported, ReportWriter.FormatShardSpans(same));

            Assert.Equal(3, result.Total.ShardSpanReportedCalls);
            Assert.Equal(1, result.Total.ShardSpanMismatches);
        }

        [Theory]
        [InlineData(null, null)]
        [InlineData("3", 3L)]
        [InlineData("1, 2", 3L)]
        [InlineData("abc", null)]
        public void GivenAResponseHeader_WhenRead_ThenIntegerValuesAreSummedAndAbsenceIsNotReported(string value, long? expected)
        {
            using var response = new HttpResponseMessage();
            if (value != null)
            {
                response.Headers.TryAddWithoutValidation("x-ms-sharding-transaction-shards", value);
            }

            Assert.Equal(expected, CallExecutor.ReadHeaderSum(response.Headers, "x-ms-sharding-transaction-shards"));
        }
    }
}
