// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using EnsureThat;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.Utility;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Data;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Core.Features.Definition
{
    internal static class SearchParameterDefinitionBuilder
    {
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

            SearchParameterDefinitionBuildSession session = CreateSession(uriDictionary, resourceTypeDictionary, modelInfoProvider, searchParameterComparer, logger);
            session.Apply(searchParameters, isSystemDefined, enableTemporalClassification);
            session.Publish();
        }

        internal static SearchParameterDefinitionBuildSession CreateSession(
            ConcurrentDictionary<string, SearchParameterInfo> uriDictionary,
            ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentQueue<string>>> resourceTypeDictionary,
            IModelInfoProvider modelInfoProvider,
            ISearchParameterComparer<SearchParameterInfo> searchParameterComparer,
            ILogger logger)
        {
            return new SearchParameterDefinitionBuildSession(uriDictionary, resourceTypeDictionary, modelInfoProvider, searchParameterComparer, logger);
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
            SearchParameterDefinitionBuildSession.UrlScope uriDictionary,
            IModelInfoProvider modelInfoProvider,
            bool classifyTemporalType)
        {
            return uriDictionary.GetOrAdd(
                searchParameter.Url,
                _ => classifyTemporalType
                    ? new SearchParameterInfo(searchParameter, modelInfoProvider)
                    : new SearchParameterInfo(searchParameter));
        }

        internal static ValidationResult ValidateAndGetFlattenedList(
            IReadOnlyCollection<ITypedElement> searchParamCollection,
            SearchParameterDefinitionBuildSession.UrlScope uriDictionary,
            IReadOnlySet<SearchParameterInfo> stagedSystemDefined,
            IModelInfoProvider modelInfoProvider,
            bool isSystemDefined,
            bool enableTemporalClassification,
            ILogger logger)
        {
            bool classifyTemporalType = isSystemDefined && enableTemporalClassification;
            var issues = new List<OperationOutcomeIssue>();
            List<SearchParameterInfo> deferredSystemDefined = null;
            List<SearchParameterInfo> deferredProfileTypeFixes = null;
            List<(SearchParameterComponentInfo Component, SearchParameterInfo Resolved)> deferredComponentResolutions = null;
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
                    // Once marked, this should remain true across subsequent Build/Apply calls.
                    // Defer in-place mutations until Publish() so a failed Apply or aborted session leaves existing definitions untouched.
                    bool wasSystemDefined = searchParameterInfo.IsSystemDefined ||
                        (stagedSystemDefined != null && stagedSystemDefined.Contains(searchParameterInfo));
                    if (!wasSystemDefined && isSystemDefined)
                    {
                        (deferredSystemDefined ??= new List<SearchParameterInfo>()).Add(searchParameterInfo);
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
                        // _profile can't be handled as a reference since it points to an external permalink.
                        // Fix newly created pending instances immediately so Merge sees Uri; defer fixes on existing instances until Publish().
                        if (uriDictionary.IsPending(searchParameter.Url))
                        {
                            searchParameterInfo.Type = SearchParamType.Uri;
                        }
                        else
                        {
                            (deferredProfileTypeFixes ??= new List<SearchParameterInfo>()).Add(searchParameterInfo);
                        }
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

            var validatedSearchParameters = new List<(string ResourceType, SearchParameterInfo SearchParameter)>
            {
                // _type is currently missing from the search params definition bundle, so we inject it in here.
                (KnownResourceTypes.Resource, SearchParameterInfo.ResourceTypeSearchParameter),
            };

            // _type is a system-defined parameter baked into the FHIR specification.
            // It must always be marked as such so that SearchParameterStatusManager never sets
            // IsSearchable = false on it (which causes SearchParameterNotSupportedException
            // in background tasks that lack an HTTP request context).
            // Note: Build()/Apply() is called multiple times — once with isSystemDefined=true for the
            // spec bundle, and again with isSystemDefined=false for custom/user SearchParameters.
            // We unconditionally set true here because _type is always system-defined regardless
            // of which call site invokes Build()/Apply().
            SearchParameterInfo.ResourceTypeSearchParameter.IsSystemDefined = true;

            // Unconditionally register the static ResourceTypeSearchParameter in uriDictionary.
            // The R4B/R5 bundles include a _type entry whose parsed type may differ from the
            // authoritative static definition (Token). Overwriting ensures the Token-typed
            // definition is always the single source of truth.
            string resourceTypeUrl = SearchParameterInfo.ResourceTypeSearchParameter.Url?.OriginalString;
            if (!string.IsNullOrWhiteSpace(resourceTypeUrl))
            {
                uriDictionary.Set(resourceTypeUrl, SearchParameterInfo.ResourceTypeSearchParameter);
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
                        var definitionUrl = SearchParameterElementReader.GetComponentDefinition(component);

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

                        if (string.IsNullOrWhiteSpace(SearchParameterElementReader.GetStringChild(component, "expression")))
                        {
                            AddIssue(
                                Core.Resources.SearchParameterDefinitionInvalidComponentExpression,
                                searchParameter.Url,
                                componentIndex);
                            continue;
                        }

                        (deferredComponentResolutions ??= new List<(SearchParameterComponentInfo, SearchParameterInfo)>())
                            .Add((compositeSearchParameter.Component[componentIndex], componentSearchParameter));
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

            return new ValidationResult(
                validatedSearchParameters,
                deferredSystemDefined,
                deferredProfileTypeFixes,
                deferredComponentResolutions);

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

        internal readonly struct ValidationResult
        {
            public ValidationResult(
                List<(string ResourceType, SearchParameterInfo SearchParameter)> declared,
                List<SearchParameterInfo> deferredSystemDefined,
                List<SearchParameterInfo> deferredProfileTypeFixes,
                List<(SearchParameterComponentInfo Component, SearchParameterInfo Resolved)> deferredComponentResolutions)
            {
                Declared = declared;
                DeferredSystemDefined = deferredSystemDefined;
                DeferredProfileTypeFixes = deferredProfileTypeFixes;
                DeferredComponentResolutions = deferredComponentResolutions;
            }

            public List<(string ResourceType, SearchParameterInfo SearchParameter)> Declared { get; }

            public List<SearchParameterInfo> DeferredSystemDefined { get; }

            public List<SearchParameterInfo> DeferredProfileTypeFixes { get; }

            public List<(SearchParameterComponentInfo Component, SearchParameterInfo Resolved)> DeferredComponentResolutions { get; }
        }
    }
}
