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
using Ignixa.Abstractions;
using Ignixa.FhirPath.Evaluation;
using Ignixa.FhirPath.Expressions;
using Ignixa.FhirPath.Parser;
using Ignixa.Serialization.SourceNodes;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Ignixa.Features.Search.Converters;
using SearchParamType = Microsoft.Health.Fhir.ValueSets.SearchParamType;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search
{
    /// <summary>
    /// Native Ignixa search indexer that evaluates compiled FHIRPath expressions directly over
    /// <see cref="IElement"/> and converts results through <see cref="IgnixaElementToSearchValueConverterManager"/>
    /// with zero Firely SDK or Newtonsoft.Json calls.
    /// </summary>
    public sealed class IgnixaElementSearchIndexer : IIgnixaElementSearchIndexer
    {
        private const int ExpressionCacheCapacity = 4096;

        private readonly ISupportedSearchParameterDefinitionManager _searchParameterDefinitionManager;
        private readonly IgnixaElementToSearchValueConverterManager _converterManager;
        private readonly IgnixaLightweightReferenceResolver _referenceResolver;
        private readonly IgnixaSchemaContext _schemaContext;
        private readonly ILogger<IgnixaElementSearchIndexer> _logger;
        private readonly FhirPathParser _parser = new(preserveTrivia: false);
        private readonly FhirPathEvaluator _evaluator = new();
        private readonly FhirPathDelegateCompiler _delegateCompiler;
        private readonly Func<InstanceCreationRequest, IElement> _instanceCreator;
        private readonly Func<string, IElement> _elementResolver;

        private readonly ConcurrentDictionary<string, CompiledExpression> _expressionCache = new(StringComparer.Ordinal);
        private readonly Queue<string> _expressionEvictionOrder = new();
        private readonly object _expressionCacheLock = new();
        private readonly ConcurrentDictionary<string, List<string>> _targetTypesLookup = new(StringComparer.Ordinal);

        /// <summary>
        /// Initializes a new instance of the <see cref="IgnixaElementSearchIndexer"/> class.
        /// </summary>
        /// <param name="searchParameterDefinitionManager">The supported search parameter definition manager.</param>
        /// <param name="converterManager">The native Ignixa element-to-search-value converter manager.</param>
        /// <param name="referenceResolver">The native Ignixa lightweight reference resolver.</param>
        /// <param name="schemaContext">The Ignixa FHIR schema context.</param>
        /// <param name="logger">The logger.</param>
        public IgnixaElementSearchIndexer(
            ISupportedSearchParameterDefinitionManager searchParameterDefinitionManager,
            IgnixaElementToSearchValueConverterManager converterManager,
            IgnixaLightweightReferenceResolver referenceResolver,
            IgnixaSchemaContext schemaContext,
            ILogger<IgnixaElementSearchIndexer> logger)
        {
            _searchParameterDefinitionManager = EnsureArg.IsNotNull(searchParameterDefinitionManager, nameof(searchParameterDefinitionManager));
            _converterManager = EnsureArg.IsNotNull(converterManager, nameof(converterManager));
            _referenceResolver = EnsureArg.IsNotNull(referenceResolver, nameof(referenceResolver));
            _schemaContext = EnsureArg.IsNotNull(schemaContext, nameof(schemaContext));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));

            _delegateCompiler = new FhirPathDelegateCompiler(_evaluator);
            _instanceCreator = new SourceNodeInstanceFactory(_schemaContext.Schema).Create;
            _elementResolver = _referenceResolver.Resolve;
        }

        /// <inheritdoc />
        public IReadOnlyCollection<SearchIndexEntry> Extract(IElement resource)
        {
            EnsureArg.IsNotNull(resource, nameof(resource));

            var entries = new List<SearchIndexEntry>(32);
            var valueBuffer = new List<ISearchValue>(8);

            var context = new FhirEvaluationContext
            {
                Schema = _schemaContext.Schema,
                InstanceCreator = _instanceCreator,
                ContextNode = resource,
                Resource = resource,
                RootResource = resource,
                ElementResolver = _elementResolver,
            };

            foreach (SearchParameterInfo searchParameter in _searchParameterDefinitionManager.GetSearchParameters(resource.InstanceType))
            {
                if (searchParameter.Code == SearchParameterNames.ResourceType)
                {
                    continue;
                }

                if (searchParameter.Type == SearchParamType.Composite)
                {
                    ProcessCompositeSearchParameter(searchParameter, resource, context, valueBuffer, entries);
                }
                else
                {
                    ProcessNonCompositeSearchParameter(searchParameter, resource, context, valueBuffer, entries);
                }
            }

            return entries.Count <= 1 ? entries : Distinct(entries);
        }

        private static List<SearchIndexEntry> Distinct(List<SearchIndexEntry> entries)
        {
            var indexes = new Dictionary<SearchIndexEntry, int>(entries.Count);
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

        private static Type GetSearchValueTypeForSearchParamType(SearchParamType? searchParamType)
        {
            return searchParamType switch
            {
                SearchParamType.Number => typeof(NumberSearchValue),
                SearchParamType.Date => typeof(DateTimeSearchValue),
                SearchParamType.String => typeof(StringSearchValue),
                SearchParamType.Token => typeof(TokenSearchValue),
                SearchParamType.Reference => typeof(ReferenceSearchValue),
                SearchParamType.Composite => typeof(CompositeSearchValue),
                SearchParamType.Quantity => typeof(QuantitySearchValue),
                SearchParamType.Uri => typeof(UriSearchValue),
                SearchParamType.Special => typeof(StringSearchValue),
                _ => throw new ArgumentOutOfRangeException(nameof(searchParamType), searchParamType, null),
            };
        }

        private void ProcessCompositeSearchParameter(
            SearchParameterInfo searchParameter,
            IElement resource,
            FhirEvaluationContext context,
            List<ISearchValue> valueBuffer,
            List<SearchIndexEntry> entries)
        {
            Debug.Assert(searchParameter?.Type == SearchParamType.Composite, "The search parameter must be composite.");
            Uri searchParameterUrl = EnsureArg.IsNotNull(searchParameter.Url, nameof(searchParameter.Url));

            if (!TryEvaluateFhirPath(
                searchParameterUrl.ToString(),
                searchParameterUrl,
                resource,
                searchParameter.Expression,
                context,
                out IEnumerable<IElement> rootValues))
            {
                return;
            }

            foreach (IElement rootObject in EnumerateSearchParameterValues(rootValues, searchParameterUrl))
            {
                int numberOfComponents = searchParameter.Component.Count;
                bool skip = false;
                var componentValues = new IReadOnlyList<ISearchValue>[numberOfComponents];
                FhirEvaluationContext componentContext = ReferenceEquals(rootObject, resource)
                    ? context
                    : context with { ContextNode = rootObject };

                for (int i = 0; i < numberOfComponents; i++)
                {
                    SearchParameterComponentInfo component = searchParameter.Component[i];
                    SearchParameterInfo componentDef = component.ResolvedSearchParameter;

                    valueBuffer.Clear();
                    ExtractSearchValues(
                        componentDef.Url.ToString(),
                        componentDef.Type,
                        componentDef.TargetResourceTypes,
                        rootObject,
                        component.Expression,
                        componentContext,
                        searchParameterUrl,
                        valueBuffer);

                    int validCount = 0;
                    for (int j = 0; j < valueBuffer.Count; j++)
                    {
                        if (valueBuffer[j].IsValidAsCompositeComponent)
                        {
                            validCount++;
                        }
                    }

                    if (validCount == 0)
                    {
                        skip = true;
                        break;
                    }

                    var filtered = new ISearchValue[validCount];
                    int writeIndex = 0;
                    for (int j = 0; j < valueBuffer.Count; j++)
                    {
                        if (valueBuffer[j].IsValidAsCompositeComponent)
                        {
                            filtered[writeIndex++] = valueBuffer[j];
                        }
                    }

                    componentValues[i] = filtered;
                }

                if (!skip)
                {
                    entries.Add(new SearchIndexEntry(searchParameter, new CompositeSearchValue(componentValues)));
                }
            }
        }

        private void ProcessNonCompositeSearchParameter(
            SearchParameterInfo searchParameter,
            IElement resource,
            FhirEvaluationContext context,
            List<ISearchValue> valueBuffer,
            List<SearchIndexEntry> entries)
        {
            Debug.Assert(searchParameter.Type != SearchParamType.Composite, "The search parameter must be non-composite.");

            valueBuffer.Clear();
            ExtractSearchValues(
                searchParameter.Url.ToString(),
                searchParameter.Type,
                searchParameter.TargetResourceTypes,
                resource,
                searchParameter.Expression,
                context,
                searchParameter.Url,
                valueBuffer);

            for (int i = 0; i < valueBuffer.Count; i++)
            {
                ISearchValue searchValue = valueBuffer[i];
                if (searchValue != null)
                {
                    entries.Add(new SearchIndexEntry(searchParameter, searchValue));
                }
                else
                {
                    throw new BadRequestException(string.Format(Core.Resources.ValueCannotBeNull, searchParameter.Expression));
                }
            }
        }

        private void ExtractSearchValues(
            string searchParameterDefinitionUrl,
            SearchParamType? searchParameterType,
            IReadOnlyList<string> allowedReferenceResourceTypes,
            IElement element,
            string fhirPathExpression,
            FhirEvaluationContext context,
            Uri evaluationErrorSearchParameterUrl,
            List<ISearchValue> results)
        {
            Debug.Assert(searchParameterType != SearchParamType.Composite, "The search parameter must be non-composite.");

            if (!TryEvaluateFhirPath(
                searchParameterDefinitionUrl,
                evaluationErrorSearchParameterUrl,
                element,
                fhirPathExpression,
                context,
                out IEnumerable<IElement> extractedValues))
            {
                return;
            }

            Type targetSearchValueType = GetSearchValueTypeForSearchParamType(searchParameterType);
            bool filterResourceReferences = searchParameterType == SearchParamType.Reference && allowedReferenceResourceTypes?.Count > 0;
            List<string> targetResourceTypes = filterResourceReferences
                ? _targetTypesLookup.GetOrAdd(searchParameterDefinitionUrl, _ => allowedReferenceResourceTypes.ToList())
                : null;
            string singleAllowedResourceType = searchParameterType == SearchParamType.Reference && allowedReferenceResourceTypes?.Count == 1
                ? allowedReferenceResourceTypes[0]
                : null;

            foreach (IElement extractedValue in EnumerateSearchParameterValues(extractedValues, evaluationErrorSearchParameterUrl))
            {
                if (extractedValue == null)
                {
                    _logger.LogWarning(
                        "The FHIR element should not be null. Expression: '{FhirPathExpression}', ElementType: '{ElementType}'.",
                        fhirPathExpression,
                        element.GetType());
                    continue;
                }

                if (filterResourceReferences &&
                    extractedValue.InstanceType != null &&
                    extractedValue.InstanceType.Equals("ResourceReference", StringComparison.OrdinalIgnoreCase))
                {
                    string rr = extractedValue.GetChildTrimmedString("reference");
                    if (rr == null || !targetResourceTypes.Any(trt => rr.Contains(trt, StringComparison.Ordinal)))
                    {
                        continue;
                    }
                }

                if (!_converterManager.TryGetConverter(extractedValue.InstanceType, targetSearchValueType, out IElementToSearchValueConverter converter))
                {
                    _logger.LogWarning(
                        "The FHIR element '{ElementType}' is not supported.",
                        extractedValue.InstanceType);
                    continue;
                }

                int startCount = results.Count;
                converter.AppendSearchValues(extractedValue, results);

                if (singleAllowedResourceType != null)
                {
                    for (int i = startCount; i < results.Count; i++)
                    {
                        if (results[i] is ReferenceSearchValue rsr && string.IsNullOrEmpty(rsr.ResourceType))
                        {
                            results[i] = new ReferenceSearchValue(rsr.Kind, rsr.BaseUri, singleAllowedResourceType, rsr.ResourceId)
                            {
                                OverlongResourceIdLength = rsr.OverlongResourceIdLength,
                                MaxResourceIdLength = rsr.MaxResourceIdLength,
                            };
                        }
                    }
                }
            }
        }

        private bool TryEvaluateFhirPath(
            string searchParameterDefinitionUrl,
            Uri evaluationErrorSearchParameterUrl,
            IElement element,
            string fhirPathExpression,
            FhirEvaluationContext context,
            out IEnumerable<IElement> values)
        {
            CompiledExpression compiled;
            try
            {
                compiled = GetOrCompileExpression(fhirPathExpression);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                _logger.LogWarning(
                    ex,
                    "Failed to extract search parameter '{SearchParameterDefinitionUrl}' using '{FhirPathExpression}' against '{ElementType}'.",
                    searchParameterDefinitionUrl,
                    fhirPathExpression,
                    element.InstanceType);

                values = null;
                return false;
            }

            try
            {
                values = compiled.CompiledDelegate is null
                    ? _evaluator.Evaluate(element, compiled.Ast, context)
                    : compiled.CompiledDelegate(element, context);
                return true;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                throw new SearchParameterEvaluationException(evaluationErrorSearchParameterUrl, ex);
            }
        }

        private CompiledExpression GetOrCompileExpression(string expression)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(expression);

            if (_expressionCache.TryGetValue(expression, out CompiledExpression cached))
            {
                return cached;
            }

            lock (_expressionCacheLock)
            {
                if (_expressionCache.TryGetValue(expression, out cached))
                {
                    return cached;
                }

                Expression parsed = _parser.Parse(expression);
                Func<IElement, EvaluationContext, IEnumerable<IElement>> compiledDelegate = _delegateCompiler.TryCompile(parsed);
                cached = new CompiledExpression(parsed, compiledDelegate);

                if (_expressionCache.TryAdd(expression, cached))
                {
                    _expressionEvictionOrder.Enqueue(expression);
                    if (_expressionEvictionOrder.Count > ExpressionCacheCapacity)
                    {
                        string oldest = _expressionEvictionOrder.Dequeue();
                        _expressionCache.TryRemove(oldest, out _);
                    }
                }

                return cached;
            }
        }

        private static IEnumerable<IElement> EnumerateSearchParameterValues(IEnumerable<IElement> values, Uri searchParameterUrl)
        {
            IEnumerator<IElement> enumerator;
            try
            {
                enumerator = values.GetEnumerator();
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                throw new SearchParameterEvaluationException(searchParameterUrl, ex);
            }

            using (enumerator)
            {
                while (true)
                {
                    IElement current;
                    try
                    {
                        if (!enumerator.MoveNext())
                        {
                            yield break;
                        }

                        current = enumerator.Current;
                    }
                    catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                    {
                        throw new SearchParameterEvaluationException(searchParameterUrl, ex);
                    }

                    yield return current;
                }
            }
        }

        private sealed class CompiledExpression
        {
            public CompiledExpression(Expression ast, Func<IElement, EvaluationContext, IEnumerable<IElement>> compiledDelegate)
            {
                Ast = ast;
                CompiledDelegate = compiledDelegate;
            }

            public Expression Ast { get; }

            public Func<IElement, EvaluationContext, IEnumerable<IElement>> CompiledDelegate { get; }
        }
    }
}
