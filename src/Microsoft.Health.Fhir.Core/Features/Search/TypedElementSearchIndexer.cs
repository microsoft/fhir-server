// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using EnsureThat;
using Hl7.Fhir.ElementModel;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.FhirPath;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search.Converters;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Models;
using EvaluationContext = Hl7.FhirPath.EvaluationContext;
using SearchParamType = Microsoft.Health.Fhir.ValueSets.SearchParamType;

namespace Microsoft.Health.Fhir.Core.Features.Search
{
    /// <summary>
    /// Provides a mechanism to create search indices.
    /// </summary>
    public class TypedElementSearchIndexer : ISearchIndexer
    {
        private readonly ISupportedSearchParameterDefinitionManager _searchParameterDefinitionManager;
        private readonly ITypedElementToSearchValueConverterManager _fhirElementTypeConverterManager;
        private readonly IReferenceToElementResolver _referenceToElementResolver;
        private readonly IModelInfoProvider _modelInfoProvider;
        private readonly IFhirPathProvider _fhirPathProvider;
        private readonly ILogger<TypedElementSearchIndexer> _logger;
        private readonly ResourceIdPolicy _resourceIdPolicy;
        private readonly ConcurrentDictionary<string, List<string>> _targetTypesLookup = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="TypedElementSearchIndexer"/> class.
        /// </summary>
        /// <param name="searchParameterDefinitionManager">The search parameter definition manager.</param>
        /// <param name="fhirElementTypeConverterManager">The FHIR element type converter manager.</param>
        /// <param name="referenceToElementResolver">Used for parsing reference strings</param>
        /// <param name="modelInfoProvider">Model info provider</param>
        /// <param name="fhirPathProvider">FHIRPath provider</param>
        /// <param name="logger">The logger.</param>
        public TypedElementSearchIndexer(
            ISupportedSearchParameterDefinitionManager searchParameterDefinitionManager,
            ITypedElementToSearchValueConverterManager fhirElementTypeConverterManager,
            IReferenceToElementResolver referenceToElementResolver,
            IModelInfoProvider modelInfoProvider,
            IFhirPathProvider fhirPathProvider,
            ILogger<TypedElementSearchIndexer> logger)
            : this(searchParameterDefinitionManager, fhirElementTypeConverterManager, referenceToElementResolver, modelInfoProvider, fhirPathProvider, logger, ResourceIdPolicy.Standard)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="TypedElementSearchIndexer"/> class.
        /// </summary>
        /// <param name="searchParameterDefinitionManager">The search parameter definition manager.</param>
        /// <param name="fhirElementTypeConverterManager">The search value converter manager.</param>
        /// <param name="referenceToElementResolver">The reference resolver.</param>
        /// <param name="modelInfoProvider">The model info provider.</param>
        /// <param name="fhirPathProvider">The FHIRPath provider.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="resourceIdPolicy">The active logical ID policy.</param>
        public TypedElementSearchIndexer(
            ISupportedSearchParameterDefinitionManager searchParameterDefinitionManager,
            ITypedElementToSearchValueConverterManager fhirElementTypeConverterManager,
            IReferenceToElementResolver referenceToElementResolver,
            IModelInfoProvider modelInfoProvider,
            IFhirPathProvider fhirPathProvider,
            ILogger<TypedElementSearchIndexer> logger,
            ResourceIdPolicy resourceIdPolicy)
        {
            EnsureArg.IsNotNull(searchParameterDefinitionManager, nameof(searchParameterDefinitionManager));
            EnsureArg.IsNotNull(fhirElementTypeConverterManager, nameof(fhirElementTypeConverterManager));
            EnsureArg.IsNotNull(referenceToElementResolver, nameof(referenceToElementResolver));
            EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider));
            EnsureArg.IsNotNull(fhirPathProvider, nameof(fhirPathProvider));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _searchParameterDefinitionManager = searchParameterDefinitionManager;
            _fhirElementTypeConverterManager = fhirElementTypeConverterManager;
            _referenceToElementResolver = referenceToElementResolver;
            _modelInfoProvider = modelInfoProvider;
            _fhirPathProvider = fhirPathProvider;
            _logger = logger;
            _resourceIdPolicy = EnsureArg.IsNotNull(resourceIdPolicy, nameof(resourceIdPolicy));
        }

        /// <inheritdoc />
        public IReadOnlyCollection<SearchIndexEntry> Extract(ResourceElement resource)
        {
            EnsureArg.IsNotNull(resource, nameof(resource));

            var entries = new List<SearchIndexEntry>();

            var context = _modelInfoProvider.GetEvaluationContext(_referenceToElementResolver.Resolve);

            // This allow to resolve %resource FhirPath to provided value.
            context.Resource = resource.Instance;

            var searchParameters = _searchParameterDefinitionManager.GetSearchParameters(resource.InstanceType).ToList();

            foreach (SearchParameterInfo searchParameter in searchParameters)
            {
                if (searchParameter.Code == SearchParameterNames.ResourceType)
                {
                    // We don't index the resource type value. We just use the property on the root document.

                    continue;
                }

                if (searchParameter.Type == SearchParamType.Composite)
                {
                    entries.AddRange(ProcessCompositeSearchParameter(searchParameter, resource.Instance, context));
                }
                else
                {
                    entries.AddRange(ProcessNonCompositeSearchParameter(searchParameter, resource.Instance, context));
                }
            }

            return Distinct(entries);
        }

        /// <summary>
        /// Removes duplicate entries, keeping the order and the first entry's indexed values, like <c>Enumerable.Distinct</c>.
        /// Duplicates compare reference ids case-insensitively, but the data store indexes them as written, so the first entry is
        /// kept as is. Only the overlong reference id length of a later duplicate is carried over, so the truncation is still
        /// reported when the resource is written.
        /// </summary>
        private static List<SearchIndexEntry> Distinct(List<SearchIndexEntry> entries)
        {
            var indexes = new Dictionary<SearchIndexEntry, int>();
            var result = new List<SearchIndexEntry>(entries.Count);
            foreach (SearchIndexEntry entry in entries)
            {
                if (!indexes.TryGetValue(entry, out int index))
                {
                    indexes.Add(entry, result.Count);
                    result.Add(entry);
                }
                else
                {
                    result[index] = new SearchIndexEntry(result[index].SearchParameter, MergeOverlongResourceIdLength(result[index].Value, entry.Value));
                }
            }

            return result;
        }

        /// <summary>
        /// Returns <paramref name="kept"/> with the larger overlong reference id length of the two equal values, including in composite components.
        /// </summary>
        private static ISearchValue MergeOverlongResourceIdLength(ISearchValue kept, ISearchValue duplicate)
        {
            switch (kept)
            {
                case ReferenceSearchValue keptReference when duplicate is ReferenceSearchValue duplicateReference
                    && duplicateReference.OverlongResourceIdLength.GetValueOrDefault() > keptReference.OverlongResourceIdLength.GetValueOrDefault():
                    return new ReferenceSearchValue(keptReference.Kind, keptReference.BaseUri, keptReference.ResourceType, keptReference.ResourceId)
                    {
                        OverlongResourceIdLength = duplicateReference.OverlongResourceIdLength,
                        MaxResourceIdLength = duplicateReference.MaxResourceIdLength,
                    };
                case CompositeSearchValue keptComposite when duplicate is CompositeSearchValue duplicateComposite
                    && keptComposite.Components.Count == duplicateComposite.Components.Count:
                    bool changed = false;
                    var components = new List<IReadOnlyList<ISearchValue>>(keptComposite.Components.Count);
                    for (int i = 0; i < keptComposite.Components.Count; i++)
                    {
                        IReadOnlyList<ISearchValue> keptValues = keptComposite.Components[i];
                        IReadOnlyList<ISearchValue> duplicateValues = duplicateComposite.Components[i];
                        var values = new List<ISearchValue>(keptValues.Count);
                        for (int j = 0; j < keptValues.Count; j++)
                        {
                            ISearchValue merged = j < duplicateValues.Count ? MergeOverlongResourceIdLength(keptValues[j], duplicateValues[j]) : keptValues[j];
                            changed |= !ReferenceEquals(merged, keptValues[j]);
                            values.Add(merged);
                        }

                        components.Add(values);
                    }

                    return changed ? new CompositeSearchValue(components) : kept;
                default:
                    return kept;
            }
        }

        private IEnumerable<SearchIndexEntry> ProcessCompositeSearchParameter(SearchParameterInfo searchParameter, ITypedElement resource, EvaluationContext context)
        {
            Debug.Assert(searchParameter?.Type == SearchParamType.Composite, "The search parameter must be composite.");
            Uri searchParameterUrl = EnsureArg.IsNotNull(searchParameter.Url, nameof(searchParameter.Url));

            SearchParameterInfo compositeSearchParameterInfo = searchParameter;

            foreach (ITypedElement rootObject in EvaluateFhirPath(
                searchParameterUrl.ToString(),
                searchParameterUrl,
                resource,
                searchParameter.Expression,
                context))
            {
                int numberOfComponents = searchParameter.Component.Count;
                bool skip = false;

                var componentValues = new IReadOnlyList<ISearchValue>[numberOfComponents];

                // For each object extracted from the expression, we will need to evaluate each component.
                for (int i = 0; i < numberOfComponents; i++)
                {
                    SearchParameterComponentInfo component = searchParameter.Component[i];

                    // First find the type of the component.
                    SearchParameterInfo componentSearchParameterDefinition = searchParameter.Component[i].ResolvedSearchParameter;

                    IReadOnlyList<ISearchValue> extractedComponentValues = ExtractSearchValues(
                        componentSearchParameterDefinition.Url.ToString(),
                        componentSearchParameterDefinition.Type,
                        componentSearchParameterDefinition.TargetResourceTypes,
                        rootObject,
                        component.Expression,
                        context,
                        searchParameterUrl);

                    // Filter out any search value that's not valid as a composite component.
                    extractedComponentValues = extractedComponentValues
                        .Where(sv => sv.IsValidAsCompositeComponent)
                        .ToArray();

                    if (!extractedComponentValues.Any())
                    {
                        // One of the components didn't have any value and therefore it will not be indexed.
                        skip = true;
                        break;
                    }

                    componentValues[i] = extractedComponentValues;
                }

                if (skip)
                {
                    continue;
                }

                yield return new SearchIndexEntry(compositeSearchParameterInfo, new CompositeSearchValue(componentValues));
            }
        }

        private IEnumerable<SearchIndexEntry> ProcessNonCompositeSearchParameter(SearchParameterInfo searchParameter, ITypedElement resource, EvaluationContext context)
        {
            EnsureArg.IsNotNull(searchParameter, nameof(searchParameter));
            Debug.Assert(searchParameter.Type != SearchParamType.Composite, "The search parameter must be non-composite.");

            SearchParameterInfo searchParameterInfo = searchParameter;

            foreach (ISearchValue searchValue in ExtractSearchValues(
                searchParameter.Url.ToString(),
                searchParameter.Type,
                searchParameter.TargetResourceTypes,
                resource,
                searchParameter.Expression,
                context,
                searchParameter.Url))
            {
                if (searchValue != null)
                {
                    yield return new SearchIndexEntry(searchParameterInfo, searchValue);
                }
                else
                {
                    // <remarks>
                    // searchValue should not have a null value
                    // But if the input json is not in the correct format then we are parsing the body here <see cref="FhirJsonInputFormatter"/> and passing the initial validations for required fields here <see cref="ModelAttributeValidator"/>
                    // e.g. If the body contains Coverage.status = "", then after parsing Coverage.status = null &amp; Coverage.statusElement = null, resulting into minimum cardinality error as expected
                    // If the body contains Coverage.status = , then after parsing Coverage.status = null &amp; Coverage.statusElement = {value=null}, which passes the Firely validation and CodeToTokenSearchValueConverter returns null
                    // In this case return BadRequestException with a valid message instead of 500
                    // </remarks>
                    throw new BadRequestException(string.Format(Core.Resources.ValueCannotBeNull, searchParameter.Expression));
                }
            }
        }

        private List<ISearchValue> ExtractSearchValues(
            string searchParameterDefinitionUrl,
            SearchParamType? searchParameterType,
            IReadOnlyList<string> allowedReferenceResourceTypes,
            ITypedElement element,
            string fhirPathExpression,
            EvaluationContext context,
            Uri evaluationErrorSearchParameterUrl)
        {
            Debug.Assert(searchParameterType != SearchParamType.Composite, "The search parameter must be non-composite.");

            var results = new List<ISearchValue>();

            // For simple value type, we can parse the expression directly.
            IEnumerable<ITypedElement> extractedValues = EvaluateFhirPath(
                searchParameterDefinitionUrl,
                evaluationErrorSearchParameterUrl,
                element,
                fhirPathExpression,
                context);

            // If there is target set, then filter the extracted values to only those types.
            if (searchParameterType == SearchParamType.Reference &&
                allowedReferenceResourceTypes?.Count > 0)
            {
                List<string> targetResourceTypes = _targetTypesLookup.GetOrAdd(searchParameterDefinitionUrl, _ =>
                {
                    return allowedReferenceResourceTypes.Select(t => t.ToString()).ToList();
                });

                // TODO: The expression for reference search parameters in STU3 has issues.
                // The reference search parameter could be pointing to an element that can be multiple types. For example,
                // the Appointment.participant.actor can be type of Patient, Practitioner, Related Person, Location, and so on.
                // Some search parameter could refer to this property but restrict to certain types. For example,
                // Appointment's location search parameter is returned only when Appointment.participant.actor is Location element.
                // The STU3 expressions don't have this restriction so everything is being returned. This is addressed in R4 release (see
                // http://community.fhir.org/t/expression-seems-incorrect-for-reference-search-parameter-thats-only-applicable-to-certain-types/916/2).
                // Therefore, for now, we will need to compare the reference value itself (which can be internal or external references), and restrict
                // the values ourselves.
                extractedValues = extractedValues
                    .Where(ev =>
                    {
                        if (ev == null)
                        {
                            _logger.LogWarning(
                                "The FHIR element should not be null. Expression: '{FhirPathExpression}', ElementType: '{ElementType}'.",
                                fhirPathExpression,
                                element.GetType());
                        }

                        if (ev?.InstanceType != null && ev.InstanceType.Equals("ResourceReference", StringComparison.OrdinalIgnoreCase))
                        {
                            return EvaluateFhirPath(
                                searchParameterDefinitionUrl,
                                evaluationErrorSearchParameterUrl,
                                ev,
                                "reference",
                                null).SingleOrDefault()?.Value is string rr &&
                                targetResourceTypes.Any(trt => rr.Contains(trt, StringComparison.Ordinal));
                        }

                        return true;
                    })
                    .ToArray();
            }

            foreach (var extractedValue in extractedValues)
            {
                if (extractedValue == null)
                {
                    _logger.LogWarning(
                        "The FHIR element should not be null. Expression: '{FhirPathExpression}', ElementType: '{ElementType}'.",
                        fhirPathExpression,
                        element.GetType());
                    continue;
                }

                if (!_fhirElementTypeConverterManager.TryGetConverter(extractedValue.InstanceType, GetSearchValueTypeForSearchParamType(searchParameterType), out ITypedElementToSearchValueConverter converter))
                {
                    _logger.LogWarning(
                        "The FHIR element '{ElementType}' is not supported.",
                        extractedValue.InstanceType);

                    continue;
                }

                var searchValues = converter.ConvertTo(extractedValue).ToList();

                if (searchValues != null)
                {
                    if (searchParameterType == SearchParamType.Reference && allowedReferenceResourceTypes?.Count == 1)
                    {
                        string singleAllowedResourceType = allowedReferenceResourceTypes[0];
                        foreach (ISearchValue searchValue in searchValues)
                        {
                            if (searchValue is ReferenceSearchValue rsr && string.IsNullOrEmpty(rsr.ResourceType)
                                && _resourceIdPolicy.IsValid(rsr.ResourceId) && rsr.ResourceId is not ("." or ".."))
                            {
                                results.Add(new ReferenceSearchValue(rsr.Kind, rsr.BaseUri, singleAllowedResourceType, rsr.ResourceId)
                                {
                                    OverlongResourceIdLength = rsr.OverlongResourceIdLength,
                                    MaxResourceIdLength = rsr.MaxResourceIdLength,
                                });
                            }
                            else
                            {
                                results.Add(searchValue);
                            }
                        }
                    }
                    else
                    {
                        results.AddRange(searchValues);
                    }
                }
            }

            return results;
        }

        private ITypedElement[] EvaluateFhirPath(
            string searchParameterDefinitionUrl,
            Uri evaluationErrorSearchParameterUrl,
            ITypedElement element,
            string fhirPathExpression,
            EvaluationContext context)
        {
            // Compile failures are contained, matching the pre-seam indexer (now also for composite roots): the
            // warning carries the exception (and, with OpenTelemetry logging, feeds the log enricher's failure metric)
            // so the missing index entries stay observable. Evaluation failures from
            // either provider are wrapped in SearchParameterEvaluationException, which names the owning search
            // parameter without resource values, so the write or reindex job fails safely. Cancellation and
            // OutOfMemoryException propagate unwrapped so the caller can cancel or recover from memory pressure.
            ICompiledFhirPath expression;
            try
            {
                expression = _fhirPathProvider.Compile(fhirPathExpression);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                _logger.LogWarning(
                    ex,
                    "Failed to extract search parameter '{SearchParameterDefinitionUrl}' using '{FhirPathExpression}' against '{ElementType}'.",
                    searchParameterDefinitionUrl,
                    fhirPathExpression,
                    element.InstanceType);

                return Array.Empty<ITypedElement>();
            }

            IEnumerable<ITypedElement> values;
            try
            {
                values = expression.Select(element, context);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                throw new SearchParameterEvaluationException(evaluationErrorSearchParameterUrl, ex);
            }

            return EnumerateSearchParameterValues(values, evaluationErrorSearchParameterUrl).ToArray();
        }

        internal static IEnumerable<ITypedElement> EnumerateSearchParameterValues(IEnumerable<ITypedElement> values, Uri searchParameterUrl)
        {
            IEnumerator<ITypedElement> enumerator;
            try
            {
                enumerator = values.GetEnumerator();
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
            {
                throw new SearchParameterEvaluationException(searchParameterUrl, ex);
            }

            using (enumerator)
            {
                while (true)
                {
                    ITypedElement current;
                    try
                    {
                        if (!enumerator.MoveNext())
                        {
                            yield break;
                        }

                        current = enumerator.Current;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
                    {
                        throw new SearchParameterEvaluationException(searchParameterUrl, ex);
                    }

                    yield return current;
                }
            }
        }

        internal static Type GetSearchValueTypeForSearchParamType(SearchParamType? searchParamType)
        {
            switch (searchParamType)
            {
                case SearchParamType.Number:
                    return typeof(NumberSearchValue);
                case SearchParamType.Date:
                    return typeof(DateTimeSearchValue);
                case SearchParamType.String:
                    return typeof(StringSearchValue);
                case SearchParamType.Token:
                    return typeof(TokenSearchValue);
                case SearchParamType.Reference:
                    return typeof(ReferenceSearchValue);
                case SearchParamType.Composite:
                    return typeof(CompositeSearchValue);
                case SearchParamType.Quantity:
                    return typeof(QuantitySearchValue);
                case SearchParamType.Uri:
                    return typeof(UriSearchValue);
                case SearchParamType.Special:
                    return typeof(StringSearchValue);
                default:
                    throw new ArgumentOutOfRangeException(nameof(searchParamType), searchParamType, null);
            }
        }
    }
}
