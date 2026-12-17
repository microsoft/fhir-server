// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using EnsureThat;
using Ignixa.Abstractions;
using Ignixa.Search.Indexing;
using Ignixa.Search.Indexing.Converters;
using Ignixa.Search.Indexing.SearchValues;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.ValueSets;
using CoreSearchIndexEntry = Microsoft.Health.Fhir.Core.Features.Search.SearchIndexEntry;
using CoreSearchParamInfo = Microsoft.Health.Fhir.Core.Models.SearchParameterInfo;
using CoreValues = Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using IgnixaSearchDef = Ignixa.Search.Definition;
using IgnixaSearchValues = Ignixa.Search.Indexing.SearchValues;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search
{
    /// <summary>
    /// Extracts FHIR search index entries from an Ignixa <see cref="IElement"/> by delegating to
    /// <c>Ignixa.Search</c> and mapping the resulting values to fhir-server's <see cref="CoreSearchIndexEntry"/>.
    /// Scoped to the <c>$import</c> pipeline only.
    /// </summary>
    public sealed class IgnixaElementSearchIndexer : IIgnixaElementSearchIndexer
    {
        private readonly ISupportedSearchParameterDefinitionManager _searchParameterDefinitionManager;
        private readonly ElementSearchIndexer _ignixaSearchIndexer;
        private readonly SearchParameterDefinitionAdapter _definitionAdapter;

        public IgnixaElementSearchIndexer(
            ISupportedSearchParameterDefinitionManager searchParameterDefinitionManager,
            IgnixaSchemaContext schemaContext,
            Core.Features.Search.ICodeSystemResolver codeSystemResolver,
            RequestContextAccessor<IFhirRequestContext> requestContextAccessor,
            ILoggerFactory loggerFactory)
        {
            EnsureArg.IsNotNull(searchParameterDefinitionManager, nameof(searchParameterDefinitionManager));
            EnsureArg.IsNotNull(schemaContext, nameof(schemaContext));
            EnsureArg.IsNotNull(codeSystemResolver, nameof(codeSystemResolver));
            EnsureArg.IsNotNull(loggerFactory, nameof(loggerFactory));

            _searchParameterDefinitionManager = searchParameterDefinitionManager;
            _definitionAdapter = new SearchParameterDefinitionAdapter(searchParameterDefinitionManager);

            var baseUriProvider = new FhirRequestBaseUriProvider(requestContextAccessor);
            var referenceParser = new ReferenceSearchValueParser(schemaContext.Schema, baseUriProvider);
            var elementResolver = new global::Ignixa.Search.Indexing.LightweightReferenceToElementResolver(referenceParser, schemaContext.Schema);

            List<IElementToSearchValueConverter> converters = FhirServerParityConverters.Create(
                schemaContext.Schema,
                referenceParser,
                elementResolver,
                codeSystemResolver);

            _ignixaSearchIndexer = new ElementSearchIndexer(
                new IgnixaSearchDef.SupportedSearchParameterDefinitionManager(_definitionAdapter),
                new FhirElementToSearchValueConverterManager(converters),
                elementResolver,
                loggerFactory.CreateLogger<ElementSearchIndexer>());
        }

        /// <inheritdoc />
        public IReadOnlyCollection<CoreSearchIndexEntry> Extract(IElement resource)
        {
            EnsureArg.IsNotNull(resource, nameof(resource));

            var results = new List<CoreSearchIndexEntry>();
            var seen = new HashSet<CoreSearchIndexEntry>();

            // Ignixa.Search intentionally skips intrinsic parameters (_id, _lastUpdated, _type)
            // because Ignixa reads them from resource row columns. fhir-server expects _id and
            // _lastUpdated in ResourceWrapper.SearchIndices (while skipping _type).
            AddIntrinsicEntries(resource, results, seen);

            IReadOnlyCollection<global::Ignixa.Search.Indexing.SearchIndexEntry> ignixaEntries =
                _ignixaSearchIndexer.Extract(resource);

            foreach (global::Ignixa.Search.Indexing.SearchIndexEntry entry in ignixaEntries)
            {
                CoreSearchParamInfo coreParam = _definitionAdapter.ResolveCoreParameter(entry.SearchParameter);
                if (coreParam == null)
                {
                    continue;
                }

                CoreValues.ISearchValue mappedValue = MapSearchValue(entry.Value, coreParam);
                if (mappedValue != null)
                {
                    var mappedEntry = new CoreSearchIndexEntry(coreParam, mappedValue);
                    if (seen.Add(mappedEntry))
                    {
                        results.Add(mappedEntry);
                    }
                }
            }

            return results;
        }

        private void AddIntrinsicEntries(
            IElement resource,
            List<CoreSearchIndexEntry> results,
            HashSet<CoreSearchIndexEntry> seen)
        {
            IEnumerable<CoreSearchParamInfo> parameters =
                _searchParameterDefinitionManager.GetSearchParameters(resource.InstanceType);

            foreach (CoreSearchParamInfo param in parameters)
            {
                if (string.Equals(param.Code, Core.Features.Search.SearchParameterNames.Id, StringComparison.Ordinal))
                {
                    IReadOnlyList<IElement> idChildren = resource.Children("id");
                    string id = idChildren.Count > 0 ? idChildren[0]?.Value?.ToString() : null;
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        var entry = new CoreSearchIndexEntry(param, new CoreValues.TokenSearchValue(null, id, null));
                        if (seen.Add(entry))
                        {
                            results.Add(entry);
                        }
                    }
                }
                else if (string.Equals(param.Code, Core.Features.Search.SearchParameterNames.LastUpdated, StringComparison.Ordinal))
                {
                    IReadOnlyList<IElement> metaChildren = resource.Children("meta");
                    IElement meta = metaChildren.Count > 0 ? metaChildren[0] : null;
                    IReadOnlyList<IElement> lastUpdatedChildren = meta?.Children("lastUpdated");
                    string lastUpdated = lastUpdatedChildren != null && lastUpdatedChildren.Count > 0
                        ? lastUpdatedChildren[0]?.Value?.ToString()
                        : null;
                    if (!string.IsNullOrWhiteSpace(lastUpdated))
                    {
                        var entry = new CoreSearchIndexEntry(
                            param,
                            new CoreValues.DateTimeSearchValue(PartialDateTime.Parse(lastUpdated)));
                        if (seen.Add(entry))
                        {
                            results.Add(entry);
                        }
                    }
                }
            }
        }

        private static CoreValues.ISearchValue MapSearchValue(
            IgnixaSearchValues.ISearchValue value,
            CoreSearchParamInfo coreParam = null)
        {
            switch (value)
            {
                case IgnixaSearchValues.DateTimeSearchValue dt:
                    return new CoreValues.DateTimeSearchValue(
                        new PartialDateTime(dt.Start),
                        new PartialDateTime(dt.End));

                case IgnixaSearchValues.NumberSearchValue num:
                    return new CoreValues.NumberSearchValue(num.Low, num.High);

                case IgnixaSearchValues.QuantitySearchValue qty:
                    return new CoreValues.QuantitySearchValue(qty.System, qty.Code, qty.Low, qty.High);

                case IgnixaSearchValues.ReferenceSearchValue r:
                    return new CoreValues.ReferenceSearchValue(
                        (CoreValues.ReferenceKind)r.Kind,
                        r.BaseUri,
                        r.ResourceType,
                        r.ResourceId);

                case IgnixaSearchValues.StringSearchValue s:
                    return new CoreValues.StringSearchValue(s.String);

                case IgnixaSearchValues.TokenSearchValue t:
                    return new CoreValues.TokenSearchValue(t.System, t.Code, t.Text);

                case IgnixaSearchValues.OfTypeTokenSearchValue ot:
                    return new CoreValues.TokenSearchValue(ot.TypeSystem, ot.IdentifierValue, null);

                case IgnixaSearchValues.UriSearchValue u:
                    return new CoreValues.UriSearchValue(u.ToString(), u.IsCanonical);

                case IgnixaSearchValues.CompositeIndexSearchValue comp:
                {
                    IReadOnlyList<Core.Models.SearchParameterComponentInfo> declaredComponents = coreParam?.Component;
                    var components = new List<IReadOnlyList<CoreValues.ISearchValue>>(comp.Components.Count);
                    for (int i = 0; i < comp.Components.Count; i++)
                    {
                        SearchParamType? expectedType = declaredComponents != null && i < declaredComponents.Count
                            ? declaredComponents[i].ResolvedSearchParameter?.Type
                            : null;

                        IReadOnlyList<IgnixaSearchValues.ISearchValue> componentList = comp.Components[i];
                        var mappedList = new List<CoreValues.ISearchValue>(componentList.Count);
                        foreach (IgnixaSearchValues.ISearchValue componentValue in componentList)
                        {
                            CoreValues.ISearchValue mapped = MapSearchValue(componentValue);
                            if (mapped != null && (expectedType == null || MatchesDeclaredType(mapped, expectedType.Value)))
                            {
                                mappedList.Add(mapped);
                            }
                        }

                        if (mappedList.Count == 0)
                        {
                            return null;
                        }

                        components.Add(mappedList);
                    }

                    return components.Count > 0 ? new CoreValues.CompositeSearchValue(components) : null;
                }

                default:
                    return null;
            }
        }

        private static bool MatchesDeclaredType(CoreValues.ISearchValue value, SearchParamType expectedType) => expectedType switch
        {
            SearchParamType.Date => value is CoreValues.DateTimeSearchValue,
            SearchParamType.Number => value is CoreValues.NumberSearchValue,
            SearchParamType.Quantity => value is CoreValues.QuantitySearchValue,
            SearchParamType.Reference => value is CoreValues.ReferenceSearchValue,
            SearchParamType.String => value is CoreValues.StringSearchValue,
            SearchParamType.Token => value is CoreValues.TokenSearchValue,
            SearchParamType.Uri => value is CoreValues.UriSearchValue,
            _ => true,
        };

        private sealed class FhirRequestBaseUriProvider : IFhirBaseUriProvider
        {
            private readonly RequestContextAccessor<IFhirRequestContext> _accessor;

            public FhirRequestBaseUriProvider(RequestContextAccessor<IFhirRequestContext> accessor)
            {
                _accessor = accessor;
            }

            public Uri GetBaseUri() => _accessor?.RequestContext?.BaseUri;
        }
    }
}
