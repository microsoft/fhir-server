// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Ignixa.Abstractions;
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
    /// <c>Ignixa.Search</c>'s <see cref="IgnixaSearchDef.ISupportedSearchParameterDefinitionManager"/>.
    /// </summary>
    internal sealed class SearchParameterDefinitionAdapter : IgnixaSearchDef.ISupportedSearchParameterDefinitionManager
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

        IEnumerable<IgnixaSearchModels.SearchParameterInfo> IgnixaSearchDef.ISearchParameterDefinitionManager.AllSearchParameters
            => throw new NotSupportedException("Only GetSearchParameters(resourceType) is used by ElementSearchIndexer.");

        IReadOnlyDictionary<string, string> IgnixaSearchDef.ISearchParameterDefinitionManager.SearchParameterHashMap
            => throw new NotSupportedException("Only GetSearchParameters(resourceType) is used by ElementSearchIndexer.");

        public CoreSearchParamInfo ResolveCoreParameter(IgnixaSearchModels.SearchParameterInfo ignixaParam)
        {
            return ignixaParam != null && _toCore.TryGetValue(ignixaParam, out CoreSearchParamInfo core)
                ? core
                : null;
        }

        public IEnumerable<IgnixaSearchModels.SearchParameterInfo> GetSearchParameters(string resourceType)
            => _inner.GetSearchParameters(resourceType).Select(Convert).Where(p => p.IsSupported);

        IEnumerable<IgnixaSearchModels.SearchParameterInfo> IgnixaSearchDef.ISupportedSearchParameterDefinitionManager.GetSearchParametersRequiringReindexing()
            => throw new NotSupportedException("Only GetSearchParameters(resourceType) is used by ElementSearchIndexer.");

        bool IgnixaSearchDef.ISearchParameterDefinitionManager.TryGetSearchParameters(string resourceType, out IEnumerable<IgnixaSearchModels.SearchParameterInfo> searchParameters)
            => throw new NotSupportedException("Only GetSearchParameters(resourceType) is used by ElementSearchIndexer.");

        IgnixaSearchModels.SearchParameterInfo IgnixaSearchDef.ISearchParameterDefinitionManager.GetSearchParameter(string resourceType, string name)
            => throw new NotSupportedException("Only GetSearchParameters(resourceType) is used by ElementSearchIndexer.");

        bool IgnixaSearchDef.ISearchParameterDefinitionManager.TryGetSearchParameter(string resourceType, string name, out IgnixaSearchModels.SearchParameterInfo value)
            => throw new NotSupportedException("Only GetSearchParameters(resourceType) is used by ElementSearchIndexer.");

        IgnixaSearchModels.SearchParameterInfo IgnixaSearchDef.ISearchParameterDefinitionManager.GetSearchParameter(Uri definitionUri)
            => throw new NotSupportedException("Only GetSearchParameters(resourceType) is used by ElementSearchIndexer.");

        bool IgnixaSearchDef.ISearchParameterDefinitionManager.TryGetSearchParameter(Uri definitionUri, out IgnixaSearchModels.SearchParameterInfo value)
            => throw new NotSupportedException("Only GetSearchParameters(resourceType) is used by ElementSearchIndexer.");

        string IgnixaSearchDef.ISearchParameterDefinitionManager.GetSearchParameterHashForResourceType(string resourceType)
            => throw new NotSupportedException("Only GetSearchParameters(resourceType) is used by ElementSearchIndexer.");

        void IgnixaSearchDef.ISearchParameterDefinitionManager.UpdateSearchParameterHashMap(Dictionary<string, string> updatedSearchParamMap)
            => throw new NotSupportedException("Only GetSearchParameters(resourceType) is used by ElementSearchIndexer.");

        void IgnixaSearchDef.ISearchParameterDefinitionManager.AddNewSearchParameters(IReadOnlyCollection<IElement> searchParameters, bool calculateHash)
            => throw new NotSupportedException("Dynamic search parameter registration is managed by fhir-server.");

        void IgnixaSearchDef.ISearchParameterDefinitionManager.DeleteSearchParameter(string url, bool calculateHash)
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
