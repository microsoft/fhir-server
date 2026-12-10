// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text.RegularExpressions;
using EnsureThat;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.Registration;

namespace Microsoft.Health.Fhir.Core.Features.Search.SearchValues
{
    /// <summary>
    /// Provides mechanism to parse a string to an instance of <see cref="ReferenceSearchValue"/>.
    /// </summary>
    public class ReferenceSearchValueParser : IReferenceSearchValueParser
    {
        private const string ResourceTypeCapture = "resourceType";
        private const string ResourceIdCapture = "resourceId";
        private static readonly string[] SupportedSchemes = new string[] { Uri.UriSchemeHttps, Uri.UriSchemeHttp };
        private static readonly string ResourceTypesPattern = string.Join('|', ModelInfoProvider.GetResourceTypeNames());
        private static readonly string ReferenceCaptureRegexPattern = $@"(?<{ResourceTypeCapture}>{ResourceTypesPattern})\/(?<{ResourceIdCapture}>[A-Za-z0-9\-\.]+)(\/_history\/[A-Za-z0-9\-\.]{{1,64}})?";

        private static readonly Regex ReferenceRegex = new Regex(
            ReferenceCaptureRegexPattern,
            RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.ExplicitCapture);

        private readonly RequestContextAccessor<IFhirRequestContext> _fhirRequestContextAccessor;
        private readonly IFhirServerInstanceConfiguration _instanceConfiguration;
        private readonly ResourceIdPolicy _resourceIdPolicy;
        private readonly bool _bareIdsTruncatedWhenIndexed;

        public ReferenceSearchValueParser(
            RequestContextAccessor<IFhirRequestContext> fhirRequestContextAccessor,
            IFhirServerInstanceConfiguration instanceConfiguration,
            ResourceIdPolicy resourceIdPolicy)
            : this(fhirRequestContextAccessor, instanceConfiguration, resourceIdPolicy, runtimeConfiguration: null)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ReferenceSearchValueParser"/> class.
        /// </summary>
        /// <param name="fhirRequestContextAccessor">The request context accessor.</param>
        /// <param name="instanceConfiguration">The server instance configuration.</param>
        /// <param name="resourceIdPolicy">The resource id policy.</param>
        /// <param name="runtimeConfiguration">
        /// The runtime configuration. Bare reference ids (without a resource type) are flagged as truncated only when the data store
        /// truncates them when indexing: SQL Server does, Cosmos DB stores the full value. <c>null</c> assumes SQL Server.
        /// </param>
        public ReferenceSearchValueParser(
            RequestContextAccessor<IFhirRequestContext> fhirRequestContextAccessor,
            IFhirServerInstanceConfiguration instanceConfiguration,
            ResourceIdPolicy resourceIdPolicy,
            IFhirRuntimeConfiguration runtimeConfiguration)
        {
            EnsureArg.IsNotNull(fhirRequestContextAccessor, nameof(fhirRequestContextAccessor));
            EnsureArg.IsNotNull(instanceConfiguration, nameof(instanceConfiguration));

            _fhirRequestContextAccessor = fhirRequestContextAccessor;
            _instanceConfiguration = instanceConfiguration;
            _resourceIdPolicy = EnsureArg.IsNotNull(resourceIdPolicy, nameof(resourceIdPolicy));
            _bareIdsTruncatedWhenIndexed = runtimeConfiguration == null || !KnownDataStores.IsCosmosDbDataStore(runtimeConfiguration.DataStore);
        }

        /// <inheritdoc />
        public ReferenceSearchValue Parse(string s)
        {
            EnsureArg.IsNotNullOrWhiteSpace(s, nameof(s));

            // The regex drops everything after the matched Type/id, so Patient/a/../b would be indexed as Patient/a even though
            // RFC 3986 resolves it to Patient/b, which is what any client following the reference reads. Dot segments are
            // resolved first so that the index matches the reference.
            // A reference that cannot be normalized to a Type/id is kept as its original string, never resolved to another resource.
            string candidate = NormalizeDotSegments(s);
            Match match = candidate == null ? Match.Empty : ReferenceRegex.Match(candidate);

            if (match.Success)
            {
                string resourceTypeInString = match.Groups[ResourceTypeCapture].Value;

                ModelInfoProvider.EnsureValidResourceType(resourceTypeInString, nameof(s));

                string resourceId = match.Groups[ResourceIdCapture].Value;
                int? overlongResourceIdLength = null;

                // Ids longer than the limit are cut off at the limit, as when the limit was fixed at 64.
                // The original length is kept so that callers can log and warn about the truncation.
                if (resourceId.Length > _resourceIdPolicy.MaxLength)
                {
                    overlongResourceIdLength = resourceId.Length;
                    resourceId = resourceId[.._resourceIdPolicy.MaxLength];
                }

                int resourceTypeStartIndex = match.Groups[ResourceTypeCapture].Index;

                if (resourceTypeStartIndex == 0)
                {
                    // This is relative URL.
                    return new ReferenceSearchValue(
                        ReferenceKind.InternalOrExternal,
                        null,
                        resourceTypeInString,
                        resourceId)
                    {
                        OverlongResourceIdLength = overlongResourceIdLength,
                        MaxResourceIdLength = overlongResourceIdLength == null ? null : _resourceIdPolicy.MaxLength,
                    };
                }

                Uri baseUri = null;

                try
                {
                    baseUri = new Uri(candidate.Substring(0, resourceTypeStartIndex), UriKind.RelativeOrAbsolute);

                    // Get the base URI from request context first, then fall back to global instance configuration
                    // This ensures background operations like reindexing can access the base URI when there's no active HTTP context
                    var requestContext = _fhirRequestContextAccessor?.RequestContext;
                    var contextBaseUri = requestContext?.BaseUri ?? _instanceConfiguration?.BaseUri;

                    if (contextBaseUri != null && baseUri == contextBaseUri)
                    {
                        // This is an absolute URL pointing to an internal resource.
                        return new ReferenceSearchValue(
                            ReferenceKind.Internal,
                            null,
                            resourceTypeInString,
                            resourceId)
                        {
                            OverlongResourceIdLength = overlongResourceIdLength,
                            MaxResourceIdLength = overlongResourceIdLength == null ? null : _resourceIdPolicy.MaxLength,
                        };
                    }
                    else if (baseUri.IsAbsoluteUri &&
                        SupportedSchemes.Contains(baseUri.Scheme, StringComparer.OrdinalIgnoreCase))
                    {
                        // This is an absolute URL pointing to an external resource.
                        return new ReferenceSearchValue(
                            ReferenceKind.External,
                            baseUri,
                            resourceTypeInString,
                            resourceId)
                        {
                            OverlongResourceIdLength = overlongResourceIdLength,
                            MaxResourceIdLength = overlongResourceIdLength == null ? null : _resourceIdPolicy.MaxLength,
                        };
                    }
                }
                catch (UriFormatException)
                {
                    // The reference is not a relative reference but is not a valid absolute reference either.
                }
            }

            // A bare id (no resource type) isn't truncated here. SQL Server truncates it to the same limit when indexed;
            // Cosmos DB stores and compares the full value, so it isn't flagged there.
            bool isOverlongBareId = _bareIdsTruncatedWhenIndexed && _resourceIdPolicy.IsTooLong(s);
            return new ReferenceSearchValue(
                ReferenceKind.InternalOrExternal,
                baseUri: null,
                resourceType: null,
                resourceId: s)
            {
                OverlongResourceIdLength = isOverlongBareId ? s.Length : null,
                MaxResourceIdLength = isOverlongBareId ? _resourceIdPolicy.MaxLength : null,
            };
        }

