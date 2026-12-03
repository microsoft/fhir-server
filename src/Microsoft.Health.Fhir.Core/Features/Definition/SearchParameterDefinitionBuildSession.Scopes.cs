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
    /// The staged url and bucket layers behind a session.
    /// </content>
    internal sealed partial class SearchParameterDefinitionBuildSession
    {
        /// <summary>
        /// A staged overlay over published urls, tracking the urls staged by this session and by the current <see cref="Apply"/>.
        /// </summary>
        internal sealed class UrlScope
        {
            private readonly ConcurrentDictionary<string, SearchParameterInfo> _published;
            private readonly Dictionary<string, StagedUrl> _staged = new(StringComparer.Ordinal);
            private readonly Dictionary<string, StagedUrl> _pending = new(StringComparer.Ordinal);

            public UrlScope(ConcurrentDictionary<string, SearchParameterInfo> published)
            {
                _published = published;
            }

            public SearchParameterInfo this[string url] => TryGetValue(url, out SearchParameterInfo value) ? value : throw new KeyNotFoundException(url);

            public bool TryGetValue(string url, out SearchParameterInfo value)
            {
                ArgumentNullException.ThrowIfNull(url);

                if (_pending.TryGetValue(url, out StagedUrl staged) || _staged.TryGetValue(url, out staged))
                {
                    value = staged.Value;
                    return true;
                }

                return _published.TryGetValue(url, out value);
            }

            public SearchParameterInfo GetOrAdd(string url, Func<string, SearchParameterInfo> valueFactory)
            {
                if (TryGetValue(url, out SearchParameterInfo value))
                {
                    return value;
                }

                value = valueFactory(url);
                _pending[url] = new StagedUrl(value, Overwrite: false);
                return value;
            }

            public void Set(string url, SearchParameterInfo value)
            {
                if (TryGetValue(url, out SearchParameterInfo current) && ReferenceEquals(current, value))
                {
                    return;
                }

                _pending[url] = new StagedUrl(value, Overwrite: true);
            }

            /// <summary>
            /// Whether the current <see cref="Apply"/> added or replaced the definition behind <paramref name="url"/>.
            /// </summary>
            public bool IsPending(string url) => _pending.ContainsKey(url);

            public void Commit()
            {
                foreach (KeyValuePair<string, StagedUrl> entry in _pending)
                {
                    _staged[entry.Key] = entry.Value;
                }

                _pending.Clear();
            }

            public void Discard() => _pending.Clear();

            public void Publish()
            {
                foreach (KeyValuePair<string, StagedUrl> entry in _staged)
                {
                    if (entry.Value.Overwrite)
                    {
                        _published[entry.Key] = entry.Value.Value;
                    }
                    else
                    {
                        _published.TryAdd(entry.Key, entry.Value.Value);
                    }
                }
            }

            private readonly record struct StagedUrl(SearchParameterInfo Value, bool Overwrite);
        }

        /// <summary>
        /// A staged overlay over published resource type buckets, tracking the buckets staged by this session and by the current <see cref="Apply"/>.
        /// A null bucket is a removed code.
        /// </summary>
        private sealed class BucketScope
        {
            private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> _published;
            private readonly Dictionary<string, StagedType> _staged = new(StringComparer.Ordinal);
            private readonly Dictionary<string, StagedType> _pending = new(StringComparer.Ordinal);

            public BucketScope(ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> published)
            {
                _published = published;
            }

            public bool TypeExists(string resourceType) =>
                _pending.ContainsKey(resourceType) || _staged.ContainsKey(resourceType) || _published.ContainsKey(resourceType);

            public ConcurrentQueue<string> GetBucket(string resourceType, string code)
            {
                if (TryGetStagedBucket(_pending, resourceType, code, out ConcurrentQueue<string> bucket) ||
                    TryGetStagedBucket(_staged, resourceType, code, out bucket))
                {
                    return bucket;
                }

                return _published.TryGetValue(resourceType, out ConcurrentDictionary<string, ConcurrentQueue<string>> buckets) &&
                    buckets.TryGetValue(code, out bucket)
                    ? bucket
                    : null;
            }

            /// <summary>
            /// The published buckets of <paramref name="resourceType"/>, in enumeration order. Empty for types this session created.
            /// </summary>
            public IEnumerable<KeyValuePair<string, ConcurrentQueue<string>>> GetPublishedBuckets(string resourceType)
            {
                bool isNew = (_staged.TryGetValue(resourceType, out StagedType stagedType) && stagedType.IsNew) ||
                    (_pending.TryGetValue(resourceType, out stagedType) && stagedType.IsNew);

                return !isNew && _published.TryGetValue(resourceType, out ConcurrentDictionary<string, ConcurrentQueue<string>> buckets)
                    ? buckets
                    : Enumerable.Empty<KeyValuePair<string, ConcurrentQueue<string>>>();
            }

            /// <summary>
            /// The codes of <paramref name="resourceType"/> that have a bucket.
            /// </summary>
            public IEnumerable<string> GetCodes(string resourceType)
            {
                var codes = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                AddRange(GetPublishedBuckets(resourceType).Select(bucket => bucket.Key));
                if (_staged.TryGetValue(resourceType, out StagedType stagedType))
                {
                    AddRange(stagedType.Buckets.Keys);
                }

                if (_pending.TryGetValue(resourceType, out StagedType pendingType))
                {
                    AddRange(pendingType.Buckets.Keys);
                }

                return codes.Where(code => GetBucket(resourceType, code) != null);

                void AddRange(IEnumerable<string> layerCodes)
                {
                    foreach (string code in layerCodes)
                    {
                        if (seen.Add(code))
                        {
                            codes.Add(code);
                        }
                    }
                }
            }

            /// <summary>
            /// Starts an empty resource type dictionary for a type that has none.
            /// </summary>
            public void CreateType(string resourceType)
            {
                _pending[resourceType] = new StagedType(isNew: true);
            }

            public void SetBucket(string resourceType, string code, ConcurrentQueue<string> bucket)
            {
                ConcurrentQueue<string> current = GetBucket(resourceType, code);
                if (current == bucket || (current != null && bucket != null && current.SequenceEqual(bucket, StringComparer.Ordinal)))
                {
                    return;
                }

                if (!_pending.TryGetValue(resourceType, out StagedType stagedType))
                {
                    stagedType = new StagedType(isNew: false);
                    _pending[resourceType] = stagedType;
                }

                stagedType.Buckets[code] = bucket;
            }

            public void Commit()
            {
                foreach (KeyValuePair<string, StagedType> pending in _pending)
                {
                    if (!_staged.TryGetValue(pending.Key, out StagedType staged))
                    {
                        _staged[pending.Key] = pending.Value;
                        continue;
                    }

                    foreach (KeyValuePair<string, ConcurrentQueue<string>> bucket in pending.Value.Buckets)
                    {
                        staged.Buckets[bucket.Key] = bucket.Value;
                    }
                }

                _pending.Clear();
            }

            public void Discard() => _pending.Clear();

            public void Publish()
            {
                foreach (KeyValuePair<string, StagedType> staged in _staged)
                {
                    if (staged.Value.IsNew)
                    {
                        var buckets = new ConcurrentDictionary<string, ConcurrentQueue<string>>();
                        foreach (KeyValuePair<string, ConcurrentQueue<string>> bucket in staged.Value.Buckets.Where(bucket => bucket.Value != null))
                        {
                            buckets[bucket.Key] = bucket.Value;
                        }

                        _published[staged.Key] = buckets;
                        continue;
                    }

                    ConcurrentDictionary<string, ConcurrentQueue<string>> published = _published.GetOrAdd(
                        staged.Key,
                        _ => new ConcurrentDictionary<string, ConcurrentQueue<string>>());

                    foreach (KeyValuePair<string, ConcurrentQueue<string>> bucket in staged.Value.Buckets)
                    {
                        if (bucket.Value == null)
                        {
                            published.TryRemove(bucket.Key, out _);
                        }
                        else
                        {
                            published[bucket.Key] = bucket.Value;
                        }
                    }
                }
            }

            private static bool TryGetStagedBucket(
                Dictionary<string, StagedType> layer,
                string resourceType,
                string code,
                out ConcurrentQueue<string> bucket)
            {
                if (layer.TryGetValue(resourceType, out StagedType stagedType))
                {
                    if (stagedType.Buckets.TryGetValue(code, out bucket))
                    {
                        return true;
                    }

                    if (stagedType.IsNew)
                    {
                        bucket = null;
                        return true;
                    }
                }

                bucket = null;
                return false;
            }

            private sealed class StagedType
            {
                public StagedType(bool isNew)
                {
                    IsNew = isNew;
                }

                public bool IsNew { get; }

                public Dictionary<string, ConcurrentQueue<string>> Buckets { get; } = new(StringComparer.Ordinal);
            }
        }
    }
}
