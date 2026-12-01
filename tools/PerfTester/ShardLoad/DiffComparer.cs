// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Compares a query's results from the baseline (the oracle) and the sharded server.
    /// </summary>
    internal static class DiffComparer
    {
        public const int MaxSampleKeys = 10;

        public static DiffOutcome Compare(DiffQuery query, DiffResultSet baseline, DiffResultSet sharded)
        {
            ArgumentNullException.ThrowIfNull(query);
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(sharded);
            var outcome = new DiffOutcome { Category = query.Category, Name = query.Name, Query = query.Query, Baseline = baseline, Sharded = sharded };

            if (baseline.Status == 0 || sharded.Status == 0)
            {
                outcome.Status = DiffStatus.Error;
                outcome.Details.Add($"transport error: baseline {baseline.Error ?? Show(baseline.Status)}; sharded {sharded.Error ?? Show(sharded.Status)}");
                return outcome;
            }

            if (query.ExpectStatus is int expectedStatus)
            {
                bool met = baseline.Status == expectedStatus && sharded.Status == expectedStatus;
                outcome.Status = met ? DiffStatus.Pass : DiffStatus.Mismatch;
                outcome.Details.Add($"expected status {expectedStatus}: baseline {baseline.Status}, sharded {sharded.Status}");
                return outcome;
            }

            if (query.Chain && baseline.IsSuccess && sharded.Status == 400)
            {
                outcome.Status = DiffStatus.ChainCap;
                outcome.Details.Add($"sharded returned 400: {sharded.Error}");
                return outcome;
            }

            if (!baseline.IsSuccess || !sharded.IsSuccess)
            {
                outcome.Status = baseline.Status == sharded.Status ? DiffStatus.Unsupported : DiffStatus.Mismatch;
                outcome.Details.Add($"status: baseline {baseline.Status}, sharded {sharded.Status}" + (sharded.IsSuccess ? string.Empty : $": {sharded.Error}"));
                return outcome;
            }

            var differences = new List<string>();
            var notes = new List<string>();
            bool truncated = baseline.Truncated || sharded.Truncated;
            if (query.Kind != DiffKind.Count)
            {
                if (query.Sort != null && query.Kind == DiffKind.Search)
                {
                    CompareOrdered(baseline.Matches, sharded.Matches, truncated, differences, notes);
                }
                else
                {
                    CompareSets("match", ToMap(baseline.Matches), ToMap(sharded.Matches), truncated, differences, notes);
                }

                CompareSets("include", baseline.Includes, sharded.Includes, truncated, differences, notes);
            }

            if (baseline.Total != sharded.Total)
            {
                // Totals count harness-written resources too, so they are only comparable when neither side returned any.
                if (baseline.Excluded > 0 || sharded.Excluded > 0)
                {
                    notes.Add($"total: baseline {Show(baseline.Total)}, sharded {Show(sharded.Total)}; not compared because harness-written resources matched");
                }
                else
                {
                    differences.Add($"total: baseline {Show(baseline.Total)}, sharded {Show(sharded.Total)}");
                }
            }

            if (query.ExpectMatch != null)
            {
                foreach (var (side, set) in new[] { ("baseline", baseline), ("sharded", sharded) })
                {
                    if (set.ExcludedKeys.Contains(query.ExpectMatch))
                    {
                        notes.Add($"expected match {query.ExpectMatch} on {side} was rewritten by the harness, so it is not checked");
                    }
                    else if (!set.Matches.Any(e => e.Key == query.ExpectMatch))
                    {
                        differences.Add($"expected match {query.ExpectMatch} missing from {side}");
                    }
                }
            }

            outcome.Status = differences.Count > 0 ? DiffStatus.Mismatch : notes.Count > 0 ? DiffStatus.Inconclusive : DiffStatus.Pass;
            outcome.Details.AddRange(differences);
            outcome.Details.AddRange(notes);
            return outcome;
        }

        /// <summary>
        /// Gets whether an outcome is inconclusive only because the page limit cut an unsorted search that has a completion form.
        /// </summary>
        public static bool NeedsCompletion(DiffQuery query, DiffOutcome outcome)
        {
            ArgumentNullException.ThrowIfNull(query);
            ArgumentNullException.ThrowIfNull(outcome);
            return outcome.Status == DiffStatus.Inconclusive
                && (outcome.Baseline?.Truncated == true || outcome.Sharded?.Truncated == true)
                && query.CompletionQuery != null;
        }

        /// <summary>
        /// Replaces a truncated, inconclusive outcome with the comparison of the query's complete form when that is a pass or a
        /// mismatch; otherwise keeps the truncated outcome and notes why the completion did not settle it.
        /// </summary>
        public static DiffOutcome Complete(DiffOutcome truncated, DiffQuery completion, DiffResultSet baseline, DiffResultSet sharded)
        {
            ArgumentNullException.ThrowIfNull(truncated);
            ArgumentNullException.ThrowIfNull(completion);
            var completed = Compare(completion, baseline, sharded);
            if (completed.Status is not (DiffStatus.Pass or DiffStatus.Mismatch))
            {
                truncated.Details.Add($"completion {completion.Query} was {completed.Status}: {string.Join("; ", completed.Details)}");
                return truncated;
            }

            completed.Query = truncated.Query;
            completed.Details.Insert(0, $"completed with {completion.Query}{(completion.IdsOnly ? " (ids and versions only)" : string.Empty)}: baseline {baseline.MatchCount} matches in {baseline.Pages} pages, sharded {sharded.MatchCount} in {sharded.Pages}");
            return completed;
        }

        /// <summary>
        /// Compares a write scenario's facts from both servers; any difference is a mismatch.
        /// </summary>
        public static DiffOutcome CompareFacts(string category, DiffScenarioResult baseline, DiffScenarioResult sharded)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(sharded);
            var outcome = new DiffOutcome
            {
                Category = category,
                Name = baseline.Name,
                Query = baseline.Description,
                BaselineFacts = baseline.Facts,
                ShardedFacts = sharded.Facts,
            };

            if (baseline.Error != null || sharded.Error != null)
            {
                outcome.Status = DiffStatus.Error;
                outcome.Details.Add($"scenario error: baseline {baseline.Error ?? "none"}; sharded {sharded.Error ?? "none"}");
                return outcome;
            }

            int count = Math.Max(baseline.Facts.Count, sharded.Facts.Count);
            for (int i = 0; i < count; i++)
            {
                var b = i < baseline.Facts.Count ? baseline.Facts[i] : "(none)";
                var s = i < sharded.Facts.Count ? sharded.Facts[i] : "(none)";
                if (b != s)
                {
                    outcome.Details.Add($"baseline '{b}', sharded '{s}'");
                }
            }

            outcome.Status = outcome.Details.Count > 0 ? DiffStatus.Mismatch : DiffStatus.Pass;
            return outcome;
        }

        /// <summary>
        /// Compares two keyed sets: missing and extra keys, and differing versions or content. When the page limit cut either side,
        /// missing and extra keys are only a note: the servers may page in a different order.
        /// </summary>
        private static void CompareSets(string what, IReadOnlyDictionary<string, DiffEntry> baseline, IReadOnlyDictionary<string, DiffEntry> sharded, bool truncated, List<string> differences, List<string> notes)
        {
            var missing = baseline.Keys.Where(k => !sharded.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var extra = sharded.Keys.Where(k => !baseline.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var both = baseline.Keys.Where(sharded.ContainsKey).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var versions = both.Where(k => baseline[k].VersionId != sharded[k].VersionId).ToList();
            var content = both.Where(k => baseline[k].VersionId == sharded[k].VersionId && baseline[k].Hash != sharded[k].Hash).ToList();

            if (truncated && (missing.Count > 0 || extra.Count > 0))
            {
                notes.Add($"{what} sets differ within the page limit: {missing.Count} only in baseline, {extra.Count} only in sharded");
            }
            else
            {
                AddKeys(differences, $"{what} missing from sharded", missing, k => k);
                AddKeys(differences, $"{what} only in sharded", extra, k => k);
            }

            AddKeys(differences, $"{what} version differs", versions, k => $"{k} {baseline[k].VersionId}->{sharded[k].VersionId}");
            AddKeys(differences, $"{what} content differs", content, k => k);
        }

        /// <summary>
        /// Compares sorted results: the sequence of sort values must match, and within each run of equal sort values (a tie, which servers
        /// may order differently) the sets of ids must match. When the page limit cut either side, only the groups both sides reached are
        /// compared, and the last of them leniently. Without known sort values, ids are compared strictly in order.
        /// </summary>
        private static void CompareOrdered(List<DiffEntry> baseline, List<DiffEntry> sharded, bool truncated, List<string> differences, List<string> notes)
        {
            bool known = baseline.Concat(sharded).All(e => e.SortValue != null);
            var baselineGroups = Group(baseline, known);
            var shardedGroups = Group(sharded, known);
            int count = truncated ? Math.Min(baselineGroups.Count, shardedGroups.Count) : Math.Max(baselineGroups.Count, shardedGroups.Count);
            for (int i = 0; i < count; i++)
            {
                if (i >= baselineGroups.Count || i >= shardedGroups.Count)
                {
                    differences.Add($"sorted results end differently: baseline has {baseline.Count} matches, sharded {sharded.Count}");
                    return;
                }

                var (bValue, bEntries) = baselineGroups[i];
                var (sValue, sEntries) = shardedGroups[i];
                if (bValue != sValue)
                {
                    differences.Add(known
                        ? $"sort order differs at group {i}: baseline '{bValue}' ({bEntries[0].Key}), sharded '{sValue}' ({sEntries[0].Key})"
                        : $"order differs at position {i}: baseline {bEntries[0].Key}, sharded {sEntries[0].Key}");
                    return;
                }

                var groupDifferences = new List<string>();
                CompareSets("match", ToMap(bEntries), ToMap(sEntries), truncated && i == count - 1, groupDifferences, notes);
                differences.AddRange(groupDifferences.Select(d => known ? $"{d} (sort value '{bValue}')" : d));
            }

            if (truncated && baseline.Count != sharded.Count)
            {
                notes.Add($"sorted results compared up to the page limit: baseline read {baseline.Count}, sharded {sharded.Count}");
            }
        }

        /// <summary>
        /// Splits entries into runs of equal sort value; without known sort values, each entry is its own group keyed by its id.
        /// </summary>
        private static List<(string Value, List<DiffEntry> Entries)> Group(List<DiffEntry> entries, bool bySortValue)
        {
            var groups = new List<(string Value, List<DiffEntry> Entries)>();
            foreach (var entry in entries)
            {
                var value = bySortValue ? entry.SortValue : entry.Key;
                if (!bySortValue || groups.Count == 0 || groups[^1].Value != value)
                {
                    groups.Add((value, new List<DiffEntry>()));
                }

                groups[^1].Entries.Add(entry);
            }

            return groups;
        }

        private static Dictionary<string, DiffEntry> ToMap(IEnumerable<DiffEntry> entries)
        {
            var map = new Dictionary<string, DiffEntry>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                map.TryAdd(entry.Key, entry);
            }

            return map;
        }

        private static void AddKeys(List<string> details, string label, List<string> keys, Func<string, string> show)
        {
            if (keys.Count > 0)
            {
                details.Add($"{label} ({keys.Count}): {string.Join(", ", keys.Take(MaxSampleKeys).Select(show))}{(keys.Count > MaxSampleKeys ? ", ..." : string.Empty)}");
            }
        }

        private static string Show(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "none";
    }
}
