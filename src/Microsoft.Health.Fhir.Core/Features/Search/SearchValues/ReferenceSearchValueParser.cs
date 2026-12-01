// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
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
        private static readonly string ResourceTypesPattern = string.Join('|', ModelInfoProvider.GetResourceTypeNames());
        private static readonly string ReferenceCaptureRegexPattern = $@"(?:\A|/)(?<{ResourceTypeCapture}>{ResourceTypesPattern})/(?<{ResourceIdCapture}>[A-Za-z0-9\-\.]+)(/_history/[A-Za-z0-9\-\.]{{1,64}})?\z";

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

            bool normalized = TryNormalizeReferencePath(s, out string path, out string origin);
            Match match = normalized ? ReferenceRegex.Match(path) : Match.Empty;

            if (match.Success && (origin != null || match.Groups[ResourceTypeCapture].Index == 0))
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

                Uri baseUri = null;
                ReferenceKind kind = ReferenceKind.InternalOrExternal;
                bool validBase = origin == null || Uri.TryCreate(
                    origin + path[..match.Groups[ResourceTypeCapture].Index],
                    UriKind.Absolute,
                    out baseUri);

                if (validBase)
                {
                    if (baseUri != null)
                    {
                        Uri contextBaseUri = _fhirRequestContextAccessor.RequestContext?.BaseUri ?? _instanceConfiguration.BaseUri;
                        kind = baseUri == contextBaseUri ? ReferenceKind.Internal : ReferenceKind.External;
                        if (kind == ReferenceKind.Internal)
                        {
                            baseUri = null;
                        }
                    }

                    return new ReferenceSearchValue(kind, baseUri, resourceTypeInString, resourceId)
                    {
                        OverlongResourceIdLength = overlongResourceIdLength,
                        MaxResourceIdLength = overlongResourceIdLength == null ? null : _resourceIdPolicy.MaxLength,
                    };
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

        private static bool TryNormalizeReferencePath(string value, out string path, out string origin)
        {
            path = null;
            origin = null;
            ReadOnlySpan<char> source = value.AsSpan();
            if (source.IndexOfAny("\\\t\r\n") >= 0)
            {
                return false;
            }

            int suffixStart = source.IndexOfAny('?', '#');
            if (suffixStart >= 0)
            {
                source = source[..suffixStart];
            }

            int schemeLength = source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8
                : source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
            if (schemeLength > 0)
            {
                int authorityEnd = source[schemeLength..].IndexOf('/');
                if (authorityEnd < 0)
                {
                    return false;
                }

                authorityEnd += schemeLength;
                origin = source[..authorityEnd].ToString();
                if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri authority) || string.IsNullOrEmpty(authority.Host))
                {
                    return false;
                }

                source = source[authorityEnd..];
            }
            else
            {
                if (source.IsEmpty || source[0] == '/')
                {
                    return false;
                }

                int firstSlash = source.IndexOf('/');
                ReadOnlySpan<char> firstSegment = firstSlash < 0 ? source : source[..firstSlash];
                if (firstSegment.Contains(':'))
                {
                    return false;
                }
            }

            path = source.Length == value.Length ? value : source.ToString();
            path = NormalizeDotSegments(path, origin != null);
            return path != null;
        }

        private static string NormalizeDotSegments(string path, bool absolute)
        {
            if (path.AsSpan().IndexOfAny('.', '%') < 0)
            {
                return path;
            }

            bool hasDotSegment = false;
            foreach (Range segment in path.AsSpan().Split('/'))
            {
                if (GetDotSegmentLength(path.AsSpan()[segment]) > 0)
                {
                    hasDotSegment = true;
                    break;
                }
            }

            if (!hasDotSegment)
            {
                return path;
            }

            var output = new List<string>();
            string[] segments = path.Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                int dots = GetDotSegmentLength(segments[i]);
                if (dots == 0)
                {
                    output.Add(segments[i]);
                    continue;
                }

                if (dots == 2)
                {
                    if (output.Count > (absolute ? 1 : 0))
                    {
                        output.RemoveAt(output.Count - 1);
                    }
                    else if (!absolute)
                    {
                        // Relative underflow is a conservative FHIR policy; absolute paths clamp at the authority root.
                        return null;
                    }
                }

                if (i == segments.Length - 1)
                {
                    output.Add(string.Empty);
                }
            }

            return string.Join('/', output);
        }

        private static int GetDotSegmentLength(ReadOnlySpan<char> segment)
        {
            int dots = 0;
            for (int i = 0; i < segment.Length; i++)
            {
                if (segment[i] == '.')
                {
                    dots++;
                }
                else if (i + 2 < segment.Length && segment[i] == '%' && segment[i + 1] == '2' && (segment[i + 2] == 'e' || segment[i + 2] == 'E'))
                {
                    dots++;
                    i += 2;
                }
                else
                {
                    return 0;
                }
            }

            return dots is 1 or 2 ? dots : 0;
        }
    }
}
