// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Writes sweep results as JSON and CSV, and compares a sharded sweep with a baseline sweep.
    /// </summary>
    internal static class ReportWriter
    {
        public const string NotReported = "n/r";

        public const string CsvHeader = "label,role,crossShardFraction,concurrency,callType,category,completed,succeeded,throughputPerSec,successPerSec,p50Ms,p95Ms,p99Ms,maxMs,meanMs,errors,retriedCalls,retryAttempts,aborted,serverRetries,serverRetriesReportedCalls,shardSpanReportedCalls,shardSpanMismatches,shardSpans";

        public static string FileStem(SweepResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            return string.Create(CultureInfo.InvariantCulture, $"{result.Label}-xs{Math.Round(result.CrossShardFraction * 100):00}");
        }

        public static async Task<string> WriteSweepAsync(SweepResult result, string directory, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(result);
            Directory.CreateDirectory(directory);
            var jsonPath = Path.Combine(directory, FileStem(result) + ".json");
            await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(result, ConfigJson.Options), cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(directory, FileStem(result) + ".csv"), ToCsv(new[] { result }), cancellationToken);
            return jsonPath;
        }

        public static async Task<SweepResult> ReadSweepAsync(string path, CancellationToken cancellationToken)
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<SweepResult>(stream, ConfigJson.Options, cancellationToken)
                ?? throw new InvalidOperationException($"'{path}' is empty.");
        }

        public static string ToCsv(IEnumerable<SweepResult> results)
        {
            ArgumentNullException.ThrowIfNull(results);
            var sb = new StringBuilder().AppendLine(CsvHeader);
            foreach (var result in results)
            {
                foreach (var step in result.Steps)
                {
                    foreach (var callType in step.CallTypes.Append(step.Total))
                    {
                        var l = callType.LatencyMs ?? new LatencySummary();
                        sb.AppendLine(string.Join(
                            ',',
                            Csv(result.Label),
                            Csv(result.Role),
                            F(result.CrossShardFraction),
                            F(step.Concurrency),
                            Csv(callType.Name),
                            Csv(callType.Category),
                            F(callType.Completed),
                            F(callType.Succeeded),
                            F(callType.ThroughputPerSecond),
                            F(callType.SuccessPerSecond),
                            F(l.P50),
                            F(l.P95),
                            F(l.P99),
                            F(l.Max),
                            F(l.Mean),
                            Csv(FormatErrors(callType.ErrorsByStatus)),
                            F(callType.RetriedCalls),
                            F(callType.RetryAttempts),
                            F(callType.Aborted),
                            F(callType.ServerRetries),
                            F(callType.ServerRetriesReportedCalls),
                            F(callType.ShardSpanReportedCalls),
                            F(callType.ShardSpanMismatches),
                            Csv(FormatErrors(callType.ShardSpans))));
                    }
                }
            }

            return sb.ToString();
        }

        public static string FormatErrors(IDictionary<string, long> errors)
        {
            return errors == null || errors.Count == 0 ? string.Empty : string.Join(';', errors.Select(e => string.Create(CultureInfo.InvariantCulture, $"{e.Key}:{e.Value}")));
        }

        /// <summary>Formats server retries, or "n/r" when no call reported the header.</summary>
        public static string FormatServerRetries(CallTypeResult result)
        {
            if (result == null)
            {
                return string.Empty;
            }

            return result.ServerRetriesReportedCalls == 0 ? NotReported : result.ServerRetries.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Formats the intended-&gt;enlisted shard spans with the mismatch count, or "n/r" when no bundle reported the header.</summary>
        public static string FormatShardSpans(CallTypeResult result)
        {
            if (result == null)
            {
                return string.Empty;
            }

            return result.ShardSpanReportedCalls == 0
                ? NotReported
                : string.Create(CultureInfo.InvariantCulture, $"{FormatErrors(result.ShardSpans)} (mismatched {result.ShardSpanMismatches}/{result.ShardSpanReportedCalls})");
        }

        public static async Task WriteComparisonAsync(SweepResult baseline, SweepResult sharded, string directory, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(sharded);
            Directory.CreateDirectory(directory);
            var stem = string.Create(CultureInfo.InvariantCulture, $"comparison-xs{Math.Round(sharded.CrossShardFraction * 100):00}");
            await File.WriteAllTextAsync(Path.Combine(directory, stem + ".md"), CompareMarkdown(baseline, sharded), cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(directory, stem + ".csv"), CompareCsv(baseline, sharded), cancellationToken);
        }

        public static string CompareMarkdown(SweepResult baseline, SweepResult sharded)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(sharded);
            var sb = new StringBuilder();
            sb.AppendLine(CultureInfo.InvariantCulture, $"# Sharded vs. baseline, cross-shard bundle fraction {sharded.CrossShardFraction:P0}");
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Sharded: `{sharded.Label}` ({sharded.Endpoint}), {sharded.StartedUtc:u}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Baseline: `{baseline.Label}` ({baseline.Endpoint}), {baseline.StartedUtc:u}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Warm-up {sharded.WarmupSeconds}s, measured {sharded.StepDurationSeconds}s per step. Latency is over successful calls, in ms. Ratio = sharded / baseline throughput.");
            if (baseline.CrossShardFraction != sharded.CrossShardFraction || baseline.WarmupSeconds != sharded.WarmupSeconds || baseline.StepDurationSeconds != sharded.StepDurationSeconds)
            {
                sb.AppendLine("- **Warning:** the two sweeps used different settings.");
            }

            sb.AppendLine();
            sb.AppendLine("## All calls");
            sb.AppendLine();
            sb.AppendLine("| Concurrency | Base req/s | Shard req/s | Ratio | Base p50 | Shard p50 | Base p95 | Shard p95 | Base p99 | Shard p99 | Base errors | Shard errors |");
            sb.AppendLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|---|");
            foreach (var (b, s, concurrency) in PairSteps(baseline, sharded))
            {
                AppendRow(sb, concurrency.ToString(CultureInfo.InvariantCulture), b?.Total, s?.Total);
            }

            foreach (var category in AllCallTypes(baseline, sharded).Select(c => c.Category).Distinct(StringComparer.Ordinal))
            {
                sb.AppendLine();
                sb.AppendLine(CultureInfo.InvariantCulture, $"## {category}");
                sb.AppendLine();
                sb.AppendLine("| Call type | Concurrency | Base req/s | Shard req/s | Ratio | Base p50 | Shard p50 | Base p95 | Shard p95 | Base p99 | Shard p99 | Base errors | Shard errors |");
                sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|---|");
                foreach (var name in AllCallTypes(baseline, sharded).Where(c => c.Category == category).Select(c => c.Name).Distinct(StringComparer.Ordinal))
                {
                    foreach (var (b, s, concurrency) in PairSteps(baseline, sharded))
                    {
                        sb.Append(CultureInfo.InvariantCulture, $"| {name} ");
                        AppendRow(sb, concurrency.ToString(CultureInfo.InvariantCulture), Find(b, name), Find(s, name));
                    }
                }
            }

            var bundleTypes = AllCallTypes(baseline, sharded).Where(c => c.Aborted > 0 || c.RetriedCalls > 0 || c.ServerRetriesReportedCalls > 0 || c.ShardSpanReportedCalls > 0 || c.Name.Contains("Shard", StringComparison.Ordinal))
                .Select(c => c.Name).Distinct(StringComparer.Ordinal).ToList();
            if (bundleTypes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Transactions: aborted, retried, and shard span");
                sb.AppendLine();
                sb.AppendLine("Server retries and shard spans come from response headers; `n/r` means the target did not report them. Shard span counts successful bundles as intended->enlisted shards.");
                sb.AppendLine();
                sb.AppendLine("| Call type | Concurrency | Base completed | Shard completed | Base aborted | Shard aborted | Base retried | Shard retried | Base server retries | Shard server retries | Base shard span | Shard shard span |");
                sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|---|");
                foreach (var name in bundleTypes)
                {
                    foreach (var (b, s, concurrency) in PairSteps(baseline, sharded))
                    {
                        var bc = Find(b, name);
                        var sc = Find(s, name);
                        sb.AppendLine(CultureInfo.InvariantCulture, $"| {name} | {concurrency} | {bc?.Completed} | {sc?.Completed} | {bc?.Aborted} | {sc?.Aborted} | {bc?.RetriedCalls} | {sc?.RetriedCalls} | {FormatServerRetries(bc)} | {FormatServerRetries(sc)} | {FormatShardSpans(bc)} | {FormatShardSpans(sc)} |");
                    }
                }
            }

            return sb.ToString();
        }

        public static string CompareCsv(SweepResult baseline, SweepResult sharded)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(sharded);
            var sb = new StringBuilder().AppendLine("crossShardFraction,concurrency,callType,category,baseThroughput,shardThroughput,throughputRatio,baseP50,shardP50,baseP95,shardP95,baseP99,shardP99,baseMax,shardMax,baseErrors,shardErrors,baseAborted,shardAborted,baseRetried,shardRetried,baseServerRetries,shardServerRetries,baseShardSpanMismatches,shardShardSpanMismatches,shardShardSpans");
            var names = AllCallTypes(baseline, sharded).Select(c => (c.Name, c.Category)).Distinct().Append(("ALL", "ALL")).ToList();
            foreach (var (b, s, concurrency) in PairSteps(baseline, sharded))
            {
                foreach (var (name, category) in names)
                {
                    var bc = name == "ALL" ? b?.Total : Find(b, name);
                    var sc = name == "ALL" ? s?.Total : Find(s, name);
                    sb.AppendLine(string.Join(
                        ',',
                        F(sharded.CrossShardFraction),
                        F(concurrency),
                        Csv(name),
                        Csv(category),
                        F(bc?.ThroughputPerSecond),
                        F(sc?.ThroughputPerSecond),
                        F(Ratio(sc?.ThroughputPerSecond, bc?.ThroughputPerSecond)),
                        F(bc?.LatencyMs?.P50),
                        F(sc?.LatencyMs?.P50),
                        F(bc?.LatencyMs?.P95),
                        F(sc?.LatencyMs?.P95),
                        F(bc?.LatencyMs?.P99),
                        F(sc?.LatencyMs?.P99),
                        F(bc?.LatencyMs?.Max),
                        F(sc?.LatencyMs?.Max),
                        Csv(FormatErrors(bc?.ErrorsByStatus)),
                        Csv(FormatErrors(sc?.ErrorsByStatus)),
                        F(bc?.Aborted),
                        F(sc?.Aborted),
                        F(bc?.RetriedCalls),
                        F(sc?.RetriedCalls),
                        F(bc?.ServerRetriesReportedCalls > 0 ? bc.ServerRetries : null),
                        F(sc?.ServerRetriesReportedCalls > 0 ? sc.ServerRetries : null),
                        F(bc?.ShardSpanReportedCalls > 0 ? bc.ShardSpanMismatches : null),
                        F(sc?.ShardSpanReportedCalls > 0 ? sc.ShardSpanMismatches : null),
                        Csv(FormatErrors(sc?.ShardSpans))));
                }
            }

            return sb.ToString();
        }

        private static void AppendRow(StringBuilder sb, string first, CallTypeResult b, CallTypeResult s)
        {
            sb.AppendLine(string.Join(
                " | ",
                "| " + first,
                F(b?.ThroughputPerSecond),
                F(s?.ThroughputPerSecond),
                F(Ratio(s?.ThroughputPerSecond, b?.ThroughputPerSecond)),
                F(b?.LatencyMs?.P50),
                F(s?.LatencyMs?.P50),
                F(b?.LatencyMs?.P95),
                F(s?.LatencyMs?.P95),
                F(b?.LatencyMs?.P99),
                F(s?.LatencyMs?.P99),
                FormatErrors(b?.ErrorsByStatus),
                FormatErrors(s?.ErrorsByStatus)) + " |");
        }

        private static IEnumerable<(StepResult Baseline, StepResult Sharded, int Concurrency)> PairSteps(SweepResult baseline, SweepResult sharded)
        {
            return baseline.Steps.Select(st => st.Concurrency).Union(sharded.Steps.Select(st => st.Concurrency)).Order()
                .Select(c => (baseline.Steps.FirstOrDefault(st => st.Concurrency == c), sharded.Steps.FirstOrDefault(st => st.Concurrency == c), c));
        }

        private static IEnumerable<CallTypeResult> AllCallTypes(SweepResult baseline, SweepResult sharded)
        {
            return baseline.Steps.Concat(sharded.Steps).SelectMany(st => st.CallTypes).OrderBy(c => c.Category, StringComparer.Ordinal).ThenBy(c => c.Name, StringComparer.Ordinal);
        }

        private static CallTypeResult Find(StepResult step, string name)
        {
            return step?.CallTypes.FirstOrDefault(c => c.Name == name);
        }

        private static double? Ratio(double? numerator, double? denominator)
        {
            return numerator.HasValue && denominator is > 0 ? Math.Round(numerator.Value / denominator.Value, 3) : null;
        }

        private static string F(double? value)
        {
            return value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        }

        private static string F(long? value)
        {
            return value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        }

        private static string Csv(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value.Contains(',', StringComparison.Ordinal) || value.Contains('"', StringComparison.Ordinal) ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
        }
    }
}