        /// <summary>
        /// Resolves "." and ".." path segments as described in RFC 3986 section 5.2.4. The query and fragment are dropped from a resolved reference, so that the reference regex can only match the resolved path and never a Type/id mentioned in the suffix.
        /// Segments are separated by "/" only, and percent-encoded dots are treated like plain dots.
        /// </summary>
        /// <param name="value">The reference.</param>
        /// <returns>
        /// The reference with dot segments resolved, or <paramref name="value"/> itself when it has none.
        /// <c>null</c> when the value is not an http(s) URL or a relative reference that <see cref="Uri"/> can resolve.
        /// </returns>
        private static string NormalizeDotSegments(string value)
        {
            EnsureArg.IsNotNull(value, nameof(value));

            ReadOnlySpan<char> pathSpan = value.AsSpan();
            int suffixStart = pathSpan.IndexOfAny('?', '#');

            if (suffixStart >= 0)
            {
                pathSpan = pathSpan[..suffixStart];
            }

            if (!ContainsDotSegment(pathSpan))
            {
                return value;
            }

            string path = suffixStart < 0 ? value : pathSpan.ToString();

            // Segments are split on "/" only, but Uri treats "\" as a separator too and could resolve what was not validated.
            if (path.Contains('\\', StringComparison.Ordinal))
            {
                return null;
            }

            try
            {
                if (Uri.TryCreate(path, UriKind.Absolute, out Uri absolute))
                {
                    // Only http(s) URLs are resolved; any other absolute URI with dot segments is not a reference we can trust.
                    return SupportedSchemes.Contains(absolute.Scheme, StringComparer.OrdinalIgnoreCase)
                        ? $"{absolute.GetLeftPart(UriPartial.Authority)}{absolute.AbsolutePath}"
                        : null;
                }

                // Reject traversal above the starting directory before Uri removes the evidence of it. Uri clamps such a
                // reference at the root, so ../Patient/b would otherwise become a local Patient/b.
                int depth = 0;

                foreach (string segment in path.Split('/'))
                {
                    string decoded = segment.Replace("%2e", ".", StringComparison.OrdinalIgnoreCase);

                    if (decoded == "..")
                    {
                        if (depth == 0)
                        {
                            return null;
                        }

                        depth--;
                    }
                    else if (decoded != ".")
                    {
                        depth++;
                    }
                }

                // Resolve a relative reference against a placeholder base so Uri applies the RFC 3986 dot-segment removal.
                var placeholderBase = new Uri("http://placeholder/");
                var resolved = new Uri(placeholderBase, path);

                if (resolved.Host != placeholderBase.Host || resolved.Scheme != placeholderBase.Scheme)
                {
                    // A scheme-relative ("//host/...") or scheme-like ("a:b") value escaped the placeholder base.
                    return null;
                }

                string resolvedPath = resolved.AbsolutePath;
                bool rooted = path[0] == '/';

                return rooted ? resolvedPath : resolvedPath[1..];
            }
            catch (UriFormatException)
            {
                return null;
            }
        }

        private static bool ContainsDotSegment(ReadOnlySpan<char> path)
        {
            // A dot segment needs a "." or a percent-encoded dot.
            if (path.IndexOfAny('.', '%') < 0)
            {
                return false;
            }

            foreach (Range range in path.Split('/'))
            {
                ReadOnlySpan<char> segment = path[range];

                // Percent-encoded dots are equivalent to plain dots (RFC 3986 section 6.2.2.2).
                if (segment.SequenceEqual(".")
                    || segment.SequenceEqual("..")
                    || segment.Equals("%2e", StringComparison.OrdinalIgnoreCase)
                    || segment.Equals(".%2e", StringComparison.OrdinalIgnoreCase)
                    || segment.Equals("%2e.", StringComparison.OrdinalIgnoreCase)
                    || segment.Equals("%2e%2e", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
