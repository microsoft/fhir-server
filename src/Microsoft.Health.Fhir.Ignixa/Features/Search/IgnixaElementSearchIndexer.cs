// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using EnsureThat;
using Ignixa.Abstractions;
using Ignixa.FhirPath.Evaluation;
using Ignixa.Search.Indexing;
using Ignixa.Search.Indexing.Converters;
using Ignixa.Search.Indexing.SearchValues;
using Ignixa.Serialization.SourceNodes;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.ValueSets;
using CoreSearchIndexEntry = Microsoft.Health.Fhir.Core.Features.Search.SearchIndexEntry;
using CoreSearchParamInfo = Microsoft.Health.Fhir.Core.Models.SearchParameterInfo;
using CoreValues = Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using IgnixaSearchDef = Ignixa.Search.Definition;
using IgnixaSearchModels = Ignixa.Search.Models;
using IgnixaSearchValues = Ignixa.Search.Indexing.SearchValues;
using IgnixaValueSets = Ignixa.Specification.ValueSets.Normative;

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
            var ignixaCodeSystemResolver = new FhirServerCodeSystemResolverAdapter(codeSystemResolver);

            List<IElementToSearchValueConverter> converters = CreateConvertersWithFhirServerParity(
                schemaContext.Schema,
                referenceParser,
                elementResolver,
                ignixaCodeSystemResolver);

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

        private static List<IElementToSearchValueConverter> CreateConvertersWithFhirServerParity(
            IFhirSchemaProvider schemaProvider,
            ReferenceSearchValueParser referenceParser,
            global::Ignixa.Search.Indexing.IReferenceToElementResolver elementResolver,
            global::Ignixa.Search.Indexing.ICodeSystemResolver codeSystemResolver)
        {
            var overrides = new Dictionary<Type, IElementToSearchValueConverter>
            {
                [typeof(BooleanToTokenSearchValueConverter)] = new FhirServerBooleanToTokenConverter(),
                [typeof(ContactPointToTokenSearchValueConverter)] = new FhirServerContactPointToTokenConverter(),
                [typeof(QuantityToQuantitySearchValueConverter)] = new FhirServerQuantityToQuantityConverter(),
                [typeof(RangeToQuantitySearchValueConverter)] = new FhirServerRangeToQuantityConverter(),
            };

            object[] argOverrides =
            {
                schemaProvider,
                referenceParser,
                elementResolver,
                codeSystemResolver,
                schemaProvider.Version,
            };

            var converters = new List<IElementToSearchValueConverter>();
            foreach (Type type in typeof(ElementSearchIndexer).Assembly.ExportedTypes)
            {
                if (!typeof(IElementToSearchValueConverter).IsAssignableFrom(type) || type.IsAbstract || type.IsGenericType)
                {
                    continue;
                }

                if (overrides.TryGetValue(type, out IElementToSearchValueConverter custom))
                {
                    converters.Add(custom);
                }
                else
                {
                    converters.Add((IElementToSearchValueConverter)CreateConverterInstance(type, argOverrides));
                }
            }

            return converters;
        }

        private static object CreateConverterInstance(Type type, object[] argOverrides)
        {
            ConstructorInfo constructor = type.GetConstructors().OrderBy(c => c.GetParameters().Length).First();
            ParameterInfo[] parameters = constructor.GetParameters();
            var args = new object[parameters.Length];

            for (int i = 0; i < parameters.Length; i++)
            {
                Type paramType = parameters[i].ParameterType;
                object match = argOverrides.FirstOrDefault(a => paramType.IsAssignableFrom(a.GetType()));
                args[i] = match ?? CreateConverterInstance(paramType, argOverrides);
            }

            return Activator.CreateInstance(type, args);
        }

        private sealed class FhirServerCodeSystemResolverAdapter : global::Ignixa.Search.Indexing.ICodeSystemResolver
        {
            private readonly Core.Features.Search.ICodeSystemResolver _inner;

            public FhirServerCodeSystemResolverAdapter(Core.Features.Search.ICodeSystemResolver inner)
            {
                _inner = inner;
            }

            public string ResolveSystem(string shortPath) => _inner.ResolveSystem(shortPath);
        }

        private sealed class FhirServerBooleanToTokenConverter : FhirElementToSearchValueConverter<IgnixaSearchValues.TokenSearchValue>
        {
            private const string SpecialValuesSystem = "http://hl7.org/fhir/special-values";

            public FhirServerBooleanToTokenConverter()
                : base("boolean", "System.Boolean")
            {
            }

            protected override IEnumerable<IgnixaSearchValues.ISearchValue> Convert(IElement value)
            {
                object raw = value?.Value;
                if (raw is bool b)
                {
                    yield return new IgnixaSearchValues.TokenSearchValue(SpecialValuesSystem, b ? "true" : "false", null);
                }
                else if (raw is string s && bool.TryParse(s, out bool parsed))
                {
                    yield return new IgnixaSearchValues.TokenSearchValue(SpecialValuesSystem, parsed ? "true" : "false", null);
                }
            }
        }

        private sealed class FhirServerContactPointToTokenConverter : FhirElementToSearchValueConverter<IgnixaSearchValues.TokenSearchValue>
        {
            public FhirServerContactPointToTokenConverter()
                : base("ContactPoint")
            {
            }

            protected override IEnumerable<IgnixaSearchValues.ISearchValue> Convert(IElement value)
            {
                string contactValue = value.Scalar("value") as string;
                if (string.IsNullOrWhiteSpace(contactValue))
                {
                    yield break;
                }

                string use = value.Scalar("use") as string;
                yield return new IgnixaSearchValues.TokenSearchValue(use, contactValue, null);
            }
        }

        private sealed class FhirServerQuantityToQuantityConverter : FhirElementToSearchValueConverter<IgnixaSearchValues.QuantitySearchValue>
        {
            public FhirServerQuantityToQuantityConverter()
                : base("Quantity", "System.Quantity")
            {
            }

            protected override IEnumerable<IgnixaSearchValues.ISearchValue> Convert(IElement value)
            {
                decimal? decimalValue = (decimal?)value.Scalar("value");
                if (!decimalValue.HasValue)
                {
                    yield break;
                }

                string system = value.Scalar("system")?.ToString();
                string code = value.Scalar("code")?.ToString();
                yield return new IgnixaSearchValues.QuantitySearchValue(system, code, decimalValue.Value);
            }
        }

        private sealed class FhirServerRangeToQuantityConverter : FhirElementToSearchValueConverter<IgnixaSearchValues.QuantitySearchValue>
        {
            public FhirServerRangeToQuantityConverter()
                : base("Range")
            {
            }

            protected override IEnumerable<IgnixaSearchValues.ISearchValue> Convert(IElement value)
            {
                IReadOnlyList<IElement> highChildren = value.Children("high");
                IReadOnlyList<IElement> lowChildren = value.Children("low");
                IElement highValue = highChildren.Count > 0 ? highChildren[0] : null;
                IElement lowValue = lowChildren.Count > 0 ? lowChildren[0] : null;
                decimal? low = lowValue != null ? (decimal?)lowValue.Scalar("value") : null;
                decimal? high = highValue != null ? (decimal?)highValue.Scalar("value") : null;

                if (!low.HasValue && !high.HasValue)
                {
                    yield break;
                }

                IElement representative = low.HasValue ? lowValue : highValue;
                string system = representative.Scalar("system") as string;
                string code = representative.Scalar("code") as string;
                yield return new IgnixaSearchValues.QuantitySearchValue(system, code, low, high);
            }
        }

        private sealed class FhirRequestBaseUriProvider : IFhirBaseUriProvider
        {
            private readonly RequestContextAccessor<IFhirRequestContext> _accessor;

            public FhirRequestBaseUriProvider(RequestContextAccessor<IFhirRequestContext> accessor)
            {
                _accessor = accessor;
            }

            public Uri GetBaseUri() => _accessor?.RequestContext?.BaseUri;
        }

        private sealed class SearchParameterDefinitionAdapter : IgnixaSearchDef.ISearchParameterDefinitionManager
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
}
