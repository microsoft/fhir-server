// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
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
using Microsoft.Health.Fhir.ValueSets;
using SearchParamType = Microsoft.Health.Fhir.ValueSets.SearchParamType;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search
{
    /// <summary>
    /// Native Ignixa search indexer that evaluates compiled FHIRPath expressions directly over
    /// <see cref="IElement"/> (and directly over <see cref="JsonElement"/> during import) and converts
    /// results through <see cref="IgnixaElementToSearchValueConverterManager"/>.
    /// </summary>
    public sealed class IgnixaElementSearchIndexer : IIgnixaElementSearchIndexer
    {
        private const int ExpressionCacheCapacity = 8192;

        // Only functions that are strictly empty-preserving (f({}) = {}) may be traversed when
        // checking whether a top-level union branch is statically empty for the current resource type.
        // Non-strict functions like empty(), exists(), count(), and hasValue() are intentionally excluded.
        private static readonly HashSet<string> StrictOnEmptyFunctions = new(StringComparer.Ordinal)
        {
            "where",
            "ofType",
            "as",
            "select",
            "first",
            "last",
            "tail",
            "skip",
            "take",
            "single",
            "distinct",
            "resolve",
            "extension",
        };

        private readonly ISupportedSearchParameterDefinitionManager _searchParameterDefinitionManager;
        private readonly IgnixaElementToSearchValueConverterManager _converterManager;
        private readonly IgnixaJsonElementSearchValueExtractor _jsonExtractor;
        private readonly IgnixaLightweightReferenceResolver _referenceResolver;
        private readonly IgnixaSchemaContext _schemaContext;
        private readonly ILogger<IgnixaElementSearchIndexer> _logger;
        private readonly FhirPathParser _parser = new(preserveTrivia: false);
        private readonly FhirPathEvaluator _evaluator = new();
        private readonly FhirPathDelegateCompiler _delegateCompiler;
        private readonly Func<InstanceCreationRequest, IElement> _instanceCreator;
        private readonly Func<string, IElement> _elementResolver;

        private readonly ConcurrentDictionary<ExpressionCacheKey, CompiledExpression> _expressionCache = new();
        private readonly Queue<ExpressionCacheKey> _expressionEvictionOrder = new();
        private readonly object _expressionCacheLock = new();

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

            _jsonExtractor = new IgnixaJsonElementSearchValueExtractor(_converterManager);
            _delegateCompiler = new FhirPathDelegateCompiler(_evaluator);
            _instanceCreator = new SourceNodeInstanceFactory(_schemaContext.Schema).Create;
            _elementResolver = _referenceResolver.Resolve;
        }

        private enum DirectJsonSpecialKind : byte
        {
            None,
            Self,
            MetaLastUpdated,
            MetaVersionId,
            ChoiceExistsAndNotFalse,
        }

        private enum DirectJsonStepKind : byte
        {
            Property,
            ChoiceProperty,
            WhereResolveIs,
            WherePropertyEquals,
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

        /// <summary>
        /// Extracts search index entries directly from a parsed <see cref="JsonElement"/> without
        /// materializing a <c>JsonNode</c> DOM or <see cref="IElement"/> tree unless a search parameter
        /// expression requires the general FHIRPath evaluator.
        /// </summary>
        internal IReadOnlyCollection<SearchIndexEntry> Extract(
            JsonElement root,
            string resourceType,
            DateTimeOffset? lastUpdatedOverride,
            string versionIdOverride,
            Func<IElement> lazyElementFactory)
        {
            EnsureArg.IsNotNullOrWhiteSpace(resourceType, nameof(resourceType));
            EnsureArg.IsNotNull(lazyElementFactory, nameof(lazyElementFactory));

            IType rootSchemaType = _schemaContext.Schema.GetTypeDefinition(resourceType);
            if (rootSchemaType is null || root.ValueKind != JsonValueKind.Object)
            {
                return Extract(lazyElementFactory());
            }

            var entries = new List<SearchIndexEntry>(32);
            var valueBuffer = new List<ISearchValue>(8);
            List<JsonElement> compositeRootBuffer = null;

            IElement lazyElement = null;
            FhirEvaluationContext lazyContext = null;

            foreach (SearchParameterInfo searchParameter in _searchParameterDefinitionManager.GetSearchParameters(resourceType))
            {
                if (searchParameter.Code == SearchParameterNames.ResourceType)
                {
                    continue;
                }

                if (searchParameter.Type == SearchParamType.Composite)
                {
                    ProcessCompositeSearchParameterJson(
                        searchParameter,
                        root,
                        resourceType,
                        rootSchemaType,
                        lastUpdatedOverride,
                        versionIdOverride,
                        lazyElementFactory,
                        ref lazyElement,
                        ref lazyContext,
                        ref compositeRootBuffer,
                        valueBuffer,
                        entries);
                }
                else
                {
                    ProcessNonCompositeSearchParameterJson(
                        searchParameter,
                        root,
                        resourceType,
                        rootSchemaType,
                        lastUpdatedOverride,
                        versionIdOverride,
                        lazyElementFactory,
                        ref lazyElement,
                        ref lazyContext,
                        valueBuffer,
                        entries);
                }
            }

            return entries.Count <= 1 ? entries : Distinct(entries);
        }

        // Deduplicates identical search index entries while keeping the largest OverlongResourceIdLength
        // when two truncated references collapse to the same key (matching TypedElementSearchIndexer.Distinct).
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

        internal static ISearchValue MergeOverlongResourceIdLength(ISearchValue kept, ISearchValue duplicate)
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

        private static bool ContainsTargetResourceType(IReadOnlyList<string> targetResourceTypes, string reference)
        {
            for (int i = 0; i < targetResourceTypes.Count; i++)
            {
                if (reference.Contains(targetResourceTypes[i], StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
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

            if (!TryCompileExpression(
                searchParameterUrl,
                resource.InstanceType,
                searchParameter.Expression,
                allowMultiBranchDelegates: false,
                out CompiledExpression compiledRoot))
            {
                return;
            }

            IEnumerable<IElement> rootValues = EvaluateCompiled(compiledRoot, resource, context, searchParameterUrl);
            IEnumerator<IElement> rootEnumerator = GetEnumeratorOrThrow(rootValues, searchParameterUrl);
            using (rootEnumerator)
            {
                while (TryMoveNextOrThrow(rootEnumerator, searchParameterUrl, out IElement rootObject))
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
                            componentDef.Url,
                            componentDef.Type,
                            componentDef.TargetResourceTypes,
                            rootObject,
                            component.Expression,
                            componentContext,
                            searchParameterUrl,
                            specializeForResourceType: ReferenceEquals(rootObject, resource) ? resource.InstanceType : null,
                            allowMultiBranchDelegates: false,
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
                searchParameter.Url,
                searchParameter.Type,
                searchParameter.TargetResourceTypes,
                resource,
                searchParameter.Expression,
                context,
                searchParameter.Url,
                specializeForResourceType: resource.InstanceType,
                allowMultiBranchDelegates: true,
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
            Uri searchParameterDefinitionUrl,
            SearchParamType? searchParameterType,
            IReadOnlyList<string> allowedReferenceResourceTypes,
            IElement element,
            string fhirPathExpression,
            FhirEvaluationContext context,
            Uri evaluationErrorSearchParameterUrl,
            string specializeForResourceType,
            bool allowMultiBranchDelegates,
            List<ISearchValue> results)
        {
            Debug.Assert(searchParameterType != SearchParamType.Composite, "The search parameter must be non-composite.");

            if (!TryCompileExpression(
                searchParameterDefinitionUrl,
                specializeForResourceType,
                fhirPathExpression,
                allowMultiBranchDelegates,
                out CompiledExpression compiled))
            {
                return;
            }

            if (compiled.IsEmpty)
            {
                return;
            }

            Type targetSearchValueType = TypedElementSearchIndexer.GetSearchValueTypeForSearchParamType(searchParameterType);
            bool filterResourceReferences = searchParameterType == SearchParamType.Reference && allowedReferenceResourceTypes?.Count > 0;
            string singleAllowedResourceType = searchParameterType == SearchParamType.Reference && allowedReferenceResourceTypes?.Count == 1
                ? allowedReferenceResourceTypes[0]
                : null;

            if (compiled.BranchDelegates is not null)
            {
                Func<IElement, EvaluationContext, IEnumerable<IElement>>[] branches = compiled.BranchDelegates;
                for (int b = 0; b < branches.Length; b++)
                {
                    IEnumerable<IElement> branchValues = InvokeDelegateOrThrow(branches[b], element, context, evaluationErrorSearchParameterUrl);
                    ConsumeExtractedValues(
                        branchValues,
                        fhirPathExpression,
                        element,
                        targetSearchValueType,
                        filterResourceReferences,
                        allowedReferenceResourceTypes,
                        singleAllowedResourceType,
                        evaluationErrorSearchParameterUrl,
                        results);
                }
            }
            else
            {
                IEnumerable<IElement> extractedValues = EvaluateCompiled(compiled, element, context, evaluationErrorSearchParameterUrl);
                ConsumeExtractedValues(
                    extractedValues,
                    fhirPathExpression,
                    element,
                    targetSearchValueType,
                    filterResourceReferences,
                    allowedReferenceResourceTypes,
                    singleAllowedResourceType,
                    evaluationErrorSearchParameterUrl,
                    results);
            }
        }

        private void ConsumeExtractedValues(
            IEnumerable<IElement> extractedValues,
            string fhirPathExpression,
            IElement element,
            Type targetSearchValueType,
            bool filterResourceReferences,
            IReadOnlyList<string> targetResourceTypes,
            string singleAllowedResourceType,
            Uri evaluationErrorSearchParameterUrl,
            List<ISearchValue> results)
        {
            IEnumerator<IElement> enumerator = GetEnumeratorOrThrow(extractedValues, evaluationErrorSearchParameterUrl);
            using (enumerator)
            {
                while (TryMoveNextOrThrow(enumerator, evaluationErrorSearchParameterUrl, out IElement extractedValue))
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
                        if (rr == null || !ContainsTargetResourceType(targetResourceTypes, rr))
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
        }

        private bool TryCompileExpression(
            Uri searchParameterDefinitionUrl,
            string specializeForResourceType,
            string fhirPathExpression,
            bool allowMultiBranchDelegates,
            out CompiledExpression compiled)
        {
            return TryCompileExpression(
                searchParameterDefinitionUrl,
                specializeForResourceType,
                contextSchemaType: null,
                fhirPathExpression,
                allowMultiBranchDelegates,
                out compiled);
        }

        private bool TryCompileExpression(
            Uri searchParameterDefinitionUrl,
            string contextTypeKey,
            IType contextSchemaType,
            string fhirPathExpression,
            bool allowMultiBranchDelegates,
            out CompiledExpression compiled)
        {
            if (string.IsNullOrWhiteSpace(fhirPathExpression))
            {
                _logger.LogWarning(
                    "Failed to extract search parameter '{SearchParameterDefinitionUrl}' using empty FHIRPath expression against '{ElementType}'.",
                    searchParameterDefinitionUrl,
                    contextTypeKey);

                compiled = null;
                return false;
            }

            compiled = GetOrCompileExpression(searchParameterDefinitionUrl, contextTypeKey, contextSchemaType, fhirPathExpression, allowMultiBranchDelegates);
            return !compiled.IsFailed;
        }

        private IEnumerable<IElement> EvaluateCompiled(
            CompiledExpression compiled,
            IElement element,
            FhirEvaluationContext context,
            Uri evaluationErrorSearchParameterUrl)
        {
            if (compiled.IsEmpty)
            {
                return Array.Empty<IElement>();
            }

            if (compiled.CompiledDelegate is not null)
            {
                return InvokeDelegateOrThrow(compiled.CompiledDelegate, element, context, evaluationErrorSearchParameterUrl);
            }

            try
            {
                return _evaluator.Evaluate(element, compiled.Ast, context);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                throw new SearchParameterEvaluationException(evaluationErrorSearchParameterUrl, ex);
            }
        }

        private static IEnumerable<IElement> InvokeDelegateOrThrow(
            Func<IElement, EvaluationContext, IEnumerable<IElement>> compiledDelegate,
            IElement element,
            FhirEvaluationContext context,
            Uri evaluationErrorSearchParameterUrl)
        {
            try
            {
                return compiledDelegate(element, context);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                throw new SearchParameterEvaluationException(evaluationErrorSearchParameterUrl, ex);
            }
        }

        private CompiledExpression GetOrCompileExpression(
            Uri searchParameterDefinitionUrl,
            string contextTypeKey,
            IType contextSchemaType,
            string expression,
            bool allowMultiBranchDelegates)
        {
            var key = new ExpressionCacheKey(contextTypeKey, expression, allowMultiBranchDelegates);
            if (_expressionCache.TryGetValue(key, out CompiledExpression cached))
            {
                return cached;
            }

            lock (_expressionCacheLock)
            {
                if (_expressionCache.TryGetValue(key, out cached))
                {
                    return cached;
                }

                Expression parsed;
                try
                {
                    parsed = _parser.Parse(expression);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to parse search parameter '{SearchParameterDefinitionUrl}' expression '{FhirPathExpression}' for '{ElementType}'.",
                        searchParameterDefinitionUrl,
                        expression,
                        contextTypeKey);

                    cached = CompiledExpression.Failed();
                    CacheCompiledExpressionLocked(key, cached);
                    return cached;
                }

                IType resolvedSchemaType = contextSchemaType
                    ?? (!string.IsNullOrEmpty(contextTypeKey) ? _schemaContext.Schema.GetTypeDefinition(contextTypeKey) : null);

                cached = CompileSpecialized(parsed, contextTypeKey, resolvedSchemaType, allowMultiBranchDelegates);
                CacheCompiledExpressionLocked(key, cached);
                return cached;
            }
        }

        private void CacheCompiledExpressionLocked(ExpressionCacheKey key, CompiledExpression compiled)
        {
            if (_expressionCache.TryAdd(key, compiled))
            {
                _expressionEvictionOrder.Enqueue(key);
                if (_expressionEvictionOrder.Count > ExpressionCacheCapacity)
                {
                    ExpressionCacheKey oldest = _expressionEvictionOrder.Dequeue();
                    _expressionCache.TryRemove(oldest, out _);
                }
            }
        }

        private CompiledExpression CompileSpecialized(
            Expression parsed,
            string contextTypeKey,
            IType contextSchemaType,
            bool allowMultiBranchDelegates)
        {
            if (string.IsNullOrEmpty(contextTypeKey))
            {
                return CompiledExpression.Single(parsed, _delegateCompiler.TryCompile(parsed), directPlan: null);
            }

            bool isTopLevelResourceType = contextSchemaType is not null && contextTypeKey.IndexOf('.', StringComparison.Ordinal) < 0;

            var branches = new List<Expression>();
            FlattenTopLevelUnion(parsed, branches);

            List<Expression> surviving = null;
            if (isTopLevelResourceType)
            {
                for (int i = 0; i < branches.Count; i++)
                {
                    Expression branch = branches[i];
                    if (IsBranchGuaranteedEmptyForResourceType(branch, contextTypeKey))
                    {
                        if (surviving is null)
                        {
                            surviving = new List<Expression>(branches.Count - 1);
                            for (int j = 0; j < i; j++)
                            {
                                surviving.Add(branches[j]);
                            }
                        }
                    }
                    else if (surviving is not null)
                    {
                        surviving.Add(branch);
                    }
                }
            }

            List<Expression> activeBranches = surviving ?? branches;
            if (activeBranches.Count == 0)
            {
                return CompiledExpression.Empty();
            }

            DirectJsonPlan directPlan = contextSchemaType is not null
                ? CompileDirectJsonPlan(activeBranches, contextTypeKey, contextSchemaType, allowMultiBranchDelegates)
                : null;

            if (activeBranches.Count == 1)
            {
                Expression single = activeBranches[0];
                return CompiledExpression.Single(single, _delegateCompiler.TryCompile(single), directPlan);
            }

            // Non-composite search parameters deduplicate across the resource in Distinct(), so evaluating
            // surviving union branches via individual compiled delegates matches union semantics without
            // falling back to the interpreter (which is skipped for composites where duplicate root elements
            // or component counts would alter emitted CompositeSearchValue tuples).
            if (allowMultiBranchDelegates)
            {
                var compiledBranches = new Func<IElement, EvaluationContext, IEnumerable<IElement>>[activeBranches.Count];
                bool allCompiled = true;
                for (int i = 0; i < activeBranches.Count; i++)
                {
                    Func<IElement, EvaluationContext, IEnumerable<IElement>> compiledBranch = _delegateCompiler.TryCompile(activeBranches[i]);
                    if (compiledBranch is null)
                    {
                        allCompiled = false;
                        break;
                    }

                    compiledBranches[i] = compiledBranch;
                }

                if (allCompiled)
                {
                    return CompiledExpression.Branches(compiledBranches, directPlan);
                }
            }

            // Rebuild a smaller union AST containing only the surviving branches.
            Expression specialized = activeBranches[0];
            for (int i = 1; i < activeBranches.Count; i++)
            {
                specialized = new BinaryExpression("|", specialized, activeBranches[i]);
            }

            return CompiledExpression.Single(specialized, _delegateCompiler.TryCompile(specialized), directPlan);
        }

        private void EnsureLazyFallback(
            Func<IElement> lazyElementFactory,
            ref IElement lazyElement,
            ref FhirEvaluationContext lazyContext)
        {
            if (lazyElement is null)
            {
                lazyElement = lazyElementFactory();
                lazyContext = new FhirEvaluationContext
                {
                    Schema = _schemaContext.Schema,
                    InstanceCreator = _instanceCreator,
                    ContextNode = lazyElement,
                    Resource = lazyElement,
                    RootResource = lazyElement,
                    ElementResolver = _elementResolver,
                };
            }
        }

        private void ProcessNonCompositeSearchParameterJson(
            SearchParameterInfo searchParameter,
            JsonElement root,
            string resourceType,
            IType rootSchemaType,
            DateTimeOffset? lastUpdatedOverride,
            string versionIdOverride,
            Func<IElement> lazyElementFactory,
            ref IElement lazyElement,
            ref FhirEvaluationContext lazyContext,
            List<ISearchValue> valueBuffer,
            List<SearchIndexEntry> entries)
        {
            Debug.Assert(searchParameter.Type != SearchParamType.Composite, "The search parameter must be non-composite.");

            if (!TryCompileExpression(
                searchParameter.Url,
                resourceType,
                rootSchemaType,
                searchParameter.Expression,
                allowMultiBranchDelegates: true,
                out CompiledExpression compiled))
            {
                return;
            }

            if (compiled.IsEmpty)
            {
                return;
            }

            DirectJsonPlan plan = compiled.DirectPlan;
            if (plan is not null && !HasAnyRequiredRootKey(root, plan.RequiredRootJsonKeys))
            {
                return;
            }

            if (plan?.Branches is not null)
            {
                valueBuffer.Clear();
                if (TryEvaluateDirectBranches(
                    plan.Branches,
                    root,
                    searchParameter.Type,
                    searchParameter.TargetResourceTypes,
                    lastUpdatedOverride,
                    versionIdOverride,
                    valueBuffer))
                {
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

                    return;
                }
            }

            EnsureLazyFallback(lazyElementFactory, ref lazyElement, ref lazyContext);
            ProcessNonCompositeSearchParameter(searchParameter, lazyElement, lazyContext, valueBuffer, entries);
        }

        private void ProcessCompositeSearchParameterJson(
            SearchParameterInfo searchParameter,
            JsonElement root,
            string resourceType,
            IType rootSchemaType,
            DateTimeOffset? lastUpdatedOverride,
            string versionIdOverride,
            Func<IElement> lazyElementFactory,
            ref IElement lazyElement,
            ref FhirEvaluationContext lazyContext,
            ref List<JsonElement> compositeRootBuffer,
            List<ISearchValue> valueBuffer,
            List<SearchIndexEntry> entries)
        {
            Debug.Assert(searchParameter?.Type == SearchParamType.Composite, "The search parameter must be composite.");
            Uri searchParameterUrl = EnsureArg.IsNotNull(searchParameter.Url, nameof(searchParameter.Url));

            if (!TryCompileExpression(
                searchParameterUrl,
                resourceType,
                rootSchemaType,
                searchParameter.Expression,
                allowMultiBranchDelegates: false,
                out CompiledExpression compiledRoot))
            {
                return;
            }

            if (compiledRoot.IsEmpty)
            {
                return;
            }

            DirectJsonPlan rootPlan = compiledRoot.DirectPlan;
            if (rootPlan is not null && !HasAnyRequiredRootKey(root, rootPlan.RequiredRootJsonKeys))
            {
                return;
            }

            if (rootPlan?.Branches is { Length: >= 1 } rootBranches)
            {
                bool allRootBranchesTyped = true;
                for (int b = 0; b < rootBranches.Length; b++)
                {
                    if (rootBranches[b].TerminalSchemaType is null)
                    {
                        allRootBranchesTyped = false;
                        break;
                    }
                }

                if (allRootBranchesTyped)
                {
                    int numberOfComponents = searchParameter.Component.Count;
                    var perBranchComponentPlans = new CompiledExpression[rootBranches.Length][];
                    bool allBranchesDirect = true;

                    for (int b = 0; b < rootBranches.Length; b++)
                    {
                        DirectJsonBranch rootBranch = rootBranches[b];
                        var componentPlans = new CompiledExpression[numberOfComponents];
                        bool branchEmpty = false;

                        for (int i = 0; i < numberOfComponents; i++)
                        {
                            SearchParameterComponentInfo component = searchParameter.Component[i];
                            SearchParameterInfo componentDef = component.ResolvedSearchParameter;

                            if (!TryCompileExpression(
                                componentDef.Url,
                                rootBranch.TerminalSchemaPath,
                                rootBranch.TerminalSchemaType,
                                component.Expression,
                                allowMultiBranchDelegates: false,
                                out CompiledExpression compiledComponent) || compiledComponent.IsEmpty)
                            {
                                branchEmpty = true;
                                break;
                            }

                            componentPlans[i] = compiledComponent;
                            if (compiledComponent.DirectPlan?.Branches is null)
                            {
                                allBranchesDirect = false;
                            }
                        }

                        perBranchComponentPlans[b] = branchEmpty ? null : componentPlans;
                    }

                    compositeRootBuffer ??= new List<JsonElement>(4);
                    if (allBranchesDirect)
                    {
                        int entriesStartCount = entries.Count;
                        bool usedDirect = true;

                        for (int b = 0; b < rootBranches.Length && usedDirect; b++)
                        {
                            CompiledExpression[] componentPlans = perBranchComponentPlans[b];
                            if (componentPlans is null)
                            {
                                continue;
                            }

                            DirectJsonBranch rootBranch = rootBranches[b];
                            compositeRootBuffer.Clear();
                            CollectDirectNodes(rootBranch, root, compositeRootBuffer);

                            for (int r = 0; r < compositeRootBuffer.Count; r++)
                            {
                                JsonElement rootObj = compositeRootBuffer[r];

                                // Quick pre-check: if any component lacks its required root JSON keys on this root object,
                                // skip the entire composite tuple without extracting earlier components.
                                bool allComponentKeysPresent = true;
                                for (int i = 0; i < numberOfComponents; i++)
                                {
                                    if (!HasAnyRequiredRootKey(rootObj, componentPlans[i].DirectPlan.RequiredRootJsonKeys))
                                    {
                                        allComponentKeysPresent = false;
                                        break;
                                    }
                                }

                                if (!allComponentKeysPresent)
                                {
                                    continue;
                                }

                                bool skip = false;
                                var componentValues = new IReadOnlyList<ISearchValue>[numberOfComponents];
                                for (int i = 0; i < numberOfComponents; i++)
                                {
                                    SearchParameterInfo componentDef = searchParameter.Component[i].ResolvedSearchParameter;
                                    valueBuffer.Clear();
                                    if (!TryEvaluateDirectBranches(
                                        componentPlans[i].DirectPlan.Branches,
                                        rootObj,
                                        componentDef.Type,
                                        componentDef.TargetResourceTypes,
                                        lastUpdatedOverride: rootBranch.SpecialKind == DirectJsonSpecialKind.Self ? lastUpdatedOverride : null,
                                        versionIdOverride: rootBranch.SpecialKind == DirectJsonSpecialKind.Self ? versionIdOverride : null,
                                        valueBuffer))
                                    {
                                        usedDirect = false;
                                        break;
                                    }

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

                                if (!usedDirect)
                                {
                                    break;
                                }

                                if (!skip)
                                {
                                    entries.Add(new SearchIndexEntry(searchParameter, new CompositeSearchValue(componentValues)));
                                }
                            }
                        }

                        if (usedDirect)
                        {
                            return;
                        }

                        // Roll back any entries emitted by earlier root branches before falling back to IElement.
                        if (entries.Count > entriesStartCount)
                        {
                            entries.RemoveRange(entriesStartCount, entries.Count - entriesStartCount);
                        }
                    }
                    else
                    {
                        // Even when a component requires IElement fallback, check whether any root object across
                        // any branch can possibly satisfy all components' required JSON keys before materializing the DOM.
                        bool anyCandidateRoot = false;
                        for (int b = 0; b < rootBranches.Length && !anyCandidateRoot; b++)
                        {
                            CompiledExpression[] componentPlans = perBranchComponentPlans[b];
                            if (componentPlans is null)
                            {
                                continue;
                            }

                            compositeRootBuffer.Clear();
                            CollectDirectNodes(rootBranches[b], root, compositeRootBuffer);

                            for (int r = 0; r < compositeRootBuffer.Count; r++)
                            {
                                JsonElement rootObj = compositeRootBuffer[r];
                                bool allPossible = true;
                                for (int i = 0; i < numberOfComponents; i++)
                                {
                                    DirectJsonPlan cp = componentPlans[i].DirectPlan;
                                    if (cp is not null && !HasAnyRequiredRootKey(rootObj, cp.RequiredRootJsonKeys))
                                    {
                                        allPossible = false;
                                        break;
                                    }
                                }

                                if (allPossible)
                                {
                                    anyCandidateRoot = true;
                                    break;
                                }
                            }
                        }

                        if (!anyCandidateRoot)
                        {
                            return;
                        }
                    }
                }
            }

            EnsureLazyFallback(lazyElementFactory, ref lazyElement, ref lazyContext);
            ProcessCompositeSearchParameter(searchParameter, lazyElement, lazyContext, valueBuffer, entries);
        }

        private static bool HasAnyRequiredRootKey(JsonElement obj, string[] requiredRootKeys)
        {
            if (requiredRootKeys is null)
            {
                return true;
            }

            if (requiredRootKeys.Length == 0 || obj.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            for (int i = 0; i < requiredRootKeys.Length; i++)
            {
                if (obj.TryGetProperty(requiredRootKeys[i], out JsonElement prop) && prop.ValueKind != JsonValueKind.Null)
                {
                    return true;
                }
            }

            return false;
        }

        private bool TryEvaluateDirectBranches(
            DirectJsonBranch[] branches,
            JsonElement root,
            SearchParamType searchParamType,
            IReadOnlyList<string> allowedReferenceResourceTypes,
            DateTimeOffset? lastUpdatedOverride,
            string versionIdOverride,
            List<ISearchValue> results)
        {
            bool filterResourceReferences = searchParamType == SearchParamType.Reference && allowedReferenceResourceTypes?.Count > 0;
            string singleAllowedResourceType = searchParamType == SearchParamType.Reference && allowedReferenceResourceTypes?.Count == 1
                ? allowedReferenceResourceTypes[0]
                : null;

            for (int i = 0; i < branches.Length; i++)
            {
                DirectJsonBranch branch = branches[i];
                if (branch.SpecialKind == DirectJsonSpecialKind.MetaLastUpdated && lastUpdatedOverride.HasValue)
                {
                    if (searchParamType == SearchParamType.Date)
                    {
                        results.Add(new DateTimeSearchValue(lastUpdatedOverride.Value));
                        continue;
                    }

                    return false;
                }

                if (branch.SpecialKind == DirectJsonSpecialKind.MetaVersionId && versionIdOverride is not null)
                {
                    if (searchParamType == SearchParamType.Token)
                    {
                        if (!string.IsNullOrWhiteSpace(versionIdOverride))
                        {
                            results.Add(new TokenSearchValue(null, versionIdOverride, null));
                        }

                        continue;
                    }

                    if (searchParamType == SearchParamType.String)
                    {
                        if (!string.IsNullOrWhiteSpace(versionIdOverride))
                        {
                            results.Add(new StringSearchValue(versionIdOverride));
                        }

                        continue;
                    }

                    return false;
                }

                if (branch.SpecialKind == DirectJsonSpecialKind.ChoiceExistsAndNotFalse)
                {
                    if (searchParamType != SearchParamType.Token || root.ValueKind != JsonValueKind.Object)
                    {
                        return false;
                    }

                    ChoiceCandidate[] candidates = branch.Steps[0].ChoiceCandidates;
                    bool? evalResult = null;
                    for (int c = 0; c < candidates.Length; c++)
                    {
                        ChoiceCandidate cand = candidates[c];
                        if (root.TryGetProperty("_" + cand.JsonKey, out JsonElement extProp) && extProp.ValueKind != JsonValueKind.Null)
                        {
                            return false;
                        }

                        if (!root.TryGetProperty(cand.JsonKey, out JsonElement val) || val.ValueKind == JsonValueKind.Null)
                        {
                            continue;
                        }

                        if (evalResult.HasValue)
                        {
                            // Multiple choice properties present simultaneously: fall back to IElement.
                            return false;
                        }

                        if (string.Equals(cand.FhirTypeName, "boolean", StringComparison.Ordinal))
                        {
                            if (val.ValueKind == JsonValueKind.True)
                            {
                                evalResult = true;
                            }
                            else if (val.ValueKind == JsonValueKind.False)
                            {
                                evalResult = false;
                            }
                            else
                            {
                                return false;
                            }
                        }
                        else if (val.ValueKind == JsonValueKind.String)
                        {
                            if (string.IsNullOrEmpty(val.GetString()))
                            {
                                return false;
                            }

                            evalResult = true;
                        }
                        else
                        {
                            evalResult = true;
                        }
                    }

                    results.Add(new TokenSearchValue(SpecialValues.System, (evalResult ?? false) ? "true" : "false", null));
                    continue;
                }

                if (branch.SpecialKind == DirectJsonSpecialKind.Self)
                {
                    EmitDirectLeaf(
                        root,
                        branch.TerminalFhirType,
                        branch.CanonicalLocation,
                        branch.PreResolvedCodeSystem,
                        searchParamType,
                        filterResourceReferences,
                        allowedReferenceResourceTypes,
                        singleAllowedResourceType,
                        results);
                    continue;
                }

                EvaluateDirectStep(
                    branch,
                    stepIndex: 0,
                    root,
                    searchParamType,
                    filterResourceReferences,
                    allowedReferenceResourceTypes,
                    singleAllowedResourceType,
                    results);
            }

            return true;
        }

        private void EvaluateDirectStep(
            DirectJsonBranch branch,
            int stepIndex,
            JsonElement current,
            SearchParamType searchParamType,
            bool filterResourceReferences,
            IReadOnlyList<string> allowedReferenceResourceTypes,
            string singleAllowedResourceType,
            List<ISearchValue> results)
        {
            DirectJsonStep[] steps = branch.Steps;
            DirectJsonStep step = steps[stepIndex];
            bool isLastStep = stepIndex == steps.Length - 1;

            switch (step.Kind)
            {
                case DirectJsonStepKind.Property:
                    if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(step.JsonKey, out JsonElement child))
                    {
                        return;
                    }

                    if (child.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in child.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Null)
                            {
                                continue;
                            }

                            if (isLastStep)
                            {
                                EmitDirectLeaf(
                                    item,
                                    branch.TerminalFhirType,
                                    branch.CanonicalLocation,
                                    branch.PreResolvedCodeSystem,
                                    searchParamType,
                                    filterResourceReferences,
                                    allowedReferenceResourceTypes,
                                    singleAllowedResourceType,
                                    results);
                            }
                            else
                            {
                                EvaluateDirectStep(
                                    branch,
                                    stepIndex + 1,
                                    item,
                                    searchParamType,
                                    filterResourceReferences,
                                    allowedReferenceResourceTypes,
                                    singleAllowedResourceType,
                                    results);
                            }
                        }
                    }
                    else if (child.ValueKind != JsonValueKind.Null)
                    {
                        if (isLastStep)
                        {
                            EmitDirectLeaf(
                                child,
                                branch.TerminalFhirType,
                                branch.CanonicalLocation,
                                branch.PreResolvedCodeSystem,
                                searchParamType,
                                filterResourceReferences,
                                allowedReferenceResourceTypes,
                                singleAllowedResourceType,
                                results);
                        }
                        else
                        {
                            EvaluateDirectStep(
                                branch,
                                stepIndex + 1,
                                child,
                                searchParamType,
                                filterResourceReferences,
                                allowedReferenceResourceTypes,
                                singleAllowedResourceType,
                                results);
                        }
                    }

                    break;

                case DirectJsonStepKind.ChoiceProperty:
                    if (current.ValueKind != JsonValueKind.Object)
                    {
                        return;
                    }

                    ChoiceCandidate[] candidates = step.ChoiceCandidates;
                    for (int c = 0; c < candidates.Length; c++)
                    {
                        ChoiceCandidate candidate = candidates[c];
                        if (!current.TryGetProperty(candidate.JsonKey, out JsonElement choiceVal) || choiceVal.ValueKind == JsonValueKind.Null)
                        {
                            continue;
                        }

                        if (isLastStep)
                        {
                            EmitDirectLeaf(
                                choiceVal,
                                candidate.FhirTypeName,
                                branch.CanonicalLocation,
                                candidate.PreResolvedCodeSystem,
                                searchParamType,
                                filterResourceReferences,
                                allowedReferenceResourceTypes,
                                singleAllowedResourceType,
                                results);
                        }
                        else
                        {
                            EvaluateDirectStep(
                                branch,
                                stepIndex + 1,
                                choiceVal,
                                searchParamType,
                                filterResourceReferences,
                                allowedReferenceResourceTypes,
                                singleAllowedResourceType,
                                results);
                        }

                        // A FHIR choice element has at most one concrete JSON property present per object.
                        break;
                    }

                    break;

                case DirectJsonStepKind.WhereResolveIs:
                    if (current.ValueKind != JsonValueKind.Object)
                    {
                        return;
                    }

                    string refStr = IgnixaJsonElementSearchValueExtractor.GetChildTrimmedString(current, "reference");
                    if (!_referenceResolver.TryResolveConcreteReference(refStr, out ReferenceSearchValue parsedRef))
                    {
                        return;
                    }

                    bool matchedType = false;
                    string[] allowedTypes = step.AllowedResolvedTypes;
                    for (int t = 0; t < allowedTypes.Length; t++)
                    {
                        if (string.Equals(parsedRef.ResourceType, allowedTypes[t], StringComparison.Ordinal))
                        {
                            matchedType = true;
                            break;
                        }
                    }

                    if (!matchedType)
                    {
                        return;
                    }

                    if (isLastStep)
                    {
                        if (searchParamType == SearchParamType.Reference &&
                            string.Equals(branch.TerminalFhirType, "Reference", StringComparison.Ordinal))
                        {
                            results.Add(parsedRef);
                        }
                        else
                        {
                            EmitDirectLeaf(
                                current,
                                branch.TerminalFhirType,
                                branch.CanonicalLocation,
                                branch.PreResolvedCodeSystem,
                                searchParamType,
                                filterResourceReferences,
                                allowedReferenceResourceTypes,
                                singleAllowedResourceType,
                                results);
                        }
                    }
                    else
                    {
                        EvaluateDirectStep(
                            branch,
                            stepIndex + 1,
                            current,
                            searchParamType,
                            filterResourceReferences,
                            allowedReferenceResourceTypes,
                            singleAllowedResourceType,
                            results);
                    }

                    break;

                case DirectJsonStepKind.WherePropertyEquals:
                    if (current.ValueKind != JsonValueKind.Object)
                    {
                        return;
                    }

                    string propVal = IgnixaJsonElementSearchValueExtractor.GetChildTrimmedString(current, step.JsonKey);
                    if (!string.Equals(propVal, step.ExpectedValue, StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (isLastStep)
                    {
                        EmitDirectLeaf(
                            current,
                            branch.TerminalFhirType,
                            branch.CanonicalLocation,
                            branch.PreResolvedCodeSystem,
                            searchParamType,
                            filterResourceReferences,
                            allowedReferenceResourceTypes,
                            singleAllowedResourceType,
                            results);
                    }
                    else
                    {
                        EvaluateDirectStep(
                            branch,
                            stepIndex + 1,
                            current,
                            searchParamType,
                            filterResourceReferences,
                            allowedReferenceResourceTypes,
                            singleAllowedResourceType,
                            results);
                    }

                    break;
            }
        }

        private void EmitDirectLeaf(
            JsonElement leaf,
            string fhirType,
            string canonicalLocation,
            string preResolvedCodeSystem,
            SearchParamType searchParamType,
            bool filterResourceReferences,
            IReadOnlyList<string> allowedReferenceResourceTypes,
            string singleAllowedResourceType,
            List<ISearchValue> results)
        {
            if (filterResourceReferences &&
                fhirType != null &&
                fhirType.Equals("ResourceReference", StringComparison.OrdinalIgnoreCase))
            {
                string rr = IgnixaJsonElementSearchValueExtractor.GetChildTrimmedString(leaf, "reference");
                if (rr == null || !ContainsTargetResourceType(allowedReferenceResourceTypes, rr))
                {
                    return;
                }
            }

            int startCount = results.Count;
            if (!_jsonExtractor.TryAppendSearchValues(leaf, fhirType, searchParamType, canonicalLocation, preResolvedCodeSystem, results))
            {
                _logger.LogWarning(
                    "The FHIR element '{ElementType}' is not supported.",
                    fhirType);
                return;
            }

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

        private static void CollectDirectNodes(DirectJsonBranch branch, JsonElement root, List<JsonElement> output)
        {
            if (branch.SpecialKind == DirectJsonSpecialKind.Self)
            {
                output.Add(root);
                return;
            }

            CollectDirectNodesStep(branch.Steps, 0, root, output);
        }

        private static void CollectDirectNodesStep(DirectJsonStep[] steps, int stepIndex, JsonElement current, List<JsonElement> output)
        {
            DirectJsonStep step = steps[stepIndex];
            bool isLastStep = stepIndex == steps.Length - 1;

            if (step.Kind == DirectJsonStepKind.Property)
            {
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(step.JsonKey, out JsonElement child))
                {
                    return;
                }

                if (child.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in child.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Null)
                        {
                            continue;
                        }

                        if (isLastStep)
                        {
                            output.Add(item);
                        }
                        else
                        {
                            CollectDirectNodesStep(steps, stepIndex + 1, item, output);
                        }
                    }
                }
                else if (child.ValueKind != JsonValueKind.Null)
                {
                    if (isLastStep)
                    {
                        output.Add(child);
                    }
                    else
                    {
                        CollectDirectNodesStep(steps, stepIndex + 1, child, output);
                    }
                }
            }
        }

        private DirectJsonPlan CompileDirectJsonPlan(
            List<Expression> activeBranches,
            string contextTypeKey,
            IType contextSchemaType,
            bool allowMultiBranchDelegates)
        {
            var directBranches = new List<DirectJsonBranch>(activeBranches.Count);
            bool allBranchesDirect = true;

            var requiredRootKeys = new HashSet<string>(StringComparer.Ordinal);
            bool rootKeysConstrained = true;

            for (int i = 0; i < activeBranches.Count; i++)
            {
                Expression branch = activeBranches[i];
                if (TryCompileDirectBranch(branch, contextTypeKey, contextSchemaType, out DirectJsonBranch directBranch))
                {
                    directBranches.Add(directBranch);
                    if (rootKeysConstrained)
                    {
                        if (!TryAddDirectBranchRootKeys(directBranch, requiredRootKeys))
                        {
                            rootKeysConstrained = false;
                        }
                    }
                }
                else
                {
                    allBranchesDirect = false;
                    if (rootKeysConstrained)
                    {
                        if (!TryAddFallbackBranchRootKeys(branch, contextTypeKey, contextSchemaType, requiredRootKeys))
                        {
                            rootKeysConstrained = false;
                        }
                    }
                }
            }

            // When allowMultiBranchDelegates is false (composite roots/components), multi-branch unions can only
            // execute directly without FHIRPath '|' deduplication when their first-step JSON keys are mutually disjoint
            // (so two branches can never traverse the same JSON element).
            DirectJsonBranch[] finalBranches = null;
            if (allBranchesDirect)
            {
                if (directBranches.Count == 1 || allowMultiBranchDelegates || AreBranchesDisjointByFirstStep(directBranches))
                {
                    finalBranches = directBranches.ToArray();
                }
            }

            string[] rootKeysArray = null;
            if (rootKeysConstrained)
            {
                rootKeysArray = new string[requiredRootKeys.Count];
                requiredRootKeys.CopyTo(rootKeysArray);
            }

            return new DirectJsonPlan(rootKeysArray, finalBranches);
        }

        private static bool AreBranchesDisjointByFirstStep(List<DirectJsonBranch> branches)
        {
            bool seenSelf = false;
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < branches.Count; i++)
            {
                DirectJsonBranch b = branches[i];
                if (b.SpecialKind == DirectJsonSpecialKind.Self)
                {
                    // The root JSON object can never equal any of its own child JSON property values.
                    if (seenSelf)
                    {
                        return false;
                    }

                    seenSelf = true;
                    continue;
                }

                if (b.SpecialKind != DirectJsonSpecialKind.None || b.Steps is null || b.Steps.Length == 0)
                {
                    return false;
                }

                DirectJsonStep first = b.Steps[0];
                if (first.Kind == DirectJsonStepKind.Property)
                {
                    if (!seenKeys.Add(first.JsonKey))
                    {
                        return false;
                    }
                }
                else if (first.Kind == DirectJsonStepKind.ChoiceProperty)
                {
                    for (int c = 0; c < first.ChoiceCandidates.Length; c++)
                    {
                        if (!seenKeys.Add(first.ChoiceCandidates[c].JsonKey))
                        {
                            return false;
                        }
                    }
                }
                else
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryAddDirectBranchRootKeys(DirectJsonBranch branch, HashSet<string> keys)
        {
            if (branch.SpecialKind != DirectJsonSpecialKind.None || branch.Steps is null || branch.Steps.Length == 0)
            {
                return false;
            }

            DirectJsonStep first = branch.Steps[0];
            if (first.Kind == DirectJsonStepKind.Property)
            {
                if (string.Equals(first.JsonKey, "meta", StringComparison.Ordinal))
                {
                    return false;
                }

                keys.Add(first.JsonKey);
                return true;
            }

            if (first.Kind == DirectJsonStepKind.ChoiceProperty)
            {
                for (int i = 0; i < first.ChoiceCandidates.Length; i++)
                {
                    keys.Add(first.ChoiceCandidates[i].JsonKey);
                }

                return true;
            }

            return false;
        }

        private bool TryAddFallbackBranchRootKeys(
            Expression branch,
            string contextTypeKey,
            IType contextSchemaType,
            HashSet<string> keys)
        {
            string firstChildName = TryGetFirstChildNameOnContext(branch, contextTypeKey);
            if (string.IsNullOrEmpty(firstChildName) || string.Equals(firstChildName, "meta", StringComparison.Ordinal))
            {
                return false;
            }

            IType childDef = FindSchemaChild(contextSchemaType, firstChildName);
            if (childDef is null)
            {
                return false;
            }

            if (childDef.Info.IsChoiceElement)
            {
                if (childDef is not ITypeExtended ext || ext.Types is null || ext.Types.Count == 0)
                {
                    return false;
                }

                for (int i = 0; i < ext.Types.Count; i++)
                {
                    string typeCode = ext.Types[i].Code;
                    string jsonKey = BuildChoiceJsonKey(firstChildName, typeCode);
                    keys.Add(jsonKey);

                    IType candidateType = _schemaContext.Schema.GetTypeDefinition(typeCode);
                    if (candidateType is null || candidateType.Info.IsPrimitive)
                    {
                        keys.Add("_" + jsonKey);
                    }
                }

                return true;
            }

            keys.Add(firstChildName);
            if (childDef.Info.IsPrimitive)
            {
                // Primitive-only extensions live under the companion "_<name>" JSON property.
                keys.Add("_" + firstChildName);
            }

            return true;
        }

        private static string TryGetFirstChildNameOnContext(Expression branch, string contextTypeKey)
        {
            // Collect strict-on-empty chain from root to outermost node.
            var chain = new List<Expression>(8);
            Expression current = branch;
            while (current is not null)
            {
                switch (current)
                {
                    case ParenthesizedExpression paren:
                        current = paren.InnerExpression;
                        break;
                    case BinaryExpression binary when string.Equals(binary.Operator, "as", StringComparison.Ordinal):
                        chain.Add(binary);
                        current = binary.Left;
                        break;
                    case BinaryExpression:
                        return null;
                    case IndexerExpression indexer:
                        chain.Add(indexer);
                        current = indexer.Collection;
                        break;
                    case ChildExpression child:
                        chain.Add(child);
                        current = child.Focus;
                        break;
                    case FunctionCallExpression func when func.Focus is not null && StrictOnEmptyFunctions.Contains(func.FunctionName):
                        chain.Add(func);
                        current = func.Focus;
                        break;
                    case PropertyAccessExpression prop:
                        chain.Add(prop);
                        current = prop.Focus;
                        break;
                    case ScopeExpression scope when string.Equals(scope.ScopeName, "that", StringComparison.Ordinal):
                        current = null;
                        break;
                    default:
                        return null;
                }
            }

            if (chain.Count == 0)
            {
                return null;
            }

            // Walk from innermost (root) outward, skipping an optional leading resource type identifier.
            int idx = chain.Count - 1;
            if (chain[idx] is PropertyAccessExpression rootProp && rootProp.Focus is null)
            {
                if (string.Equals(rootProp.PropertyName, contextTypeKey, StringComparison.Ordinal) ||
                    rootProp.PropertyName is "Resource" or "DomainResource")
                {
                    idx--;
                }
                else
                {
                    return rootProp.PropertyName;
                }
            }

            if (idx < 0)
            {
                return null;
            }

            return chain[idx] switch
            {
                ChildExpression c => c.ChildName,
                PropertyAccessExpression p => p.PropertyName,
                FunctionCallExpression f when string.Equals(f.FunctionName, "extension", StringComparison.Ordinal) => "extension",
                _ => null,
            };
        }

        private bool TryCompileDirectBranch(
            Expression branch,
            string contextTypeKey,
            IType contextSchemaType,
            out DirectJsonBranch compiledBranch)
        {
            compiledBranch = null;

            if (TryCompileChoiceExistsAndNotFalse(branch, contextTypeKey, contextSchemaType, out compiledBranch))
            {
                return true;
            }

            // Unwind AST into linear left-to-right chain.
            var nodes = new List<Expression>(8);
            Expression current = branch;
            while (current is not null)
            {
                switch (current)
                {
                    case ParenthesizedExpression paren:
                        current = paren.InnerExpression;
                        break;
                    case PropertyAccessExpression prop:
                        nodes.Add(prop);
                        current = prop.Focus;
                        break;
                    case ChildExpression child:
                        nodes.Add(child);
                        current = child.Focus;
                        break;
                    case BinaryExpression binary when string.Equals(binary.Operator, "as", StringComparison.Ordinal):
                        nodes.Add(binary);
                        current = binary.Left;
                        break;
                    case FunctionCallExpression func when func.Focus is not null && func.FunctionName is "as" or "ofType" or "where":
                        nodes.Add(func);
                        current = func.Focus;
                        break;
                    case ScopeExpression scope when string.Equals(scope.ScopeName, "that", StringComparison.Ordinal):
                        current = null;
                        break;
                    default:
                        return false;
                }
            }

            if (nodes.Count == 0)
            {
                return false;
            }

            nodes.Reverse();

            int startIdx = 0;
            bool isTopLevelResource = contextTypeKey.IndexOf('.', StringComparison.Ordinal) < 0;
            if (nodes[0] is PropertyAccessExpression firstProp && firstProp.Focus is null)
            {
                if (isTopLevelResource &&
                    (string.Equals(firstProp.PropertyName, contextTypeKey, StringComparison.Ordinal) ||
                     firstProp.PropertyName is "Resource" or "DomainResource"))
                {
                    startIdx = 1;
                }
            }

            // Expression is just the resource type itself (e.g., composite root "Observation").
            if (startIdx == nodes.Count)
            {
                compiledBranch = new DirectJsonBranch(
                    DirectJsonSpecialKind.Self,
                    Array.Empty<DirectJsonStep>(),
                    terminalFhirType: contextTypeKey,
                    canonicalLocation: contextTypeKey,
                    preResolvedCodeSystem: null,
                    terminalSchemaType: contextSchemaType,
                    terminalSchemaPath: contextTypeKey);
                return true;
            }

            var steps = new List<DirectJsonStep>(nodes.Count - startIdx);
            IType currentType = contextSchemaType;
            string currentFhirType = contextTypeKey;
            string canonicalPath = contextTypeKey;
            bool currentIsMultiChoice = false;
            ChoiceCandidate[] pendingMultiChoice = null;

            for (int i = startIdx; i < nodes.Count; i++)
            {
                Expression node = nodes[i];

                if (node is PropertyAccessExpression or ChildExpression)
                {
                    if (currentIsMultiChoice)
                    {
                        // Cannot traverse further past an un-narrowed multi-candidate choice element.
                        return false;
                    }

                    // Do not traverse through primitive elements (primitive extensions live under "_<name>").
                    if (currentType is null || currentType.Info.IsPrimitive)
                    {
                        return false;
                    }

                    // Do not traverse through abstract polymorphic Resource/DomainResource elements (e.g., Bundle.entry.resource).
                    if (i > startIdx && currentFhirType is "Resource" or "DomainResource")
                    {
                        return false;
                    }

                    string propName = node is ChildExpression childExpr ? childExpr.ChildName : ((PropertyAccessExpression)node).PropertyName;
                    IType childDef = FindSchemaChild(currentType, propName);
                    if (childDef is null)
                    {
                        return false;
                    }

                    canonicalPath = $"{canonicalPath}.{propName}";

                    if (childDef.Info.IsChoiceElement)
                    {
                        if (childDef is not ITypeExtended ext || ext.Types is null || ext.Types.Count == 0)
                        {
                            return false;
                        }

                        var candidates = new ChoiceCandidate[ext.Types.Count];
                        for (int c = 0; c < ext.Types.Count; c++)
                        {
                            string typeCode = ext.Types[c].Code;
                            string jsonKey = BuildChoiceJsonKey(propName, typeCode);
                            string preResolved = TryPreResolveCodeSystem(typeCode, canonicalPath);
                            candidates[c] = new ChoiceCandidate(jsonKey, typeCode, preResolved);
                        }

                        steps.Add(DirectJsonStep.Choice(candidates));
                        currentType = null;
                        currentFhirType = null;
                        currentIsMultiChoice = candidates.Length > 1;
                        pendingMultiChoice = candidates;

                        if (candidates.Length == 1)
                        {
                            currentFhirType = candidates[0].FhirTypeName;
                            currentType = _schemaContext.Schema.GetTypeDefinition(currentFhirType);
                        }
                    }
                    else
                    {
                        if (!TryResolveChildType(currentType, propName, childDef, out IType nextType, out string nextFhirType))
                        {
                            return false;
                        }

                        steps.Add(DirectJsonStep.Property(propName));
                        currentType = nextType;
                        currentFhirType = nextFhirType;
                        currentIsMultiChoice = false;
                        pendingMultiChoice = null;
                    }
                }
                else if (TryExtractTypeFilter(node, out string targetTypeName))
                {
                    if (pendingMultiChoice is not null)
                    {
                        // Narrow the preceding ChoiceProperty step to matching candidate(s).
                        if (!TryNarrowChoiceCandidates(pendingMultiChoice, targetTypeName, !_converterManager.IsR5, out ChoiceCandidate[] narrowed))
                        {
                            return false;
                        }

                        if (narrowed.Length == 0)
                        {
                            return false;
                        }

                        steps[steps.Count - 1] = DirectJsonStep.Choice(narrowed);
                        pendingMultiChoice = narrowed;
                        if (narrowed.Length == 1)
                        {
                            currentIsMultiChoice = false;
                            currentFhirType = narrowed[0].FhirTypeName;
                            currentType = _schemaContext.Schema.GetTypeDefinition(currentFhirType);
                        }
                        else
                        {
                            currentIsMultiChoice = true;
                            currentType = null;
                            currentFhirType = null;
                        }
                    }
                    else if (!string.IsNullOrEmpty(currentFhirType))
                    {
                        // Exact type match on a non-choice element is a no-op; subtype/supertype mismatches fall back.
                        if (!string.Equals(currentFhirType, targetTypeName, StringComparison.Ordinal))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        return false;
                    }
                }
                else if (node is FunctionCallExpression whereFunc &&
                    string.Equals(whereFunc.FunctionName, "where", StringComparison.Ordinal) &&
                    whereFunc.Arguments.Count == 1)
                {
                    if (currentIsMultiChoice)
                    {
                        return false;
                    }

                    Expression predicate = UnwrapParens(whereFunc.Arguments[0]);
                    if (string.Equals(currentFhirType, "Reference", StringComparison.Ordinal) &&
                        TryExtractResolveIsTypes(predicate, out string[] allowedResolvedTypes))
                    {
                        steps.Add(DirectJsonStep.WhereResolveIs(allowedResolvedTypes));
                    }
                    else if (currentType is not null &&
                        TryExtractPropertyEquals(predicate, currentType, out string filterProp, out string expectedVal))
                    {
                        steps.Add(DirectJsonStep.WherePropertyEquals(filterProp, expectedVal));
                    }
                    else
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }
            }

            if (steps.Count == 0)
            {
                return false;
            }

            DirectJsonSpecialKind specialKind = DirectJsonSpecialKind.None;
            if (isTopLevelResource &&
                steps.Count == 2 &&
                steps[0].Kind == DirectJsonStepKind.Property &&
                string.Equals(steps[0].JsonKey, "meta", StringComparison.Ordinal) &&
                steps[1].Kind == DirectJsonStepKind.Property)
            {
                if (string.Equals(steps[1].JsonKey, "lastUpdated", StringComparison.Ordinal))
                {
                    specialKind = DirectJsonSpecialKind.MetaLastUpdated;
                }
                else if (string.Equals(steps[1].JsonKey, "versionId", StringComparison.Ordinal))
                {
                    specialKind = DirectJsonSpecialKind.MetaVersionId;
                }
            }

            string terminalPreResolved = currentFhirType is not null
                ? TryPreResolveCodeSystem(currentFhirType, canonicalPath)
                : null;

            compiledBranch = new DirectJsonBranch(
                specialKind,
                steps.ToArray(),
                terminalFhirType: currentFhirType,
                canonicalLocation: canonicalPath,
                preResolvedCodeSystem: terminalPreResolved,
                terminalSchemaType: currentType,
                terminalSchemaPath: canonicalPath);
            return true;
        }

        private string TryPreResolveCodeSystem(string fhirType, string canonicalPath)
        {
            if (fhirType is not ("code" or "codeOfT" or "System.Code"))
            {
                return null;
            }

            // Only pre-resolve against the concrete immutable CodeSystemResolver so unit-test mocks
            // of ICodeSystemResolver continue to be invoked dynamically per extraction.
            if (_converterManager.CodeSystemResolver is CodeSystemResolver concreteResolver)
            {
                try
                {
                    return concreteResolver.ResolveSystem(canonicalPath) ?? string.Empty;
                }
                catch (InvalidOperationException)
                {
                    return null;
                }
            }

            return null;
        }

        private static bool TryCompileChoiceExistsAndNotFalse(
            Expression branch,
            string contextTypeKey,
            IType contextSchemaType,
            out DirectJsonBranch compiledBranch)
        {
            compiledBranch = null;
            if (contextSchemaType is null || contextTypeKey.Contains('.', StringComparison.Ordinal))
            {
                return false;
            }

            // Matches "<Resource>.<choice>.exists() and <Resource>.<choice> != false" (e.g., Patient.deceased).
            if (UnwrapParens(branch) is not BinaryExpression andExpr ||
                !string.Equals(andExpr.Operator, "and", StringComparison.Ordinal))
            {
                return false;
            }

            if (UnwrapParens(andExpr.Left) is not FunctionCallExpression existsFunc ||
                !string.Equals(existsFunc.FunctionName, "exists", StringComparison.Ordinal) ||
                existsFunc.Arguments.Count != 0 ||
                existsFunc.Focus is null)
            {
                return false;
            }

            if (UnwrapParens(andExpr.Right) is not BinaryExpression neqExpr ||
                !string.Equals(neqExpr.Operator, "!=", StringComparison.Ordinal))
            {
                return false;
            }

            if (UnwrapParens(neqExpr.Right) is not ConstantExpression { Value: false })
            {
                return false;
            }

            string leftProp = TryExtractSingleRootPropertyName(existsFunc.Focus, contextTypeKey);
            string rightProp = TryExtractSingleRootPropertyName(neqExpr.Left, contextTypeKey);
            if (string.IsNullOrEmpty(leftProp) || !string.Equals(leftProp, rightProp, StringComparison.Ordinal))
            {
                return false;
            }

            IType childDef = FindSchemaChild(contextSchemaType, leftProp);
            if (childDef is null || !childDef.Info.IsChoiceElement ||
                childDef is not ITypeExtended ext || ext.Types is null || ext.Types.Count == 0)
            {
                return false;
            }

            string canonicalPath = $"{contextTypeKey}.{leftProp}";
            var candidates = new ChoiceCandidate[ext.Types.Count];
            for (int c = 0; c < ext.Types.Count; c++)
            {
                string typeCode = ext.Types[c].Code;
                string jsonKey = BuildChoiceJsonKey(leftProp, typeCode);
                candidates[c] = new ChoiceCandidate(jsonKey, typeCode, null);
            }

            compiledBranch = new DirectJsonBranch(
                DirectJsonSpecialKind.ChoiceExistsAndNotFalse,
                new[] { DirectJsonStep.Choice(candidates) },
                terminalFhirType: "boolean",
                canonicalLocation: canonicalPath,
                preResolvedCodeSystem: null,
                terminalSchemaType: null,
                terminalSchemaPath: null);
            return true;
        }

        private static string TryExtractSingleRootPropertyName(Expression expr, string resourceType)
        {
            expr = UnwrapParens(expr);
            if (expr is ChildExpression child &&
                UnwrapParens(child.Focus) is PropertyAccessExpression rootProp &&
                rootProp.Focus is null &&
                (string.Equals(rootProp.PropertyName, resourceType, StringComparison.Ordinal) ||
                 rootProp.PropertyName is "Resource" or "DomainResource"))
            {
                return child.ChildName;
            }

            if (expr is PropertyAccessExpression directProp &&
                (directProp.Focus is null ||
                 (UnwrapParens(directProp.Focus) is ScopeExpression scope && string.Equals(scope.ScopeName, "that", StringComparison.Ordinal))))
            {
                return directProp.PropertyName;
            }

            return null;
        }

        private bool TryResolveChildType(IType parentType, string childName, IType childDef, out IType nextType, out string nextFhirType)
        {
            nextType = null;
            nextFhirType = null;

            var ext = childDef as ITypeExtended;
            if (!string.IsNullOrEmpty(ext?.ContentReference))
            {
                string targetRef = ext.ContentReference.TrimStart('#');
                IType resolvedRef = _schemaContext.Schema.GetTypeDefinition(targetRef);
                if (resolvedRef is null)
                {
                    return false;
                }

                nextType = resolvedRef;
                nextFhirType = resolvedRef.Info.Name;
                return true;
            }

            string typeName = ext?.DefaultTypeName;
            if (string.IsNullOrEmpty(typeName) && ext?.Types is { Count: > 0 })
            {
                typeName = ext.Types[0].Code;
            }

            if (string.IsNullOrEmpty(typeName))
            {
                if (childDef.Children.Count > 0)
                {
                    nextType = childDef;
                    nextFhirType = "BackboneElement";
                    return true;
                }

                return false;
            }

            nextFhirType = typeName;

            if (typeName is "BackboneElement" or "BackboneType" or "Element" &&
                parentType is not null &&
                _schemaContext.Schema.GetTypeDefinition($"{parentType.Info.Name}.{childName}") is IType backbone)
            {
                nextType = backbone;
                return true;
            }

            if (childDef.Children.Count > 0)
            {
                nextType = childDef;
                return true;
            }

            nextType = _schemaContext.Schema.GetTypeDefinition(typeName) ?? childDef;
            return true;
        }

        private static IType FindSchemaChild(IType parent, string childName)
        {
            if (parent is null)
            {
                return null;
            }

            IReadOnlyList<IType> children = parent.Children;
            for (int i = 0; i < children.Count; i++)
            {
                if (string.Equals(children[i].Info.Name, childName, StringComparison.Ordinal))
                {
                    return children[i];
                }
            }

            return null;
        }

        private static string BuildChoiceJsonKey(string baseName, string typeCode)
        {
            if (string.IsNullOrEmpty(typeCode))
            {
                return baseName;
            }

            char first = char.ToUpperInvariant(typeCode[0]);
            return string.Concat(baseName, new ReadOnlySpan<char>(ref first), typeCode.AsSpan(1));
        }

        private static bool TryExtractTypeFilter(Expression node, out string targetTypeName)
        {
            targetTypeName = null;

            if (node is BinaryExpression binary &&
                string.Equals(binary.Operator, "as", StringComparison.Ordinal))
            {
                Expression rhs = UnwrapParens(binary.Right);
                if (rhs is ConstantExpression c && c.Value is string cs)
                {
                    targetTypeName = cs;
                    return true;
                }

                if (rhs is IdentifierExpression id)
                {
                    targetTypeName = id.Name;
                    return true;
                }

                return false;
            }

            if (node is FunctionCallExpression func &&
                func.FunctionName is "as" or "ofType" &&
                func.Arguments.Count == 1)
            {
                Expression arg = UnwrapParens(func.Arguments[0]);
                if (arg is IdentifierExpression id)
                {
                    targetTypeName = id.Name;
                    return true;
                }

                if (arg is ConstantExpression c && c.Value is string cs)
                {
                    targetTypeName = cs;
                    return true;
                }

                if (arg is PropertyAccessExpression p && p.Focus is null)
                {
                    targetTypeName = p.PropertyName;
                    return true;
                }
            }

            return false;
        }

        private static bool TryNarrowChoiceCandidates(
            ChoiceCandidate[] candidates,
            string targetTypeName,
            bool allowSystemTypeAliases,
            out ChoiceCandidate[] narrowed)
        {
            narrowed = null;
            string normalizedTarget = allowSystemTypeAliases ? NormalizeFhirPathTypeAlias(targetTypeName) : targetTypeName;
            var matches = new List<ChoiceCandidate>(2);

            for (int i = 0; i < candidates.Length; i++)
            {
                string candidateType = candidates[i].FhirTypeName;
                if (string.Equals(candidateType, normalizedTarget, StringComparison.Ordinal))
                {
                    matches.Add(candidates[i]);
                }
                else if (CouldBeFhirSubtypeOf(candidateType, normalizedTarget))
                {
                    // Fall back to IElement FHIRPath when inheritance between candidate and target applies
                    // (e.g., Age as Quantity) so subtype semantics remain 100% identical to Ignixa's evaluator.
                    return false;
                }
            }

            narrowed = matches.ToArray();
            return true;
        }

        private static string NormalizeFhirPathTypeAlias(string typeName)
        {
            return typeName switch
            {
                "DateTime" => "dateTime",
                "Date" => "date",
                "Time" => "time",
                "String" => "string",
                "Boolean" => "boolean",
                "Integer" => "integer",
                "Decimal" => "decimal",
                _ => typeName,
            };
        }

        private static bool CouldBeFhirSubtypeOf(string candidateType, string targetType)
        {
            return targetType switch
            {
                "Quantity" => candidateType is "Age" or "Count" or "Distance" or "Duration" or "SimpleQuantity" or "MoneyQuantity",
                "string" => candidateType is "code" or "id" or "markdown",
                "uri" => candidateType is "url" or "canonical" or "oid" or "uuid",
                "integer" => candidateType is "positiveInt" or "unsignedInt",
                "dateTime" => candidateType is "instant" or "date",
                "Element" or "DataType" or "BackboneElement" or "Resource" or "DomainResource" or "Base" or "Any" => true,
                _ => false,
            };
        }

        private bool TryExtractResolveIsTypes(Expression predicate, out string[] allowedTypes)
        {
            allowedTypes = null;
            var collected = new List<string>(2);
            if (!CollectResolveIsTypes(predicate, collected) || collected.Count == 0)
            {
                return false;
            }

            allowedTypes = collected.ToArray();
            return true;
        }

        private bool CollectResolveIsTypes(Expression expr, List<string> types)
        {
            expr = UnwrapParens(expr);
            if (expr is BinaryExpression bin)
            {
                if (string.Equals(bin.Operator, "or", StringComparison.Ordinal))
                {
                    return CollectResolveIsTypes(bin.Left, types) && CollectResolveIsTypes(bin.Right, types);
                }

                if (string.Equals(bin.Operator, "is", StringComparison.Ordinal))
                {
                    Expression lhs = UnwrapParens(bin.Left);
                    Expression rhs = UnwrapParens(bin.Right);
                    if (lhs is FunctionCallExpression resolveFunc &&
                        string.Equals(resolveFunc.FunctionName, "resolve", StringComparison.Ordinal) &&
                        resolveFunc.Arguments.Count == 0 &&
                        (resolveFunc.Focus is null || (resolveFunc.Focus is ScopeExpression scope && string.Equals(scope.ScopeName, "that", StringComparison.Ordinal))))
                    {
                        string targetType = rhs switch
                        {
                            ConstantExpression c when c.Value is string s => s,
                            IdentifierExpression id => id.Name,
                            _ => null,
                        };

                        if (!string.IsNullOrEmpty(targetType) && _schemaContext.IsConcreteResourceType(targetType))
                        {
                            types.Add(targetType);
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        private static bool TryExtractPropertyEquals(Expression predicate, IType currentType, out string propertyName, out string expectedValue)
        {
            propertyName = null;
            expectedValue = null;

            predicate = UnwrapParens(predicate);
            if (predicate is not BinaryExpression bin || !string.Equals(bin.Operator, "=", StringComparison.Ordinal))
            {
                return false;
            }

            Expression lhs = UnwrapParens(bin.Left);
            Expression rhs = UnwrapParens(bin.Right);

            string prop = TryGetSimpleLocalPropertyName(lhs);
            string literal = rhs is ConstantExpression rc ? rc.Value as string : null;
            if (prop is null || literal is null)
            {
                prop = TryGetSimpleLocalPropertyName(rhs);
                literal = lhs is ConstantExpression lc ? lc.Value as string : null;
            }

            if (prop is null || literal is null || prop is "versionId" or "lastUpdated")
            {
                return false;
            }

            IType childDef = FindSchemaChild(currentType, prop);
            if (childDef is null || childDef.IsCollection || !childDef.Info.IsPrimitive || childDef.Info.IsChoiceElement)
            {
                return false;
            }

            string childTypeName = (childDef as ITypeExtended)?.DefaultTypeName;
            if (childTypeName is not ("code" or "string" or "uri" or "url" or "canonical" or "id" or "oid"))
            {
                return false;
            }

            propertyName = prop;
            expectedValue = literal;
            return true;
        }

        private static string TryGetSimpleLocalPropertyName(Expression expr)
        {
            return expr switch
            {
                PropertyAccessExpression p when p.Focus is null => p.PropertyName,
                ChildExpression c when c.Focus is ScopeExpression s && string.Equals(s.ScopeName, "that", StringComparison.Ordinal) => c.ChildName,
                _ => null,
            };
        }

        private static Expression UnwrapParens(Expression expr)
        {
            while (expr is ParenthesizedExpression paren)
            {
                expr = paren.InnerExpression;
            }

            return expr;
        }

        private static void FlattenTopLevelUnion(Expression expression, List<Expression> branches)
        {
            while (expression is ParenthesizedExpression paren)
            {
                expression = paren.InnerExpression;
            }

            if (expression is BinaryExpression binary && string.Equals(binary.Operator, "|", StringComparison.Ordinal))
            {
                FlattenTopLevelUnion(binary.Left, branches);
                FlattenTopLevelUnion(binary.Right, branches);
                return;
            }

            branches.Add(expression);
        }

        private bool IsBranchGuaranteedEmptyForResourceType(Expression branch, string resourceType)
        {
            string leadingIdentifier = TryGetStrictLeadingIdentifier(branch);
            if (string.IsNullOrEmpty(leadingIdentifier)
                || string.Equals(leadingIdentifier, resourceType, StringComparison.Ordinal)
                || leadingIdentifier is "Resource" or "DomainResource")
            {
                return false;
            }

            if (!_schemaContext.IsConcreteResourceType(leadingIdentifier))
            {
                return false;
            }

            // Guard against any hypothetical property on the target resource sharing a concrete resource type name.
            IType currentResourceType = _schemaContext.Schema.GetTypeDefinition(resourceType);
            if (currentResourceType is not null)
            {
                foreach (IType child in currentResourceType.Children)
                {
                    if (string.Equals(child.Info.Name, leadingIdentifier, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static string TryGetStrictLeadingIdentifier(Expression expression)
        {
            Expression current = expression;
            while (current is not null)
            {
                switch (current)
                {
                    case ParenthesizedExpression paren:
                        current = paren.InnerExpression;
                        break;
                    case BinaryExpression binary when string.Equals(binary.Operator, "as", StringComparison.Ordinal):
                        current = binary.Left;
                        break;
                    case BinaryExpression:
                        return null;
                    case IndexerExpression indexer:
                        current = indexer.Collection;
                        break;
                    case ChildExpression child:
                        current = child.Focus;
                        break;
                    case FunctionCallExpression func when func.Focus is not null && StrictOnEmptyFunctions.Contains(func.FunctionName):
                        current = func.Focus;
                        break;
                    case PropertyAccessExpression prop when prop.Focus is null:
                        return prop.PropertyName;
                    case PropertyAccessExpression prop:
                        current = prop.Focus;
                        break;
                    default:
                        return null;
                }
            }

            return null;
        }

        private static IEnumerator<IElement> GetEnumeratorOrThrow(IEnumerable<IElement> values, Uri searchParameterUrl)
        {
            try
            {
                return values.GetEnumerator();
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                throw new SearchParameterEvaluationException(searchParameterUrl, ex);
            }
        }

        private static bool TryMoveNextOrThrow(IEnumerator<IElement> enumerator, Uri searchParameterUrl, out IElement current)
        {
            try
            {
                if (!enumerator.MoveNext())
                {
                    current = null;
                    return false;
                }

                current = enumerator.Current;
                return true;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                throw new SearchParameterEvaluationException(searchParameterUrl, ex);
            }
        }

        private readonly record struct ExpressionCacheKey(string ContextTypeKey, string Expression, bool AllowMultiBranchDelegates);

        private readonly record struct ChoiceCandidate(string JsonKey, string FhirTypeName, string PreResolvedCodeSystem);

        private readonly struct DirectJsonStep
        {
            private DirectJsonStep(
                DirectJsonStepKind kind,
                string jsonKey,
                ChoiceCandidate[] choiceCandidates,
                string[] allowedResolvedTypes,
                string expectedValue)
            {
                Kind = kind;
                JsonKey = jsonKey;
                ChoiceCandidates = choiceCandidates;
                AllowedResolvedTypes = allowedResolvedTypes;
                ExpectedValue = expectedValue;
            }

            public DirectJsonStepKind Kind { get; }

            public string JsonKey { get; }

            public ChoiceCandidate[] ChoiceCandidates { get; }

            public string[] AllowedResolvedTypes { get; }

            public string ExpectedValue { get; }

            public static DirectJsonStep Property(string jsonKey) =>
                new(DirectJsonStepKind.Property, jsonKey, null, null, null);

            public static DirectJsonStep Choice(ChoiceCandidate[] candidates) =>
                new(DirectJsonStepKind.ChoiceProperty, null, candidates, null, null);

            public static DirectJsonStep WhereResolveIs(string[] allowedResolvedTypes) =>
                new(DirectJsonStepKind.WhereResolveIs, null, null, allowedResolvedTypes, null);

            public static DirectJsonStep WherePropertyEquals(string propertyName, string expectedValue) =>
                new(DirectJsonStepKind.WherePropertyEquals, propertyName, null, null, expectedValue);
        }

        private sealed class DirectJsonBranch
        {
            public DirectJsonBranch(
                DirectJsonSpecialKind specialKind,
                DirectJsonStep[] steps,
                string terminalFhirType,
                string canonicalLocation,
                string preResolvedCodeSystem,
                IType terminalSchemaType,
                string terminalSchemaPath)
            {
                SpecialKind = specialKind;
                Steps = steps;
                TerminalFhirType = terminalFhirType;
                CanonicalLocation = canonicalLocation;
                PreResolvedCodeSystem = preResolvedCodeSystem;
                TerminalSchemaType = terminalSchemaType;
                TerminalSchemaPath = terminalSchemaPath;
            }

            public DirectJsonSpecialKind SpecialKind { get; }

            public DirectJsonStep[] Steps { get; }

            public string TerminalFhirType { get; }

            public string CanonicalLocation { get; }

            public string PreResolvedCodeSystem { get; }

            public IType TerminalSchemaType { get; }

            public string TerminalSchemaPath { get; }
        }

        private sealed class DirectJsonPlan
        {
            public DirectJsonPlan(string[] requiredRootJsonKeys, DirectJsonBranch[] branches)
            {
                RequiredRootJsonKeys = requiredRootJsonKeys;
                Branches = branches;
            }

            public string[] RequiredRootJsonKeys { get; }

            public DirectJsonBranch[] Branches { get; }
        }

        private sealed class CompiledExpression
        {
            private static readonly CompiledExpression EmptyInstance = new(null, null, null, null, isEmpty: true, isFailed: false);
            private static readonly CompiledExpression FailedInstance = new(null, null, null, null, isEmpty: true, isFailed: true);

            private CompiledExpression(
                Expression ast,
                Func<IElement, EvaluationContext, IEnumerable<IElement>> compiledDelegate,
                Func<IElement, EvaluationContext, IEnumerable<IElement>>[] branchDelegates,
                DirectJsonPlan directPlan,
                bool isEmpty,
                bool isFailed)
            {
                Ast = ast;
                CompiledDelegate = compiledDelegate;
                BranchDelegates = branchDelegates;
                DirectPlan = directPlan;
                IsEmpty = isEmpty;
                IsFailed = isFailed;
            }

            public Expression Ast { get; }

            public Func<IElement, EvaluationContext, IEnumerable<IElement>> CompiledDelegate { get; }

            public Func<IElement, EvaluationContext, IEnumerable<IElement>>[] BranchDelegates { get; }

            public DirectJsonPlan DirectPlan { get; }

            public bool IsEmpty { get; }

            public bool IsFailed { get; }

            public static CompiledExpression Empty() => EmptyInstance;

            public static CompiledExpression Failed() => FailedInstance;

            public static CompiledExpression Single(
                Expression ast,
                Func<IElement, EvaluationContext, IEnumerable<IElement>> compiledDelegate,
                DirectJsonPlan directPlan)
            {
                EnsureArg.IsNotNull(ast, nameof(ast));
                return new CompiledExpression(ast, compiledDelegate, null, directPlan, isEmpty: false, isFailed: false);
            }

            public static CompiledExpression Branches(
                Func<IElement, EvaluationContext, IEnumerable<IElement>>[] branchDelegates,
                DirectJsonPlan directPlan)
            {
                EnsureArg.IsNotNull(branchDelegates, nameof(branchDelegates));
                return new CompiledExpression(null, null, branchDelegates, directPlan, isEmpty: false, isFailed: false);
            }
        }
    }
}
