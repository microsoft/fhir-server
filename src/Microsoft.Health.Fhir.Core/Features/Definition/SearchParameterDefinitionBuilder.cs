// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using EnsureThat;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.Utility;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Data;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers;
using Microsoft.Health.Fhir.Core.Features.FhirPath;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Core.Features.Definition
{
    internal static class SearchParameterDefinitionBuilder
    {
        // Keep model-specific inheritance separate per IModelInfoProvider without retaining short-lived providers.
        private static readonly ConditionalWeakTable<IModelInfoProvider, ConcurrentDictionary<string, string>> _baseTypeCache = new();

        private static readonly HashSet<Uri> _missingExpressionsInR5 = new HashSet<Uri>
        {
            new("http://hl7.org/fhir/SearchParameter/EvidenceVariable-topic"),
            new("http://hl7.org/fhir/SearchParameter/ImagingStudy-reason"),
            new("http://hl7.org/fhir/SearchParameter/Medication-form"),
            new("http://hl7.org/fhir/SearchParameter/MedicationKnowledge-packaging-cost"),
            new("http://hl7.org/fhir/SearchParameter/MedicationKnowledge-packaging-cost-concept"),
            new("http://hl7.org/fhir/SearchParameter/Subscription-payload"),
            new("http://hl7.org/fhir/SearchParameter/Subscription-type"),
            new("http://hl7.org/fhir/SearchParameter/Subscription-url"),
            new("http://hl7.org/fhir/SearchParameter/TestScript-scope-artifact-conformance"),
            new("http://hl7.org/fhir/SearchParameter/TestScript-scope-artifact-phase"),
        };

        internal static void Build(
            IReadOnlyCollection<ITypedElement> searchParameters,
            ConcurrentDictionary<string, SearchParameterInfo> uriDictionary,
            ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> resourceTypeDictionary,
            IModelInfoProvider modelInfoProvider,
            ISearchParameterComparer<SearchParameterInfo> searchParameterComparer,
            ILogger logger,
            bool isSystemDefined = false,
            bool enableTemporalClassification = false)
        {
            EnsureArg.IsNotNull(searchParameters, nameof(searchParameters));
            EnsureArg.IsNotNull(uriDictionary, nameof(uriDictionary));
            EnsureArg.IsNotNull(resourceTypeDictionary, nameof(resourceTypeDictionary));
            EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider));
            EnsureArg.IsNotNull(searchParameterComparer, nameof(searchParameterComparer));
            EnsureArg.IsNotNull(logger, nameof(logger));

            ILookup<string, SearchParameterInfo> searchParametersLookup = ValidateAndGetFlattenedList(
                searchParameters,
                uriDictionary,
                modelInfoProvider,
                isSystemDefined,
                enableTemporalClassification,
                logger).ToLookup(
                    entry => entry.ResourceType,
                    entry => entry.SearchParameter);

            // Reuse inherited definitions within this Build() call only. Later calls can add custom definitions,
            // whereas _baseTypeCache stores immutable type-name hierarchy per IModelInfoProvider.
            var definitionsBuiltInThisCall = new Dictionary<string, HashSet<SearchParameterInfo>>(StringComparer.Ordinal);

            // Build the inheritance. For example, the _id search parameter is on Resource
            // and should be available to all resources that inherit Resource.
            foreach (string resourceType in modelInfoProvider.GetResourceTypeNames())
            {
                // Recursively build the search parameter definitions. For example,
                // Appointment inherits from DomainResource, which inherits from Resource
                // and therefore Appointment should include all search parameters DomainResource and Resource supports.
                BuildSearchParameterDefinition(
                    searchParametersLookup,
                    resourceType,
                    resourceTypeDictionary,
                    uriDictionary,
                    modelInfoProvider,
                    searchParameterComparer,
                    logger,
                    definitionsBuiltInThisCall);
            }
        }

        private static bool ShouldExcludeEntry(string resourceType, string searchParameterName, IModelInfoProvider modelInfoProvider)
        {
            return (resourceType == KnownResourceTypes.DomainResource && searchParameterName == "_text") ||
                   (resourceType == KnownResourceTypes.Resource && searchParameterName == "_text") ||
                   (resourceType == KnownResourceTypes.Resource && searchParameterName == "_content") ||
                   (resourceType == KnownResourceTypes.Resource && searchParameterName == "_query") ||
                   (resourceType == KnownResourceTypes.Resource && searchParameterName == "_list") ||
                   (resourceType == KnownResourceTypes.Resource && searchParameterName == "_has") ||
                   (resourceType == KnownResourceTypes.Resource && searchParameterName == "_filter") ||
                   (resourceType == KnownResourceTypes.Resource && searchParameterName == "_type") ||
                   ShouldExcludeEntryStu3(resourceType, searchParameterName, modelInfoProvider);
        }

        private static bool ShouldExcludeEntryStu3(string resourceType, string searchParameterName, IModelInfoProvider modelInfoProvider)
        {
            return modelInfoProvider.Version == FhirSpecification.Stu3 &&
                   resourceType == "DataElement" && (searchParameterName == "objectClass" || searchParameterName == "objectClassProperty");
        }

        internal static BundleWrapper ReadEmbeddedSearchParameters(
            string embeddedResourceName,
            IModelInfoProvider modelInfoProvider,
            string embeddedResourceNamespace = null,
            Assembly assembly = null)
        {
            using Stream stream = modelInfoProvider.OpenVersionedFileStream(embeddedResourceName, embeddedResourceNamespace, assembly);

            using var reader = new StreamReader(stream);
            var data = reader.ReadToEnd();
            var rawResource = new RawResource(data, FhirResourceFormat.Json, true);

            return new BundleWrapper(modelInfoProvider.ToTypedElement(rawResource));
        }

        private static SearchParameterInfo GetOrCreateSearchParameterInfo(
            SearchParameterWrapper searchParameter,
            ConcurrentDictionary<string, SearchParameterInfo> uriDictionary,
            IModelInfoProvider modelInfoProvider,
            bool classifyTemporalType)
        {
            return uriDictionary.GetOrAdd(
                searchParameter.Url,
                _ => classifyTemporalType
                    ? new SearchParameterInfo(searchParameter, modelInfoProvider)
                    : new SearchParameterInfo(searchParameter));
        }

        private static List<(string ResourceType, SearchParameterInfo SearchParameter)> ValidateAndGetFlattenedList(
            IReadOnlyCollection<ITypedElement> searchParamCollection,
            ConcurrentDictionary<string, SearchParameterInfo> uriDictionary,
            IModelInfoProvider modelInfoProvider,
            bool isSystemDefined,
            bool enableTemporalClassification,
            ILogger logger)
        {
            bool classifyTemporalType = isSystemDefined && enableTemporalClassification;
            var issues = new List<OperationOutcomeIssue>();
            var searchParameters = searchParamCollection.Select((x, entryIndex) =>
            {
                try
                {
                    return new SearchParameterWrapper(x);
                }
                catch (ArgumentException)
                {
                    AddIssue(Core.Resources.SearchParameterDefinitionInvalidResource, entryIndex);
                    return null;
                }
            }).ToList();

            // Do the first pass to make sure all resources are SearchParameter.
            for (int entryIndex = 0; entryIndex < searchParameters.Count; entryIndex++)
            {
                SearchParameterWrapper searchParameter = searchParameters[entryIndex];

                if (searchParameter == null)
                {
                    continue;
                }

                try
                {
                    SearchParameterInfo searchParameterInfo = GetOrCreateSearchParameterInfo(searchParameter, uriDictionary, modelInfoProvider, classifyTemporalType);

                    // Mark spec-defined search parameters as system-defined.
                    // Once marked, this should remain true across subsequent Build calls.
                    bool wasSystemDefined = searchParameterInfo.IsSystemDefined;
                    searchParameterInfo.IsSystemDefined |= isSystemDefined;

                    if (!wasSystemDefined && searchParameterInfo.IsSystemDefined)
                    {
                        logger.LogDebug(
                            "SearchParameter IsSystemDefined enabled: Url={Url}, Code={Code}, BuildIsSystemDefined={BuildIsSystemDefined}",
                            searchParameterInfo.Url?.OriginalString,
                            searchParameterInfo.Code,
                            isSystemDefined);
                    }
                    else if (wasSystemDefined && !isSystemDefined)
                    {
                        logger.LogWarning(
                            "SearchParameter IsSystemDefined downgrade ignored: Url={Url}, Code={Code}, BuildIsSystemDefined={BuildIsSystemDefined}",
                            searchParameterInfo.Url?.OriginalString,
                            searchParameterInfo.Code,
                            isSystemDefined);
                    }

                    if (searchParameterInfo.Code == "_profile" && searchParameterInfo.Type == SearchParamType.Reference)
                    {
                        // _profile can't be handled as a reference since it points to an external permalink
                        searchParameterInfo.Type = SearchParamType.Uri;
                    }
                }
                catch (FormatException)
                {
                    AddIssue(Core.Resources.SearchParameterDefinitionInvalidDefinitionUri, entryIndex);
                    continue;
                }
                catch (ArgumentException)
                {
                    AddIssue(Core.Resources.SearchParameterDefinitionDuplicatedEntry, searchParameter.Url);
                    continue;
                }
            }

            EnsureNoIssues();

            SearchParameterInfo.ResourceTypeSearchParameter.IsSystemDefined = true;

            var validatedSearchParameters = new List<(string ResourceType, SearchParameterInfo SearchParameter)>
            {
                // _type is currently missing from the search params definition bundle, so we inject it in here.
                (KnownResourceTypes.Resource, SearchParameterInfo.ResourceTypeSearchParameter),
            };

            // _type is a system-defined parameter baked into the FHIR specification.
            // It must always be marked as such so that SearchParameterStatusManager never sets
            // IsSearchable = false on it (which causes SearchParameterNotSupportedException
            // in background tasks that lack an HTTP request context).
            // Note: Build() is called multiple times — once with isSystemDefined=true for the
            // spec bundle, and again with isSystemDefined=false for custom/user SearchParameters.
            // We unconditionally set true here because _type is always system-defined regardless
            // of which call site invokes Build().
            SearchParameterInfo.ResourceTypeSearchParameter.IsSystemDefined = true;

            // Unconditionally register the static ResourceTypeSearchParameter in uriDictionary.
            // The R4B/R5 bundles include a _type entry whose parsed type may differ from the
            // authoritative static definition (Token). Overwriting ensures the Token-typed
            // definition is always the single source of truth.
            string resourceTypeUrl = SearchParameterInfo.ResourceTypeSearchParameter.Url?.OriginalString;
            if (!string.IsNullOrWhiteSpace(resourceTypeUrl))
            {
                uriDictionary[resourceTypeUrl] = SearchParameterInfo.ResourceTypeSearchParameter;
            }

            // Do the second pass to make sure the definition is valid.
            foreach (var searchParameter in searchParameters)
            {
                if (searchParameter == null)
                {
                    continue;
                }

                // If this is a composite search parameter, then make sure components are defined.
                if (string.Equals(searchParameter.Type, SearchParamType.Composite.GetLiteral(), StringComparison.OrdinalIgnoreCase))
                {
                    if (modelInfoProvider.Version == FhirSpecification.R5 && _missingExpressionsInR5.Contains(new Uri(searchParameter.Url)))
                    {
                        continue;
                    }

                    var composites = searchParameter.Component;
                    if (composites.Count == 0)
                    {
                        AddIssue(Core.Resources.SearchParameterDefinitionInvalidComponent, searchParameter.Url);
                        continue;
                    }

                    SearchParameterInfo compositeSearchParameter = GetOrCreateSearchParameterInfo(searchParameter, uriDictionary, modelInfoProvider, classifyTemporalType);

                    for (int componentIndex = 0; componentIndex < composites.Count; componentIndex++)
                    {
                        ITypedElement component = composites[componentIndex];
                        var definitionUrl = GetComponentDefinition(component);

                        if (definitionUrl == null ||
                            !uriDictionary.TryGetValue(definitionUrl, out SearchParameterInfo componentSearchParameter))
                        {
                            AddIssue(
                                Core.Resources.SearchParameterDefinitionInvalidComponentReference,
                                searchParameter.Url,
                                componentIndex);
                            continue;
                        }

                        if (componentSearchParameter.Type == SearchParamType.Composite)
                        {
                            AddIssue(
                                Core.Resources.SearchParameterDefinitionComponentReferenceCannotBeComposite,
                                searchParameter.Url,
                                componentIndex);
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(component.Scalar("expression")?.ToString()))
                        {
                            AddIssue(
                                Core.Resources.SearchParameterDefinitionInvalidComponentExpression,
                                searchParameter.Url,
                                componentIndex);
                            continue;
                        }

                        compositeSearchParameter.Component[componentIndex].ResolvedSearchParameter = componentSearchParameter;
                    }
                }

                // Make sure the base is defined.
                IReadOnlyList<string> bases = searchParameter.Base;
                if (bases.Count == 0)
                {
                    AddIssue(Core.Resources.SearchParameterDefinitionBaseNotDefined, searchParameter.Url);
                    continue;
                }

                for (int baseElementIndex = 0; baseElementIndex < bases.Count; baseElementIndex++)
                {
                    var code = bases[baseElementIndex];

                    string baseResourceType = code;

                    // Make sure the expression is not empty unless they are known to have empty expression.
                    // These are special search parameters that searches across all properties and needs to be handled specially.
                    if (ShouldExcludeEntry(baseResourceType, searchParameter.Name, modelInfoProvider)
                    || (modelInfoProvider.Version == FhirSpecification.R5 && _missingExpressionsInR5.Contains(new Uri(searchParameter.Url))))
                    {
                        continue;
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(searchParameter.Expression))
                        {
                            AddIssue(Core.Resources.SearchParameterDefinitionInvalidExpression, searchParameter.Url);
                            continue;
                        }
                    }

                    validatedSearchParameters.Add((baseResourceType, GetOrCreateSearchParameterInfo(searchParameter, uriDictionary, modelInfoProvider, classifyTemporalType)));
                }
            }

            EnsureNoIssues();

            return validatedSearchParameters;

            void AddIssue(string format, params object[] args)
            {
                issues.Add(new OperationOutcomeIssue(
                    OperationOutcomeConstants.IssueSeverity.Fatal,
                    OperationOutcomeConstants.IssueType.Invalid,
                    string.Format(CultureInfo.InvariantCulture, format, args)));
            }

            void EnsureNoIssues()
            {
                if (issues.Count != 0)
                {
                    throw new InvalidDefinitionException(
                        Core.Resources.SearchParameterDefinitionContainsInvalidEntry,
                        issues.ToArray());
                }
            }
        }

        private static HashSet<SearchParameterInfo> BuildSearchParameterDefinition(
            ILookup<string, SearchParameterInfo> searchParametersLookup,
            string resourceType,
            ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> resourceTypeDictionary,
            ConcurrentDictionary<string, SearchParameterInfo> uriDictionary,
            IModelInfoProvider modelInfoProvider,
            ISearchParameterComparer<SearchParameterInfo> searchParameterComparer,
            ILogger logger,
            Dictionary<string, HashSet<SearchParameterInfo>> definitionsBuiltInThisCall)
        {
            if (definitionsBuiltInThisCall.TryGetValue(resourceType, out HashSet<SearchParameterInfo> alreadyBuilt))
            {
                return alreadyBuilt;
            }

            HashSet<SearchParameterInfo> results;
            if (resourceTypeDictionary.TryGetValue(resourceType, out ConcurrentDictionary<string, ConcurrentQueue<string>> cachedSearchParameters))
            {
                results = new HashSet<SearchParameterInfo>(
                    cachedSearchParameters.Values
                        .SelectMany(x => x)
                        .Where(uri => uriDictionary.TryGetValue(uri, out _))
                        .Select(uri => uriDictionary[uri]));
            }
            else
            {
                results = new HashSet<SearchParameterInfo>();
            }

            string baseType = GetBaseTypeName(modelInfoProvider, resourceType);

            if (baseType != null && !string.Equals(KnownResourceTypes.Base, baseType, StringComparison.OrdinalIgnoreCase))
            {
                HashSet<SearchParameterInfo> baseResults = BuildSearchParameterDefinition(
                    searchParametersLookup,
                    baseType,
                    resourceTypeDictionary,
                    uriDictionary,
                    modelInfoProvider,
                    searchParameterComparer,
                    logger,
                    definitionsBuiltInThisCall);
                results.UnionWith(baseResults);
            }

            results.UnionWith(searchParametersLookup[resourceType]);

            var searchParameterDictionary = new ConcurrentDictionary<string, ConcurrentQueue<string>>();
            foreach (SearchParameterInfo searchParam in results)
            {
                string searchParamUrl = searchParam?.Url?.OriginalString;
                if (string.IsNullOrWhiteSpace(searchParamUrl))
                {
                    logger.LogError(
                        "Search parameter has no URL. ResourceType={ResourceType}, Code={Code}, Type={Type}",
                        resourceType,
                        searchParam?.Code,
                        searchParam?.Type);

                    throw new InvalidOperationException(
                        $"Search parameter '{searchParam?.Code ?? "<null>"}' on resource type '{resourceType}' has no URL.");
                }

                searchParameterDictionary.AddOrUpdate(
                    searchParam.Code,
                    _ => new ConcurrentQueue<string>(new[] { searchParamUrl }),
                    (_, existing) =>
                    {
                        var isBaseTypeSearchParameter = searchParam.IsBaseTypeSearchParameter();
                        if (existing.TryPeek(out var existingUrl) &&
                            !string.IsNullOrWhiteSpace(existingUrl) &&
                            uriDictionary.TryGetValue(existingUrl, out var sp) &&
                            sp != null)
                        {
                            if (searchParam.Type != sp.Type)
                            {
                                logger.LogWarning("The types of the incoming and existing search parameter are different.");
                                return existing;
                            }

                            isBaseTypeSearchParameter |= sp.IsBaseTypeSearchParameter();
                            if (searchParameterComparer.CompareExpression(searchParam.Expression, sp.Expression, isBaseTypeSearchParameter) == int.MinValue)
                            {
                                logger.LogWarning("The expressions of the incoming and existing search parameter are different.");
                                return existing;
                            }

                            if (searchParam.Type == SearchParamType.Composite)
                            {
                                var incomingComponent = searchParam.Component?.Select<SearchParameterComponentInfo, (string, string)>(x => new(x.DefinitionUrl.OriginalString, x.Expression)).ToList() ?? new List<(string, string)>();
                                var existingComponent = sp.Component?.Select<SearchParameterComponentInfo, (string, string)>(x => new(x.DefinitionUrl.OriginalString, x.Expression)).ToList() ?? new List<(string, string)>();
                                if (searchParameterComparer.CompareComponent(incomingComponent, existingComponent) != 0)
                                {
                                    logger.LogWarning("The components of the incoming and existing search parameter are different.");
                                    return existing;
                                }
                            }
                        }

                        var existingUrls = existing
                            .Where(url =>
                            {
                                if (string.IsNullOrWhiteSpace(url))
                                {
                                    return false;
                                }

                                return uriDictionary.TryGetValue(url, out SearchParameterInfo _);
                            })
                            .ToList();

                        var list = existingUrls
                            .Select(url => uriDictionary[url])
                            .ToList();

                        if (!existingUrls.Contains(searchParamUrl, StringComparer.Ordinal))
                        {
                            list.Add(searchParam);
                        }

                        if (isBaseTypeSearchParameter)
                        {
                            list.Sort((x, y) => searchParameterComparer.CompareExpression(x.Expression, y.Expression, isBaseTypeSearchParameter));
                        }
                        else
                        {
                            list.Sort((x, y) => searchParameterComparer.CompareExpression(y.Expression, x.Expression));
                        }

                        return new ConcurrentQueue<string>(
                            list.Select(sp => sp.Url?.OriginalString)
                                .Where(url => !string.IsNullOrWhiteSpace(url)));
                    });
            }

            if (!resourceTypeDictionary.TryAdd(resourceType, searchParameterDictionary))
            {
                resourceTypeDictionary[resourceType] = searchParameterDictionary;
            }

            definitionsBuiltInThisCall[resourceType] = results;

            return results;
        }

        private static string GetBaseTypeName(IModelInfoProvider modelInfoProvider, string resourceType)
        {
            ConcurrentDictionary<string, string> cache = _baseTypeCache.GetOrCreateValue(modelInfoProvider);
            return cache.GetOrAdd(
                resourceType,
                static (rt, provider) =>
                {
                    Type type = provider.GetTypeForFhirType(rt);

                    Debug.Assert(type != null, $"The type for {rt} should not be null.");

                    return provider.GetFhirTypeNameForType(type.BaseType);
                },
                modelInfoProvider);
        }

        private static string GetComponentDefinition(ITypedElement component)
        {
            // In Stu3 the Url is under 'definition.reference'
            return component.Scalar("definition.reference")?.ToString() ??
                   component.Scalar("definition")?.ToString();
        }
    }
}
