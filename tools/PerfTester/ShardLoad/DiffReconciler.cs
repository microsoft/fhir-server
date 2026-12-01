// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Pairs resources whose ids each server assigned itself (POSTs in transaction bundles, such as postload's) so that the same
    /// logical resource under two ids is not a mismatch. A baseline-only key pairs with a sharded-only key when each is absent
    /// (404/410) on the other server and both have the same logical key: the resource's content without id, meta and text, with
    /// every relative reference replaced by its target's identifier (or, for a target without one, by the target's own logical
    /// key, recursively). A pair needs an identifier somewhere in that resolution, as in <c>subject:Patient.identifier</c>.
    /// </summary>
    internal static partial class DiffReconciler
    {
        public const int MaxUnmatched = 500;
        public const int MaxDepth = 3;

        /// <summary>Reads "Type/id" and returns the HTTP status with the resource on success.</summary>
        public delegate Task<(int Status, JsonElement? Resource)> ResourceReader(string key, CancellationToken cancellationToken);

        /// <summary>
        /// Gets whether a mismatch has keys only in the baseline and keys only in sharded, in the matches or the includes.
        /// </summary>
        public static bool NeedsReconcile(DiffQuery query, DiffOutcome outcome)
        {
            ArgumentNullException.ThrowIfNull(query);
            ArgumentNullException.ThrowIfNull(outcome);
            if (outcome.Status != DiffStatus.Mismatch || query.Kind is DiffKind.History or DiffKind.Count
                || outcome.Baseline?.IsSuccess != true || outcome.Sharded?.IsSuccess != true)
            {
                return false;
            }

            return Unmatched(MatchKeys(outcome.Baseline), MatchKeys(outcome.Sharded)) is { Baseline.Count: > 0, Sharded.Count: > 0 }
                || Unmatched(outcome.Baseline.Includes.Keys, outcome.Sharded.Includes.Keys) is { Baseline.Count: > 0, Sharded.Count: > 0 };
        }

        /// <summary>
        /// Pairs server-assigned ids by logical key and, when any pair is found, compares again with the sharded keys renamed to their
        /// baseline partners; the pairs lead the details. Without a pair, returns the outcome unchanged.
        /// </summary>
        public static async Task<DiffOutcome> ReconcileAsync(DiffQuery query, DiffOutcome outcome, ResourceReader baseline, ResourceReader sharded, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(query);
            ArgumentNullException.ThrowIfNull(outcome);
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(sharded);
            var baselineKeys = new Dictionary<string, Task<LogicalKey>>(StringComparer.Ordinal);
            var shardedKeys = new Dictionary<string, Task<LogicalKey>>(StringComparer.Ordinal);

            var matchPairs = await PairAsync(Unmatched(MatchKeys(outcome.Baseline), MatchKeys(outcome.Sharded)), baseline, sharded, baselineKeys, shardedKeys, cancellationToken);
            var includePairs = await PairAsync(Unmatched(outcome.Baseline.Includes.Keys, outcome.Sharded.Includes.Keys), baseline, sharded, baselineKeys, shardedKeys, cancellationToken);
            if (matchPairs.Count == 0 && includePairs.Count == 0)
            {
                return outcome;
            }

            var renamed = Rename(outcome.Sharded, outcome.Baseline, matchPairs, includePairs);
            var reconciled = DiffComparer.Compare(query, outcome.Baseline, renamed);
            reconciled.Sharded = outcome.Sharded;
            var pairs = matchPairs.Concat(includePairs).Select(p => $"{p.Key} = sharded {p.Value}").ToList();
            reconciled.Details.Insert(0, $"paired {pairs.Count} server-assigned ids by logical key (baseline = sharded): {string.Join(", ", pairs.Take(DiffComparer.MaxSampleKeys))}{(pairs.Count > DiffComparer.MaxSampleKeys ? ", ..." : string.Empty)}");
            return reconciled;
        }

        /// <summary>
        /// Computes a resource's logical key on its own server. Returns null when it cannot be read.
        /// </summary>
        public static async Task<LogicalKey> GetLogicalKeyAsync(string key, ResourceReader read, IDictionary<string, Task<LogicalKey>> cache, int depth, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(read);
            ArgumentNullException.ThrowIfNull(cache);

            // Keyed by depth too: the root form differs from the referenced form, and a reference cycle then cannot await itself.
            var cacheKey = depth.ToString(CultureInfo.InvariantCulture) + ":" + key;
            if (!cache.TryGetValue(cacheKey, out var task))
            {
                task = ComputeAsync(key, read, cache, depth, cancellationToken);
                cache[cacheKey] = task;
            }

            return await task;
        }

        private static async Task<LogicalKey> ComputeAsync(string key, ResourceReader read, IDictionary<string, Task<LogicalKey>> cache, int depth, CancellationToken cancellationToken)
        {
            var (_, resource) = await read(key, cancellationToken);
            if (resource is not JsonElement element)
            {
                return null;
            }

            // A referenced resource with an identifier is that identifier; the root is always its content.
            bool hasIdentifier = element.TryGetProperty("identifier", out var identifier) && identifier.ValueKind == JsonValueKind.Array && identifier.GetArrayLength() > 0;
            if (depth > 0 && hasIdentifier)
            {
                return new LogicalKey(FhirBundle.GetString(element, "resourceType") + "?identifier=" + Canonical(identifier), true);
            }

            var references = new Dictionary<string, string>(StringComparer.Ordinal);
            bool anchored = hasIdentifier;
            foreach (var reference in References(element).Distinct(StringComparer.Ordinal))
            {
                var target = depth < MaxDepth ? await GetLogicalKeyAsync(reference, read, cache, depth + 1, cancellationToken) : null;
                if (target != null)
                {
                    references[reference] = target.Value;
                    anchored |= target.Anchored;
                }
            }

            var content = CanonicalContent(element, references);
            return new LogicalKey(depth == 0 ? content : FhirBundle.GetString(element, "resourceType") + "{" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)), 0, 8) + "}", anchored);
        }

        private static async Task<Dictionary<string, string>> PairAsync(
            (List<string> Baseline, List<string> Sharded) unmatched,
            ResourceReader baseline,
            ResourceReader sharded,
            IDictionary<string, Task<LogicalKey>> baselineKeys,
            IDictionary<string, Task<LogicalKey>> shardedKeys,
            CancellationToken cancellationToken)
        {
            var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
            if (unmatched.Baseline.Count == 0 || unmatched.Sharded.Count == 0 || unmatched.Baseline.Count > MaxUnmatched || unmatched.Sharded.Count > MaxUnmatched)
            {
                return pairs;
            }

            var baselineByKey = await CandidatesAsync(unmatched.Baseline, baseline, sharded, baselineKeys, cancellationToken);
            var shardedByKey = await CandidatesAsync(unmatched.Sharded, sharded, baseline, shardedKeys, cancellationToken);
            foreach (var (logical, baselineIds) in baselineByKey)
            {
                // Identical resources are interchangeable, so equal counts pair in order; unequal counts stay unmatched.
                if (shardedByKey.TryGetValue(logical, out var shardedIds) && shardedIds.Count == baselineIds.Count)
                {
                    for (int i = 0; i < baselineIds.Count; i++)
                    {
                        pairs[baselineIds[i]] = shardedIds[i];
                    }
                }
            }

            return pairs;
        }

        private static async Task<Dictionary<string, List<string>>> CandidatesAsync(List<string> keys, ResourceReader own, ResourceReader other, IDictionary<string, Task<LogicalKey>> cache, CancellationToken cancellationToken)
        {
            var byKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                var (status, _) = await other(key, cancellationToken);
                if (status is not (404 or 410))
                {
                    continue;
                }

                var logical = await GetLogicalKeyAsync(key, own, cache, 0, cancellationToken);
                if (logical is { Anchored: true })
                {
                    if (!byKey.TryGetValue(logical.Value, out var list))
                    {
                        byKey[logical.Value] = list = new List<string>();
                    }

                    list.Add(key);
                }
            }

            return byKey;
        }

        private static DiffResultSet Rename(DiffResultSet sharded, DiffResultSet baseline, Dictionary<string, string> matchPairs, Dictionary<string, string> includePairs)
        {
            var bySharded = matchPairs.ToDictionary(p => p.Value, p => p.Key, StringComparer.Ordinal);
            var includesBySharded = includePairs.ToDictionary(p => p.Value, p => p.Key, StringComparer.Ordinal);
            var baselineMatches = baseline.Matches.GroupBy(e => e.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var renamed = new DiffResultSet
            {
                Status = sharded.Status,
                Error = sharded.Error,
                Total = sharded.Total,
                Pages = sharded.Pages,
                Truncated = sharded.Truncated,
                IncludesPages = sharded.IncludesPages,
                Excluded = sharded.Excluded,
            };
            renamed.ExcludedKeys.UnionWith(sharded.ExcludedKeys);

            // A paired entry takes its partner's key and content hash: the logical keys showed the content is the same.
            foreach (var entry in sharded.Matches)
            {
                renamed.Matches.Add(bySharded.TryGetValue(entry.Key, out var key) ? entry with { Key = key, Hash = baselineMatches[key].Hash } : entry);
            }

            foreach (var (key, entry) in sharded.Includes)
            {
                if (includesBySharded.TryGetValue(key, out var partner))
                {
                    renamed.Includes[partner] = entry with { Key = partner, Hash = baseline.Includes[partner].Hash };
                }
                else
                {
                    renamed.Includes[key] = entry;
                }
            }

            return renamed;
        }

        private static IEnumerable<string> MatchKeys(DiffResultSet set) => set.Matches.Select(e => e.Key);

        private static (List<string> Baseline, List<string> Sharded) Unmatched(IEnumerable<string> baseline, IEnumerable<string> sharded)
        {
            var b = baseline.Where(IsResourceKey).ToHashSet(StringComparer.Ordinal);
            var s = sharded.Where(IsResourceKey).ToHashSet(StringComparer.Ordinal);
            return (b.Where(k => !s.Contains(k)).Order(StringComparer.Ordinal).ToList(), s.Where(k => !b.Contains(k)).Order(StringComparer.Ordinal).ToList());
        }

        private static bool IsResourceKey(string key) => RelativeReference().IsMatch(key);

        private static IEnumerable<string> References(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        if (property.Name == "reference" && property.Value.ValueKind == JsonValueKind.String && ToKey(property.Value.GetString()) is { } key)
                        {
                            yield return key;
                        }
                        else if (property.Name != "contained")
                        {
                            foreach (var nested in References(property.Value))
                            {
                                yield return nested;
                            }
                        }
                    }

                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        foreach (var nested in References(item))
                        {
                            yield return nested;
                        }
                    }

                    break;
            }
        }

        private static string ToKey(string reference)
        {
            var match = RelativeReference().Match(reference ?? string.Empty);
            return match.Success ? match.Groups["key"].Value : null;
        }

        private static string Canonical(JsonElement element)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                WriteCanonical(writer, element, null, false);
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        private static string CanonicalContent(JsonElement element, IReadOnlyDictionary<string, string> references)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                WriteCanonical(writer, element, references, true);
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element, IReadOnlyDictionary<string, string> references, bool isRoot)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        if (isRoot && property.Name is "id" or "meta" or "text")
                        {
                            continue;
                        }

                        writer.WritePropertyName(property.Name);
                        if (property.Name == "reference" && references != null && property.Value.ValueKind == JsonValueKind.String
                            && ToKey(property.Value.GetString()) is { } key && references.TryGetValue(key, out var logical))
                        {
                            writer.WriteStringValue("=>" + logical);
                        }
                        else
                        {
                            WriteCanonical(writer, property.Value, references, false);
                        }
                    }

                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in element.EnumerateArray())
                    {
                        WriteCanonical(writer, item, references, false);
                    }

                    writer.WriteEndArray();
                    break;
                case JsonValueKind.Number when element.TryGetDecimal(out var number):
                    // 70 and 70.0 are the same FHIR decimal for matching purposes.
                    writer.WriteRawValue((number / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture));
                    break;
                default:
                    element.WriteTo(writer);
                    break;
            }
        }

        [GeneratedRegex(@"^(?<key>[A-Z][A-Za-z]+/[A-Za-z0-9\-\.]{1,64})(/_history/[^/]+)?$")]
        private static partial Regex RelativeReference();

        /// <summary>A logical key, and whether an identifier anchors it.</summary>
        internal sealed record LogicalKey(string Value, bool Anchored);
    }
}
