// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Core.Features.Search.Registry
{
    /// <summary>
    /// Identifies the actual definitions and search states held by an instance's SearchParameter cache.
    /// </summary>
    public static class SearchParameterCacheFingerprint
    {
        /// <summary>
        /// The event process used for package-install cache convergence.
        /// </summary>
        public const string UpdateProcessName = "FhirPackageCacheUpdate";

        /// <summary>
        /// An event marker that cannot be mistaken for a valid fingerprint.
        /// </summary>
        public const string InvalidFingerprint = "invalid";

        /// <summary>
        /// Computes an order-independent fingerprint of cached definitions, effective lookup bindings,
        /// and per-resource hashes.
        /// </summary>
        /// <param name="definitions">The local definition manager.</param>
        /// <returns>A SHA-256 fingerprint, or null if a live composite has stale or unresolved bindings.</returns>
        public static string Calculate(ISearchParameterDefinitionManager definitions)
        {
            EnsureArg.IsNotNull(definitions, nameof(definitions));

            SearchParameterInfo[] searchParameters = definitions.AllSearchParameters.ToArray();
            var resourceTypeHashes = definitions.SearchParameterHashMap;
            var bindings = definitions.GetSearchParameterLookupBindings().ToArray();
            var searchParameterBindings = bindings
                .OrderBy(binding => binding.ResourceType, StringComparer.Ordinal)
                .ThenBy(binding => binding.Code, StringComparer.Ordinal)
                .Select(binding => new
                {
                    binding.ResourceType,
                    binding.Code,
                    Url = binding.Parameter.Url?.OriginalString,
                })
                .ToArray();

            var indexedDefinitions = bindings
                .Select(binding => binding.ResourceType)
                .Distinct(StringComparer.Ordinal)
                .SelectMany(definitions.GetSearchParameters)
                .Distinct<SearchParameterInfo>(ReferenceEqualityComparer.Instance);
            foreach (SearchParameterInfo composite in indexedDefinitions.Where(p => p.Type == SearchParamType.Composite && (p.IsSupported || p.IsSearchable)))
            {
                if (composite.Component == null || composite.Component.Count == 0)
                {
                    return null;
                }

                foreach (SearchParameterComponentInfo component in composite.Component)
                {
                    if (component.DefinitionUrl == null ||
                        !definitions.TryGetSearchParameter(component.DefinitionUrl.OriginalString, out SearchParameterInfo current) ||
                        current.Type == SearchParamType.Composite ||
                        !ReferenceEquals(component.ResolvedSearchParameter, current))
                    {
                        return null;
                    }
                }
            }

            var snapshot = new
            {
                Definitions = searchParameters
                    .OrderBy(p => p.Url?.OriginalString, StringComparer.Ordinal)
                    .Select(p => new
                    {
                        Url = p.Url?.OriginalString,
                        p.Name,
                        p.Code,
                        p.Type,
                        p.Expression,
                        Base = p.BaseResourceTypes?.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                        Target = p.TargetResourceTypes?.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                        Components = p.Component?.Select(c => new
                        {
                            Url = c.DefinitionUrl?.OriginalString,
                            c.Expression,
                            Resolved = c.ResolvedSearchParameter is { } resolved
                                ? new
                                {
                                    Url = resolved.Url?.OriginalString,
                                    resolved.Name,
                                    resolved.Code,
                                    resolved.Type,
                                    resolved.Expression,
                                    Base = resolved.BaseResourceTypes?.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                                    Target = resolved.TargetResourceTypes?.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                                    resolved.TemporalType,
                                    resolved.SearchParameterStatus,
                                    resolved.IsSearchable,
                                    resolved.IsSupported,
                                    resolved.IsPartiallySupported,
                                    resolved.SortStatus,
                                    resolved.IsSystemDefined,
                                }
                                : null,
                        }).ToArray(),
                        p.TemporalType,
                        p.SearchParameterStatus,
                        p.IsSearchable,
                        p.IsSupported,
                        p.IsPartiallySupported,
                        p.SortStatus,
                        p.IsSystemDefined,
                    })
                    .ToArray(),
                SearchParameterBindings = searchParameterBindings,
                ResourceTypeHashes = resourceTypeHashes.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
            };

            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot)));
        }
    }
}
