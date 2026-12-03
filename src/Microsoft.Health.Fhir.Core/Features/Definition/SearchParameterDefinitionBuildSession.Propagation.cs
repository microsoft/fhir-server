// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Definition
{
    /// <content>
    /// The replay of a full rebuild's visit order over the buckets an apply can change.
    /// </content>
    internal sealed partial class SearchParameterDefinitionBuildSession
    {
        /// <summary>
        /// Replays the original inheritance walk of one <see cref="Apply"/> for the buckets it can change.
        /// </summary>
        /// <remarks>
        /// A full rebuild visits every resource type's chain (e.g., Resource, DomainResource, then the type) in model order,
        /// so a base type is revisited once per descendant and each visit re-merges what earlier visits wrote.
        /// The replay keeps that visit order but stops recomputing a bucket once a visit reproduces the previous
        /// visit's input with a settled base, because every later visit then yields the same output.
        /// </remarks>
        private sealed class Propagation
        {
            private static readonly IReadOnlyList<SearchParameterInfo> NoResults = Array.Empty<SearchParameterInfo>();

            private readonly SearchParameterDefinitionBuildSession _session;
            private readonly Dictionary<string, Dictionary<string, List<SearchParameterInfo>>> _declared = new(StringComparer.Ordinal);
            private readonly HashSet<string> _fullTypes = new(StringComparer.Ordinal);
            private readonly Dictionary<string, HashSet<string>> _dirtyCodes = new(StringComparer.Ordinal);
            private readonly HashSet<string> _typesWithStaleEntries = new(StringComparer.Ordinal);
            private readonly HashSet<string> _settledTypes = new(StringComparer.Ordinal);
            private readonly Dictionary<string, List<string>> _fullTypeCodes = new(StringComparer.Ordinal);
            private readonly Dictionary<string, HashSet<string>> _resultCodes = new(StringComparer.Ordinal);
            private readonly Dictionary<(string ResourceType, string Code), VisitState> _visits = new();
            private readonly Dictionary<(string ResourceType, string Code), IReadOnlyList<SearchParameterInfo>> _unchangedResults = new();

            public Propagation(SearchParameterDefinitionBuildSession session, List<(string ResourceType, SearchParameterInfo SearchParameter)> declaredEntries)
            {
                _session = session;

                foreach ((string resourceType, SearchParameterInfo searchParameter) in declaredEntries)
                {
                    if (!_declared.TryGetValue(resourceType, out Dictionary<string, List<SearchParameterInfo>> byCode))
                    {
                        byCode = new Dictionary<string, List<SearchParameterInfo>>(StringComparer.Ordinal);
                        _declared[resourceType] = byCode;
                    }

                    if (!byCode.TryGetValue(searchParameter.Code, out List<SearchParameterInfo> searchParameters))
                    {
                        searchParameters = new List<SearchParameterInfo>();
                        byCode[searchParameter.Code] = searchParameters;
                    }

                    searchParameters.Add(searchParameter);
                }
            }

            private ModelInheritance Inheritance => _session._inheritance;

            private UrlScope Urls => _session._urls;

            private BucketScope Buckets => _session._buckets;

            public void Run()
            {
                MarkMissingTypes();

                if (!_session._staleEntriesPurged)
                {
                    MarkStaleEntries();
                }

                MarkDeclaredEntries();

                foreach (string resourceType in Inheritance.ResourceTypeNames)
                {
                    foreach (string type in Inheritance.ChainByResourceType[resourceType])
                    {
                        Visit(type);
                    }
                }
            }

            /// <summary>
            /// A type without a dictionary is built from scratch, and so is everything that inherits from it.
            /// </summary>
            private void MarkMissingTypes()
            {
                foreach (string type in Inheritance.TopologicalOrder)
                {
                    if (Buckets.TypeExists(type))
                    {
                        continue;
                    }

                    Buckets.CreateType(type);
                    if (_fullTypes.Add(type))
                    {
                        _fullTypes.UnionWith(Inheritance.DescendantsIncludingSelf[type]);
                    }
                }
            }

            /// <summary>
            /// A full rebuild drops urls that are no longer defined, regroups urls whose definition changed code,
            /// and drops empty buckets. Mark those buckets so the replay rewrites them.
            /// </summary>
            private void MarkStaleEntries()
            {
                foreach (string type in Inheritance.TopologicalOrder)
                {
                    foreach (KeyValuePair<string, ConcurrentQueue<string>> bucket in Buckets.GetPublishedBuckets(type))
                    {
                        bool stale = bucket.Value.IsEmpty;
                        foreach (string url in bucket.Value)
                        {
                            if (string.IsNullOrWhiteSpace(url) || !Urls.TryGetValue(url, out SearchParameterInfo searchParameter))
                            {
                                stale = true;
                            }
                            else if (!string.Equals(searchParameter.Code, bucket.Key, StringComparison.Ordinal))
                            {
                                stale = true;
                                MarkDirty(type, searchParameter.Code);
                            }
                        }

                        if (stale)
                        {
                            _typesWithStaleEntries.Add(type);
                            MarkDirty(type, bucket.Key);
                        }
                    }
                }
            }

            private void MarkDeclaredEntries()
            {
                foreach (KeyValuePair<string, Dictionary<string, List<SearchParameterInfo>>> byType in _declared)
                {
                    if (!Inheritance.DescendantsIncludingSelf.ContainsKey(byType.Key))
                    {
                        continue;
                    }

                    foreach (KeyValuePair<string, List<SearchParameterInfo>> byCode in byType.Value)
                    {
                        if (byCode.Value.Any(searchParameter => !IsAlreadyPropagated(byType.Key, searchParameter)))
                        {
                            MarkDirty(byType.Key, byCode.Key);
                        }
                    }
                }
            }

            /// <summary>
            /// Whether an unchanged definition is already in its bucket on <paramref name="resourceType"/> and every descendant,
            /// so applying it again cannot change any bucket. The always-injected _type definition is the common case.
            /// </summary>
            private bool IsAlreadyPropagated(string resourceType, SearchParameterInfo searchParameter)
            {
                string url = searchParameter.Url?.OriginalString;
                if (url == null || Urls.IsPending(url))
                {
                    return false;
                }

                foreach (string type in Inheritance.DescendantsIncludingSelf[resourceType])
                {
                    ConcurrentQueue<string> bucket = Buckets.GetBucket(type, searchParameter.Code);
                    if (_fullTypes.Contains(type) || bucket == null || !bucket.Contains(url, StringComparer.Ordinal))
                    {
                        return false;
                    }
                }

                return true;
            }

            private void MarkDirty(string resourceType, string code)
            {
                foreach (string type in Inheritance.DescendantsIncludingSelf[resourceType])
                {
                    if (_fullTypes.Contains(type))
                    {
                        continue;
                    }

                    if (!_dirtyCodes.TryGetValue(type, out HashSet<string> codes))
                    {
                        codes = new HashSet<string>(StringComparer.Ordinal);
                        _dirtyCodes[type] = codes;
                    }

                    codes.Add(code);
                }
            }

            private bool IsRecomputed(string resourceType, string code) =>
                _fullTypes.Contains(resourceType) || (_dirtyCodes.TryGetValue(resourceType, out HashSet<string> codes) && codes.Contains(code));

            private void Visit(string resourceType)
            {
                if (_settledTypes.Contains(resourceType))
                {
                    return;
                }

                IReadOnlyCollection<string> codes;
                if (_fullTypes.Contains(resourceType))
                {
                    codes = GetFullTypeCodes(resourceType);
                }
                else if (_dirtyCodes.TryGetValue(resourceType, out HashSet<string> dirtyCodes))
                {
                    codes = dirtyCodes;
                }
                else
                {
                    _settledTypes.Add(resourceType);
                    return;
                }

                // Read every bucket of this visit before writing any, as a full rebuild reads the whole dictionary first.
                Dictionary<string, List<SearchParameterInfo>> liveByCode = ReadLiveEntries(resourceType, codes);
                string baseType = Inheritance.ParentByType[resourceType];
                var merges = new List<(string Code, IReadOnlyList<SearchParameterInfo> Results)>();
                bool settled = true;

                foreach (string code in codes)
                {
                    if (!_visits.TryGetValue((resourceType, code), out VisitState visit))
                    {
                        visit = new VisitState();
                        _visits[(resourceType, code)] = visit;
                    }

                    if (visit.Settled)
                    {
                        continue;
                    }

                    IReadOnlyList<SearchParameterInfo> results = Union(
                        liveByCode.TryGetValue(code, out List<SearchParameterInfo> live) ? live : NoResults,
                        GetResults(baseType, code),
                        GetDeclared(resourceType, code));

                    if (visit.Results != null && SameSequence(visit.Results, results))
                    {
                        // Same input as the last visit, so the bucket already holds this visit's output.
                        visit.Settled = IsSettled(baseType, code);
                    }
                    else
                    {
                        visit.Results = results;
                        merges.Add((code, results));
                    }

                    settled &= visit.Settled;
                }

                foreach ((string code, IReadOnlyList<SearchParameterInfo> results) in merges)
                {
                    Buckets.SetBucket(resourceType, code, _session.Merge(resourceType, results));
                }

                _typesWithStaleEntries.Remove(resourceType);

                if (settled)
                {
                    _settledTypes.Add(resourceType);
                }
            }

            /// <summary>
            /// What flowed into <paramref name="resourceType"/> for <paramref name="code"/> on its latest visit, including
            /// definitions its merge rejected; descendants inherit all of them.
            /// </summary>
            private IReadOnlyList<SearchParameterInfo> GetResults(string resourceType, string code)
            {
                if (resourceType == null)
                {
                    return NoResults;
                }

                if (IsRecomputed(resourceType, code))
                {
                    return _visits.TryGetValue((resourceType, code), out VisitState visit) ? visit.Results : NoResults;
                }

                if (!_unchangedResults.TryGetValue((resourceType, code), out IReadOnlyList<SearchParameterInfo> results))
                {
                    results = Union(
                        ReadLiveEntries(Buckets.GetBucket(resourceType, code)),
                        GetResults(Inheritance.ParentByType[resourceType], code),
                        GetDeclared(resourceType, code));
                    _unchangedResults[(resourceType, code)] = results;
                }

                return results;
            }

            // Run() always visits ancestors before descendants, so an absent _visits entry for a recomputed
            // base means the base is in _fullTypes without this code and will never visit it.
            private bool IsSettled(string resourceType, string code) =>
                resourceType == null ||
                !IsRecomputed(resourceType, code) ||
                !_visits.TryGetValue((resourceType, code), out VisitState visit) ||
                visit.Settled;

            private IReadOnlyList<SearchParameterInfo> GetDeclared(string resourceType, string code) =>
                _declared.TryGetValue(resourceType, out Dictionary<string, List<SearchParameterInfo>> byCode) &&
                byCode.TryGetValue(code, out List<SearchParameterInfo> searchParameters)
                    ? searchParameters
                    : NoResults;

            /// <summary>
            /// Every code that can have a bucket on a type built from scratch, fixed on its first visit.
            /// </summary>
            private List<string> GetFullTypeCodes(string resourceType)
            {
                if (!_fullTypeCodes.TryGetValue(resourceType, out List<string> codes))
                {
                    codes = Buckets.GetCodes(resourceType).ToList();
                    var seen = new HashSet<string>(codes, StringComparer.Ordinal);
                    codes.AddRange(GetResultCodes(resourceType).Where(seen.Add));
                    _fullTypeCodes[resourceType] = codes;
                }

                return codes;
            }

            /// <summary>
            /// The codes of everything that can flow into <paramref name="resourceType"/>.
            /// </summary>
            private HashSet<string> GetResultCodes(string resourceType)
            {
                if (!_resultCodes.TryGetValue(resourceType, out HashSet<string> codes))
                {
                    string baseType = Inheritance.ParentByType[resourceType];
                    codes = baseType == null
                        ? new HashSet<string>(StringComparer.Ordinal)
                        : new HashSet<string>(GetResultCodes(baseType), StringComparer.Ordinal);

                    foreach (string code in Buckets.GetCodes(resourceType))
                    {
                        codes.UnionWith(ReadLiveEntries(Buckets.GetBucket(resourceType, code)).Select(searchParameter => searchParameter.Code));
                    }

                    if (_declared.TryGetValue(resourceType, out Dictionary<string, List<SearchParameterInfo>> byCode))
                    {
                        codes.UnionWith(byCode.Keys);
                    }

                    _resultCodes[resourceType] = codes;
                }

                return codes;
            }

            private Dictionary<string, List<SearchParameterInfo>> ReadLiveEntries(string resourceType, IReadOnlyCollection<string> codes)
            {
                var liveByCode = new Dictionary<string, List<SearchParameterInfo>>(StringComparer.Ordinal);

                if (_typesWithStaleEntries.Contains(resourceType))
                {
                    // Urls may sit under another code's bucket; regroup them in dictionary order as a full rebuild would.
                    var seen = new HashSet<SearchParameterInfo>();
                    foreach (KeyValuePair<string, ConcurrentQueue<string>> bucket in Buckets.GetPublishedBuckets(resourceType))
                    {
                        foreach (SearchParameterInfo searchParameter in ReadLiveEntries(bucket.Value))
                        {
                            if (codes.Contains(searchParameter.Code) && seen.Add(searchParameter))
                            {
                                if (!liveByCode.TryGetValue(searchParameter.Code, out List<SearchParameterInfo> live))
                                {
                                    live = new List<SearchParameterInfo>();
                                    liveByCode[searchParameter.Code] = live;
                                }

                                live.Add(searchParameter);
                            }
                        }
                    }

                    return liveByCode;
                }

                foreach (string code in codes)
                {
                    liveByCode[code] = ReadLiveEntries(Buckets.GetBucket(resourceType, code)).ToList();
                }

                return liveByCode;
            }

            private IEnumerable<SearchParameterInfo> ReadLiveEntries(ConcurrentQueue<string> bucket)
            {
                if (bucket == null)
                {
                    yield break;
                }

                foreach (string url in bucket)
                {
                    if (Urls.TryGetValue(url, out SearchParameterInfo searchParameter))
                    {
                        yield return searchParameter;
                    }
                }
            }

            private static List<SearchParameterInfo> Union(
                IEnumerable<SearchParameterInfo> live,
                IReadOnlyList<SearchParameterInfo> inherited,
                IReadOnlyList<SearchParameterInfo> declared)
            {
                var seen = new HashSet<SearchParameterInfo>();
                var results = new List<SearchParameterInfo>();
                foreach (SearchParameterInfo searchParameter in live.Concat(inherited).Concat(declared))
                {
                    if (seen.Add(searchParameter))
                    {
                        results.Add(searchParameter);
                    }
                }

                return results;
            }

            private static bool SameSequence(IReadOnlyList<SearchParameterInfo> x, IReadOnlyList<SearchParameterInfo> y)
            {
                if (x.Count != y.Count)
                {
                    return false;
                }

                for (int i = 0; i < x.Count; i++)
                {
                    if (!ReferenceEquals(x[i], y[i]))
                    {
                        return false;
                    }
                }

                return true;
            }

            private sealed class VisitState
            {
                public IReadOnlyList<SearchParameterInfo> Results { get; set; }

                public bool Settled { get; set; }
            }
        }
    }
}
