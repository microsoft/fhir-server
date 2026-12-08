// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using EnsureThat;
using Hl7.Fhir.ElementModel;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Core.Features.Definition
{
    /// <summary>
    /// Builds private changes for a single thread while the caller holds the manager's writer lock.
    /// Each successful Apply contributes its changes; Publish installs the definitions before any bucket can refer to them.
    /// </summary>
    internal sealed class SearchParameterDefinitionBuildSession
    {
        private static readonly ConditionalWeakTable<IModelInfoProvider, Hierarchy> Hierarchies = new();
        private readonly IModelInfoProvider _modelInfoProvider;
        private readonly ISearchParameterComparer<SearchParameterInfo> _comparer;
        private readonly ILogger _logger;
        private readonly Hierarchy _hierarchy;
        private readonly ConcurrentDictionary<string, SearchParameterInfo> _urlLookup;
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> _typeLookup;
        private readonly Dictionary<string, SearchParameterInfo> _urls = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SearchParameterInfo> _pending = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Type, string Code), ConcurrentQueue<string>> _buckets = new();
        private readonly HashSet<SearchParameterInfo> _systemDefinitions = new(ReferenceEqualityComparer.Instance);
        private readonly List<SearchParameterDefinitionBuilder.ValidationResult> _accepted = new();
        private HashSet<string> _recheck = new(StringComparer.Ordinal);
        private bool _published;

        internal SearchParameterDefinitionBuildSession(
            ConcurrentDictionary<string, SearchParameterInfo> uriDictionary,
            ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> resourceTypeDictionary,
            IModelInfoProvider modelInfoProvider,
            ISearchParameterComparer<SearchParameterInfo> searchParameterComparer,
            ILogger logger)
        {
            _urlLookup = EnsureArg.IsNotNull(uriDictionary, nameof(uriDictionary));
            _typeLookup = EnsureArg.IsNotNull(resourceTypeDictionary, nameof(resourceTypeDictionary));
            _modelInfoProvider = EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider));
            _comparer = EnsureArg.IsNotNull(searchParameterComparer, nameof(searchParameterComparer));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
            _hierarchy = Hierarchies.GetValue(modelInfoProvider, static provider => new Hierarchy(provider));
        }

        internal bool TryGetValue(string url, out SearchParameterInfo info) =>
            _pending.TryGetValue(url, out info) || _urls.TryGetValue(url, out info) || _urlLookup.TryGetValue(url, out info);

        internal SearchParameterInfo GetOrCreate(SearchParameterWrapper wrapper, bool classifyTemporalType)
        {
            string url = wrapper.Url;
            if (string.IsNullOrWhiteSpace(url))
            {
                throw new FormatException("Search parameter URL is missing or empty.");
            }

            if (!TryGetValue(url, out var info))
            {
                info = classifyTemporalType ? new SearchParameterInfo(wrapper, _modelInfoProvider) : new SearchParameterInfo(wrapper);
                if (info.Code == "_profile" && info.Type == SearchParamType.Reference)
                {
                    info.Type = SearchParamType.Uri;
                }

                _pending.Add(url, info);
            }

            return info;
        }

        internal void RegisterResourceType()
        {
            var definition = SearchParameterInfo.ResourceTypeSearchParameter;
            string url = definition.Url.OriginalString;
            if (!TryGetValue(url, out var current) || !ReferenceEquals(current, definition))
            {
                _pending[url] = definition;
            }
        }

        public void Apply(IReadOnlyCollection<ITypedElement> searchParameters, bool isSystemDefined = false, bool enableTemporalClassification = false)
        {
            EnsureArg.IsNotNull(searchParameters, nameof(searchParameters));
            EnsureNotPublished();
            try
            {
                var validation = SearchParameterDefinitionBuilder.ValidateAndGetFlattenedList(
                    searchParameters, this, _systemDefinitions, _modelInfoProvider, isSystemDefined, enableTemporalClassification, _logger);
                var changes = BuildBuckets(validation, out var recheck);

                foreach (var (url, info) in _pending)
                {
                    _urls[url] = info;
                }

                foreach (var (key, bucket) in changes)
                {
                    _buckets[key] = bucket;
                }

                if (validation.DeferredSystemDefined != null)
                {
                    _systemDefinitions.UnionWith(validation.DeferredSystemDefined);
                }

                _accepted.Add(validation);
                _recheck = recheck;
            }
            finally
            {
                _pending.Clear();
            }
        }

        public void Publish()
        {
            EnsureNotPublished();
            _published = true;
            if (_accepted.Count == 0)
            {
                return;
            }

            foreach (var info in _systemDefinitions)
            {
                info.IsSystemDefined = true;
            }

            foreach (var validation in _accepted)
            {
                validation.PublishResolutions();
            }

            foreach (var (url, info) in _urls)
            {
                _urlLookup[url] = info;
            }

            foreach (var type in _hierarchy.Types)
            {
                _typeLookup.GetOrAdd(type, static _ => new ConcurrentDictionary<string, ConcurrentQueue<string>>());
            }

            foreach (var ((type, code), bucket) in _buckets)
            {
                if (bucket == null)
                {
                    _typeLookup[type].TryRemove(code, out _);
                }
                else
                {
                    _typeLookup[type][code] = bucket;
                }
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                foreach (var info in _systemDefinitions)
                {
                    _logger.LogDebug("SearchParameter IsSystemDefined enabled: Url={Url}, Code={Code}, BuildIsSystemDefined={BuildIsSystemDefined}", info.Url, info.Code, true);
                }
            }
        }

        private void EnsureNotPublished()
        {
            if (_published)
            {
                throw new InvalidOperationException("The search parameter build session has already been published.");
            }
        }

        // Codes never compete across buckets. Replay the original root-to-leaf visit order independently
        // for each affected code, retaining both the candidates passed to children and the accepted queue.
        private Dictionary<(string Type, string Code), ConcurrentQueue<string>> BuildBuckets(
            SearchParameterDefinitionBuilder.ValidationResult validation,
            out HashSet<string> recheck)
        {
            var changes = new Dictionary<(string Type, string Code), ConcurrentQueue<string>>();
            var declared = validation.Declared.ToLookup(d => d.SearchParameter.Code, StringComparer.Ordinal);
            var codes = declared.Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            codes.UnionWith(_recheck);
            recheck = new HashSet<string>(StringComparer.Ordinal);
            var regrouped = new Dictionary<(string Type, string Code), List<SearchParameterInfo>>();
            if (_accepted.Count == 0 && !_typeLookup.IsEmpty)
            {
                IncludeStaleBuckets();
            }

            var states = new VisitState[_hierarchy.Types.Length];
            bool isInitialBuild = _accepted.Count == 0 && _typeLookup.IsEmpty;
            foreach (string code in codes)
            {
                // Every Apply injects _type. Its usual, already-canonical singleton queues need no replay.
                var canonical = SearchParameterInfo.ResourceTypeSearchParameter;
                if (code == canonical.Code && declared[code].Count() == 1 && !_pending.ContainsKey(canonical.Url.OriginalString) &&
                    !regrouped.Keys.Any(k => k.Code == code) && _hierarchy.Types.All(type =>
                        CurrentBucket(type, code) is { Count: 1 } q && q.TryPeek(out var url) && url == canonical.Url.OriginalString))
                {
                    continue;
                }

                var own = declared[code].ToLookup(d => d.ResourceType, d => d.SearchParameter, StringComparer.Ordinal);

                // On initial build, codes declared only on leaf types have no inherited or live entries
                // anywhere else in the hierarchy, so only their declared leaf types need to be merged.
                if (isInitialBuild && own.All(g => _hierarchy.IsLeaf(g.Key)))
                {
                    bool leafHasCollision = false;
                    foreach (var group in own)
                    {
                        var replacement = Merge(group.Key, group.Distinct().ToArray(), validation);
                        leafHasCollision |= replacement.Count > 1;
                        changes[(group.Key, code)] = replacement;
                    }

                    if (leafHasCollision)
                    {
                        recheck.Add(code);
                    }

                    continue;
                }

                Array.Clear(states);
                bool changed = false;
                bool hasCollision = false;
                foreach (int i in _hierarchy.Visits)
                {
                    string type = _hierarchy.Types[i];
                    var key = (type, code);
                    var live = changes.TryGetValue(key, out var bucket) ? bucket : CurrentBucket(type, code);
                    int parent = _hierarchy.Parents[i];
                    var inherited = parent < 0 ? null : states[parent].Results;
                    ref VisitState state = ref states[i];
                    if (state.Visited && ReferenceEquals(live, state.Live) && ReferenceEquals(inherited, state.Inherited))
                    {
                        continue;
                    }

                    var firstVisit = !state.Visited;
                    state.Visited = true;
                    state.Live = live;
                    state.Inherited = inherited;
                    var local = firstVisit ? regrouped.GetValueOrDefault(key) : null;
                    bool hasLocalSource = local != null || live != null || own.Contains(type);
                    if (!hasLocalSource && inherited == null)
                    {
                        continue;
                    }

                    // Preserve insertion order: live entries, then all inherited candidates (even rejected
                    // collisions), then local declarations. A revisited ancestor reads its last output.
                    SearchParameterInfo[] results = !hasLocalSource
                        ? inherited
                        : (local ?? ReadLive(live)).Concat(inherited ?? []).Concat(own[type]).Distinct().ToArray();
                    if (state.Results != null && state.Results.SequenceEqual(results, ReferenceEqualityComparer.Instance))
                    {
                        continue;
                    }

                    state.Results = results;
                    var replacement = Merge(type, results, validation);
                    hasCollision |= replacement is { Count: > 1 };
                    if (!ReferenceEquals(live, replacement) && (live == null || replacement == null || !live.SequenceEqual(replacement)))
                    {
                        changes[key] = replacement;
                        changed = true;
                    }
                }

                // Sorting ties is not stable. An existing collision can change order on a later
                // unrelated Apply; replay it until a complete visit without declarations changes nothing.
                if (hasCollision && (changed || declared.Contains(code)))
                {
                    recheck.Add(code);
                }
            }

            return changes;

            ConcurrentQueue<string> CurrentBucket(string type, string code) => _buckets.TryGetValue((type, code), out var bucket)
                ? bucket : _typeLookup.GetValueOrDefault(type)?.GetValueOrDefault(code);

            void IncludeStaleBuckets()
            {
                for (int i = 0; i < _hierarchy.Types.Length; i++)
                {
                    string type = _hierarchy.Types[i];
                    if (!_typeLookup.TryGetValue(type, out var buckets))
                    {
                        // A missing type inherits even codes not present in this Apply's declarations.
                        foreach (var existing in _typeLookup.Values)
                        {
                            codes.UnionWith(existing.Keys);
                        }

                        continue;
                    }

                    bool stale = false;
                    foreach (var (code, queue) in buckets)
                    {
                        if (queue.Count > 1)
                        {
                            codes.Add(code);
                        }

                        stale |= queue.IsEmpty || queue.Any(url => !TryGetValue(url, out var info) || info.Code != code);
                    }

                    // If an ancestor bucket has a URL this type lacks, replay the code so a prior delete
                    // that removed a blocking head lets the inherited candidate be retried.
                    for (int parent = _hierarchy.Parents[i]; parent >= 0; parent = _hierarchy.Parents[parent])
                    {
                        if (!_typeLookup.TryGetValue(_hierarchy.Types[parent], out var parentBuckets))
                        {
                            continue;
                        }

                        foreach (var (code, parentQueue) in parentBuckets)
                        {
                            if (codes.Contains(code) || parentQueue.IsEmpty)
                            {
                                continue;
                            }

                            if (!buckets.TryGetValue(code, out var childQueue) || !BucketContainsAll(childQueue, parentQueue))
                            {
                                codes.Add(code);
                            }
                        }
                    }

                    if (!stale)
                    {
                        continue;
                    }

                    foreach (var (oldCode, urls) in buckets)
                    {
                        codes.Add(oldCode);
                        foreach (var info in ReadLive(urls))
                        {
                            var key = (type, info.Code);
                            if (!regrouped.TryGetValue(key, out var entries))
                            {
                                regrouped.Add(key, entries = new List<SearchParameterInfo>());
                            }

                            entries.Add(info);
                            codes.Add(info.Code);
                        }

                        regrouped.TryAdd((type, oldCode), new List<SearchParameterInfo>());
                    }
                }
            }

            static bool BucketContainsAll(ConcurrentQueue<string> child, ConcurrentQueue<string> parent)
            {
                if (parent.Count == 1 && child.Count == 1 && parent.TryPeek(out var parentUrl) && child.TryPeek(out var childUrl))
                {
                    return string.Equals(parentUrl, childUrl, StringComparison.Ordinal);
                }

                foreach (string url in parent)
                {
                    if (!child.Contains(url, StringComparer.Ordinal))
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        private IEnumerable<SearchParameterInfo> ReadLive(ConcurrentQueue<string> queue)
        {
            if (queue != null)
            {
                foreach (string url in queue)
                {
                    if (TryGetValue(url, out var info))
                    {
                        yield return info;
                    }
                }
            }
        }

        private ConcurrentQueue<string> Merge(string type, SearchParameterInfo[] candidates, SearchParameterDefinitionBuilder.ValidationResult validation)
        {
            if (candidates.Length == 0)
            {
                return null;
            }

            var firstCandidate = candidates[0];
            ValidateUrl(firstCandidate);
            if (candidates.Length == 1)
            {
                return new ConcurrentQueue<string>(new[] { firstCandidate.Url.OriginalString });
            }

            var accepted = new List<SearchParameterInfo> { firstCandidate };
            for (int i = 1; i < candidates.Length; i++)
            {
                var incoming = candidates[i];
                ValidateUrl(incoming);
                var first = accepted[0];
                bool baseType = first.IsBaseTypeSearchParameter() || incoming.IsBaseTypeSearchParameter();
                if (EffectiveType(first) != EffectiveType(incoming))
                {
                    _logger.LogWarning("The types of the incoming and existing search parameter are different.");
                    continue;
                }

                if (_comparer.CompareExpression(incoming.Expression, first.Expression, baseType) == int.MinValue)
                {
                    _logger.LogWarning("The expressions of the incoming and existing search parameter are different.");
                    continue;
                }

                if (incoming.Type == SearchParamType.Composite && _comparer.CompareComponent(Components(incoming), Components(first)) != 0)
                {
                    _logger.LogWarning("The components of the incoming and existing search parameter are different.");
                    continue;
                }

                accepted.Add(incoming);
                accepted.Sort((x, y) => baseType ? _comparer.CompareExpression(x.Expression, y.Expression, true) : _comparer.CompareExpression(y.Expression, x.Expression));
            }

            return new ConcurrentQueue<string>(accepted.Select(p => p.Url.OriginalString));

            void ValidateUrl(SearchParameterInfo candidate)
            {
                if (string.IsNullOrWhiteSpace(candidate.Url?.OriginalString))
                {
                    _logger.LogError("Search parameter has no URL. ResourceType={ResourceType}, Code={Code}, Type={Type}", type, candidate.Code, candidate.Type);
                    throw new InvalidOperationException($"Search parameter '{candidate.Code}' on resource type '{type}' has no URL.");
                }
            }

            static List<(string, string)> Components(SearchParameterInfo p) =>
                p.Component?.Select(c => (c.DefinitionUrl.OriginalString, c.Expression)).ToList() ?? [];

            SearchParamType EffectiveType(SearchParameterInfo info) =>
                info.Type == SearchParamType.Reference && info.Code == "_profile" &&
                (validation.FixesProfile(info) || _accepted.Any(earlier => earlier.FixesProfile(info))) ? SearchParamType.Uri : info.Type;
        }

        private struct VisitState
        {
            public bool Visited;
            public ConcurrentQueue<string> Live;
            public SearchParameterInfo[] Inherited;
            public SearchParameterInfo[] Results;
        }

        // An index into the version's resource types and the visit order of the original recursive builder.
        private sealed class Hierarchy
        {
            private readonly Dictionary<string, int> _indices;
            private readonly bool[] _hasChildren;

            public Hierarchy(IModelInfoProvider model)
            {
                var types = new List<string>();
                var parents = new List<int>();
                var indices = new Dictionary<string, int>(StringComparer.Ordinal);
                var visits = new List<int>();
                foreach (string type in model.GetResourceTypeNames())
                {
                    var chain = new Stack<int>();
                    for (int i = Index(type); i >= 0; i = parents[i])
                    {
                        chain.Push(i);
                    }

                    visits.AddRange(chain);
                }

                var hasChildren = new bool[types.Count];
                for (int i = 0; i < parents.Count; i++)
                {
                    if (parents[i] >= 0)
                    {
                        hasChildren[parents[i]] = true;
                    }
                }

                Types = types.ToArray();
                Parents = parents.ToArray();
                Visits = visits.ToArray();
                _indices = indices;
                _hasChildren = hasChildren;

                int Index(string type)
                {
                    if (indices.TryGetValue(type, out int index))
                    {
                        return index;
                    }

                    index = types.Count;
                    types.Add(type);
                    parents.Add(-1);

                    // Sentinel -1 terminates cyclic base chains as roots.
                    indices.Add(type, -1);
                    var baseType = model.GetTypeForFhirType(type)?.BaseType;
                    var parent = baseType == null ? null : model.GetFhirTypeNameForType(baseType);
                    if (parent != null && !string.Equals(parent, KnownResourceTypes.Base, StringComparison.OrdinalIgnoreCase))
                    {
                        parents[index] = Index(parent);
                    }

                    indices[type] = index;
                    return index;
                }
            }

            public string[] Types { get; }

            public int[] Parents { get; }

            public int[] Visits { get; }

            public bool IsLeaf(string type) => _indices.TryGetValue(type, out int index) && index >= 0 && !_hasChildren[index];
        }
    }
}
