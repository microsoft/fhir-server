// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Json;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Scaling
{
    /// <summary>
    /// Produces copy <c>k</c> of a seed dataset with unique ids. Copy 0 keeps the original ids. For other copies every
    /// non-shared resource id becomes <c>Guid(XxHash128("{k}/{id}"))</c>; references to non-shared resources and string
    /// values equal to the resource's own id (for example <c>identifier.value</c>) are rewritten the same way, so copies
    /// stay referentially intact. Shared (replicated) types are emitted once, by copy 0, and references to them are kept.
    /// </summary>
    internal sealed class IdScaler : IJsonStringRewriter
    {
        private int _copy;
        private string _originalId;
        private byte[] _originalIdUtf8;
        private string _newId;

        /// <summary>Returns true if the type is shared across copies (emitted only by copy 0).</summary>
        public static bool IsSharedType(string resourceType) => PlacementRules.ReplicatedTypes.Contains(resourceType);

        /// <summary>
        /// Returns true for files whose resources already reference ids of several copies (for example cohort Groups that span
        /// copies). They are emitted once, by copy 0, without rewriting.
        /// </summary>
        public static bool IsCopyZeroOnlyFile(string fileName) => fileName.EndsWith("-copy0.ndjson", StringComparison.OrdinalIgnoreCase);

        /// <summary>Id of resource <paramref name="id"/> in copy <paramref name="copy"/>.</summary>
        public static string ScaledId(int copy, string id)
        {
            if (copy == 0)
            {
                return id;
            }

            byte[] hash = XxHash128.Hash(Encoding.UTF8.GetBytes(string.Concat(copy.ToString(CultureInfo.InvariantCulture), "/", id)));
            return new Guid(hash).ToString("D");
        }

        /// <summary>Prepares the rewriter for one resource of copy <paramref name="copy"/>.</summary>
        public void Begin(int copy, string originalId)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(copy);
            _copy = copy;
            _originalId = originalId ?? throw new ArgumentNullException(nameof(originalId));
            _originalIdUtf8 = Encoding.UTF8.GetBytes(originalId);
            _newId = ScaledId(copy, originalId);
        }

        /// <inheritdoc />
        public bool TryRewriteRootId(string id, out string replacement)
        {
            replacement = _newId;
            return _copy != 0 && string.Equals(id, _originalId, StringComparison.Ordinal);
        }

        /// <inheritdoc />
        public bool TryRewriteReference(string reference, out string replacement)
        {
            replacement = null;
            if (_copy == 0)
            {
                return false;
            }

            string prefix = string.Empty;
            string local = reference;
            if (TrySplitAbsoluteReference(reference, out string baseUrl, out string relative))
            {
                prefix = baseUrl;
                local = relative;
            }

            if (!TrySplitLocalReference(local, out string type, out string id, out string suffix) || IsSharedType(type))
            {
                return false;
            }

            replacement = string.Concat(prefix, type, "/", ScaledId(_copy, id), suffix);
            return true;
        }

        /// <summary>
        /// Splits <c>http(s)://host/base/Type/id[/_history/v]</c> into the base (ending in <c>/</c>) and the relative part,
        /// so copies of absolute references stay unique and consistent with their local counterparts.
        /// </summary>
        internal static bool TrySplitAbsoluteReference(string reference, out string baseUrl, out string relative)
        {
            baseUrl = relative = null;
            if (reference == null
                || !(reference.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || reference.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                || reference.Contains('?', StringComparison.Ordinal)
                || reference.Contains('#', StringComparison.Ordinal))
            {
                return false;
            }

            int history = reference.IndexOf("/_history/", StringComparison.Ordinal);
            int end = history >= 0 ? history : reference.Length;
            int idSlash = reference.LastIndexOf("/", end - 1, StringComparison.Ordinal);
            if (idSlash <= 0)
            {
                return false;
            }

            int typeSlash = reference.LastIndexOf("/", idSlash - 1, StringComparison.Ordinal);
            if (typeSlash < "https://".Length - 1)
            {
                return false;
            }

            baseUrl = reference[..(typeSlash + 1)];
            relative = reference[(typeSlash + 1)..];
            return true;
        }

        /// <inheritdoc />
        public bool TryRewriteOther(ReadOnlySpan<byte> utf8Value, out string replacement)
        {
            replacement = _newId;
            return _copy != 0 && utf8Value.SequenceEqual(_originalIdUtf8);
        }

        /// <summary>Splits a local <c>Type/id[/_history/v]</c> reference.</summary>
        internal static bool TrySplitLocalReference(string reference, out string type, out string id, out string suffix)
        {
            type = id = suffix = null;
            if (string.IsNullOrEmpty(reference) || reference[0] == '#' || reference.Contains("://", StringComparison.Ordinal) || reference.Contains('?', StringComparison.Ordinal) || reference.StartsWith("urn:", StringComparison.Ordinal))
            {
                return false;
            }

            int slash = reference.IndexOf('/', StringComparison.Ordinal);
            if (slash <= 0 || slash == reference.Length - 1 || !char.IsUpper(reference[0]))
            {
                return false;
            }

            int next = reference.IndexOf('/', slash + 1, StringComparison.Ordinal);
            if (next >= 0 && !reference.AsSpan(next).StartsWith("/_history/", StringComparison.Ordinal))
            {
                return false;
            }

            type = reference[..slash];
            id = next >= 0 ? reference[(slash + 1)..next] : reference[(slash + 1)..];
            suffix = next >= 0 ? reference[next..] : string.Empty;
            return true;
        }
    }
}
