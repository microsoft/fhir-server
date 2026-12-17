// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.ValueSets;
using CoreSearchParamInfo = Microsoft.Health.Fhir.Core.Models.SearchParameterInfo;
using IgnixaSearchDef = Ignixa.Search.Definition;
using IgnixaSearchModels = Ignixa.Search.Models;
using IgnixaValueSets = Ignixa.Specification.ValueSets.Normative;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search
{
    /// <summary>
    /// Adapts fhir-server's <see cref="ISupportedSearchParameterDefinitionManager"/> to
    /// <c>Ignixa.Search</c>'s <see cref="IgnixaSearchDef.ISearchParameterDefinitionManager"/>.
    /// </summary>
    internal sealed class SearchParameterDefinitionAdapter : IgnixaSearchDef.ISearchParameterDefinitionManager
    {
        private readonly ISupportedSearchParameterDefinitionManager _inner;

        // Use reference identity via ConditionalWeakTable so updated/reloaded custom
        // SearchParameterInfo instances with the same URL are never masked by stale entries
        // and deleted definitions are eligible for GC.
        private readonly ConditionalWeakTable<CoreSearchParamInfo, IgnixaSearchModels.SearchParameterInfo> _toIgnixa = new();
        private readonly ConditionalWeakTable<IgnixaSearchModels.SearchParameterInfo, CoreSearchParamInfo> _toCore = new();

        public SearchParameterDefinitionAdapter(ISupportedSearchParameterDefinitionManager inner)
        {
            _inner = inner;
        }

        public IEnumerable<IgnixaSearchModels.SearchParameterInfo> AllSearchParameters =>
            _inner.GetSearchParametersRequiringReindexing().Select(Convert);

        public IReadOnlyDictionary<string, string> SearchParameterHashMap =>
            new Dictionary<string, string>();

        public CoreSearchParamInfo ResolveCoreParameter(IgnixaSearchModels.SearchParameterInfo ignixaParam)
        {
            return ignixaParam != null && _toCore.TryGetValue(ignixaParam, out CoreSearchParamInfo core)
                ? core
                : null;
        }

        public IEnumerable<IgnixaSearchModels.SearchParameterInfo> GetSearchParameters(string resourceType)
        {
            foreach (CoreSearchParamInfo param in _inner.GetSearchParameters(resourceType))
            {
                yield return Convert(param);
            }
        }

        public bool TryGetSearchParameters(string resourceType, out IEnumerable<IgnixaSearchModels.SearchParameterInfo> searchParameters)
        {
            IEnumerable<CoreSearchParamInfo> coreParams;
            try
            {
                coreParams = _inner.GetSearchParameters(resourceType);
            }
            catch (ResourceNotSupportedException)
            {
                searchParameters = Enumerable.Empty<IgnixaSearchModels.SearchParameterInfo>();
                return false;
            }

            searchParameters = coreParams.Select(Convert).ToList();
            return true;
        }

        public IgnixaSearchModels.SearchParameterInfo GetSearchParameter(string resourceType, string name)
        {
            if (TryGetSearchParameter(resourceType, name, out IgnixaSearchModels.SearchParameterInfo param))
            {
                return param;
            }

            throw new KeyNotFoundException($"Search parameter '{name}' for resource type '{resourceType}' was not found.");
        }

        public bool TryGetSearchParameter(string resourceType, string name, out IgnixaSearchModels.SearchParameterInfo value)
        {
            foreach (CoreSearchParamInfo param in _inner.GetSearchParameters(resourceType))
            {
                if (string.Equals(param.Code, name, StringComparison.Ordinal))
                {
                    value = Convert(param);
                    return true;
                }
            }

            value = null;
            return false;
        }

        public IgnixaSearchModels.SearchParameterInfo GetSearchParameter(Uri definitionUri)
        {
            if (TryGetSearchParameter(definitionUri, out IgnixaSearchModels.SearchParameterInfo param))
            {
                return param;
            }

            throw new KeyNotFoundException($"Search parameter '{definitionUri}' was not found.");
        }

        public bool TryGetSearchParameter(Uri definitionUri, out IgnixaSearchModels.SearchParameterInfo value)
        {
            foreach (KeyValuePair<CoreSearchParamInfo, IgnixaSearchModels.SearchParameterInfo> pair in _toIgnixa)
            {
                if (pair.Key.Url == definitionUri)
                {
                    value = pair.Value;
                    return true;
                }
            }

            value = null;
            return false;
        }

        public string GetSearchParameterHashForResourceType(string resourceType) => string.Empty;

        public void UpdateSearchParameterHashMap(Dictionary<string, string> updatedSearchParamMap)
        {
        }

        public void AddNewSearchParameters(IReadOnlyCollection<IElement> searchParameters, bool calculateHash = true)
            => throw new NotSupportedException("Dynamic search parameter registration is managed by fhir-server.");

        public void DeleteSearchParameter(string url, bool calculateHash = true)
            => throw new NotSupportedException("Dynamic search parameter deletion is managed by fhir-server.");

        private IgnixaSearchModels.SearchParameterInfo Convert(CoreSearchParamInfo core)
        {
            return _toIgnixa.GetValue(core, c =>
            {
                IReadOnlyList<IgnixaSearchModels.SearchParameterComponentInfo> components = null;
                if (c.Component != null && c.Component.Count > 0)
                {
                    var list = new List<IgnixaSearchModels.SearchParameterComponentInfo>(c.Component.Count);
                    foreach (Core.Models.SearchParameterComponentInfo comp in c.Component)
                    {
                        var ignixaComp = new IgnixaSearchModels.SearchParameterComponentInfo(comp.DefinitionUrl, comp.Expression);
                        if (comp.ResolvedSearchParameter != null)
                        {
                            ignixaComp.ResolvedSearchParameter = Convert(comp.ResolvedSearchParameter);
                        }

                        list.Add(ignixaComp);
                    }

                    components = list;
                }

                var ignixa = new IgnixaSearchModels.SearchParameterInfo(
                    name: c.Name,
                    code: c.Code,
                    searchParamType: MapSearchParamType(c.Type),
                    url: c.Url,
                    components: components,
                    expression: c.Expression,
                    targetResourceTypes: c.TargetResourceTypes,
                    baseResourceTypes: c.BaseResourceTypes,
                    description: c.Description)
                {
                    IsSupported = c.IsSupported,
                    IsSearchable = c.IsSearchable,
                };

                _toCore.AddOrUpdate(ignixa, c);
                return ignixa;
            });
        }

        private static IgnixaValueSets.SearchParamType MapSearchParamType(SearchParamType type) => type switch
        {
            SearchParamType.Number => IgnixaValueSets.SearchParamType.Number,
            SearchParamType.Date => IgnixaValueSets.SearchParamType.Date,
            SearchParamType.String => IgnixaValueSets.SearchParamType.String,
            SearchParamType.Token => IgnixaValueSets.SearchParamType.Token,
            SearchParamType.Reference => IgnixaValueSets.SearchParamType.Reference,
            SearchParamType.Composite => IgnixaValueSets.SearchParamType.Composite,
            SearchParamType.Quantity => IgnixaValueSets.SearchParamType.Quantity,
            SearchParamType.Uri => IgnixaValueSets.SearchParamType.Uri,
            SearchParamType.Special => IgnixaValueSets.SearchParamType.Special,
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
        };
    }
}
