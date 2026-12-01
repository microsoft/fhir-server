// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Writes diff-report.json and diff-report.md for a shard-diff run.
    /// </summary>
    internal static class DiffReportWriter
    {
        private static readonly DiffStatus[] Columns = { DiffStatus.Pass, DiffStatus.Mismatch, DiffStatus.ChainCap, DiffStatus.Inconclusive, DiffStatus.Unsupported, DiffStatus.Error };

        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() },
        };

        public static async Task WriteAsync(DiffReport report, string directory, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(report);
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "diff-report.json"), JsonSerializer.Serialize(report, JsonOptions), cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(directory, "diff-report.md"), ToMarkdown(report), cancellationToken);
        }

        public static string SummaryTable(DiffReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            var sb = new StringBuilder();
            sb.AppendLine("| Category | Queries | " + string.Join(" | ", Columns) + " |");
            sb.AppendLine("|---|---:|" + string.Concat(Columns.Select(_ => "---:|")));
            foreach (var row in report.Summary.Append(Total(report)))
            {
                sb.Append(CultureInfo.InvariantCulture, $"| {row.Category} | {row.Queries} |");
                foreach (var status in Columns)
                {
                    sb.Append(CultureInfo.InvariantCulture, $" {row.Count(status)} |");
                }

                sb.AppendLine();
            }

            return sb.ToString();
        }

        public static string ToMarkdown(DiffReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            var sb = new StringBuilder();
            sb.AppendLine("# Shard diff report");
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Baseline (oracle): {report.Baseline}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Sharded: {report.Sharded}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Generated: {report.GeneratedUtc:u}; up to {report.MaxPages} pages per query{(report.CompleteMaxPages > 0 ? $", and up to {report.CompleteMaxPages} to complete a truncated unsorted search" : string.Empty)}");
            var total = Total(report);
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Verdict: **{(report.Passed ? "PASS" : "FAIL")}**: {total.Count(DiffStatus.Mismatch)} mismatches, {total.Count(DiffStatus.Error)} errors in {total.Queries} queries and scenarios");
            sb.AppendLine();
            sb.Append(SummaryTable(report));
            sb.AppendLine();
            sb.AppendLine("Pass: identical results (ids, versions, content without meta.lastUpdated/versionId, includes, totals; order for sorted queries). ");
            sb.AppendLine("Mismatch: the sharded result differs from the baseline. ChainCap: the sharded server rejected a chained query (400), ");
            sb.AppendLine("as it does when the intermediate set exceeds its cap. Inconclusive: the page limit cut a result, or harness-written ");
            sb.AppendLine("resources made totals incomparable, and nothing else differed. Unsupported: both servers returned the same error status.");

            AppendSection(sb, "Mismatches and errors", report.Outcomes.Where(o => o.Status is DiffStatus.Mismatch or DiffStatus.Error));
            AppendSection(sb, "Chain cap (sharded 400 on chained queries)", report.Outcomes.Where(o => o.Status == DiffStatus.ChainCap));
            AppendSection(sb, "Inconclusive", report.Outcomes.Where(o => o.Status == DiffStatus.Inconclusive));

            var unsupported = report.Outcomes.Where(o => o.Status == DiffStatus.Unsupported).ToList();
            if (unsupported.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Unsupported by both servers");
                sb.AppendLine();
                foreach (var outcome in unsupported)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- {outcome.Category}/{outcome.Name}: `{outcome.Query}` ({outcome.Baseline?.Status})");
                }
            }

            return sb.ToString();
        }

        private static void AppendSection(StringBuilder sb, string title, IEnumerable<DiffOutcome> outcomes)
        {
            var list = outcomes.ToList();
            if (list.Count == 0)
            {
                return;
            }

            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"## {title}");
            foreach (var outcome in list)
            {
                sb.AppendLine();
                sb.AppendLine(CultureInfo.InvariantCulture, $"### {outcome.Category} / {outcome.Name}: {outcome.Status}");
                sb.AppendLine();
                sb.AppendLine(CultureInfo.InvariantCulture, $"`{outcome.Query}`");
                sb.AppendLine();
                if (outcome.Baseline != null && outcome.Sharded != null)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- baseline: status {outcome.Baseline.Status}, {outcome.Baseline.MatchCount} matches, {outcome.Baseline.IncludeCount} includes, total {Show(outcome.Baseline.Total)}, {outcome.Baseline.Pages} pages{(outcome.Baseline.IncludesPages > 0 ? $" + {outcome.Baseline.IncludesPages} $includes pages" : string.Empty)}{(outcome.Baseline.Truncated ? " (truncated)" : string.Empty)}");
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- sharded: status {outcome.Sharded.Status}, {outcome.Sharded.MatchCount} matches, {outcome.Sharded.IncludeCount} includes, total {Show(outcome.Sharded.Total)}, {outcome.Sharded.Pages} pages{(outcome.Sharded.IncludesPages > 0 ? $" + {outcome.Sharded.IncludesPages} $includes pages" : string.Empty)}{(outcome.Sharded.Truncated ? " (truncated)" : string.Empty)}");
                }

                foreach (var detail in outcome.Details)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- {detail}");
                }
            }
        }

        private static DiffCategorySummary Total(DiffReport report) => new()
        {
            Category = "**Total**",
            Queries = report.Outcomes.Count,
            Counts = report.Outcomes.GroupBy(o => o.Status).ToDictionary(g => g.Key, g => g.Count()),
        };

        private static string Show(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "none";
    }
}
