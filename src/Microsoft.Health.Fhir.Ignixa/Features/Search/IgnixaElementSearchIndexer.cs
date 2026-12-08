// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using EnsureThat;
using Ignixa.Abstractions;
using Ignixa.FhirPath.Evaluation;
using Ignixa.FhirPath.Expressions;
using Ignixa.FhirPath.Parser;
using Ignixa.Serialization.SourceNodes;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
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
    /// <see cref="IElement"/> (and directly over <see cref="JsonElement"/> via <see cref="JsonElementElement"/>
    /// during import) and converts results through <see cref="IgnixaElementToSearchValueConverterManager"/>.
    /// </summary>
    public sealed class IgnixaElementSearchIndexer : IIgnixaElementSearchIndexer
    {
        private const int ExpressionCacheCapacity = 8192;

        // Only functions that are strictly empty-preserving (f({}) = {}) may be traversed when
        // checking whether a top-level union branch is statically empty for the current resource type
        // or requires a root JSON property to be present. Non-strict functions such as empty(), exists(),
        // count(), and hasValue() are intentionally excluded.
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

        // Subset of StrictOnEmptyFunctions whose output items come directly from the focus collection
        // without changing element context. Walking right-to-left past these preserves the trailing
        // child property name; re-rooting functions (select, resolve) must clear it, and extension()
        // explicitly maps to the "extension" child property on its focus.
        private static readonly HashSet<string> StrictFocusPreservingFunctions = new(StringComparer.Ordinal)
        {
            "where",
            "ofType",
            "as",
            "first",
            "last",
            "tail",
            "skip",
            "take",
            "single",
            "distinct",
        };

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

            _delegateCompiler = new FhirPathDelegateCompiler(_evaluator);
            _instanceCreator = new SourceNodeInstanceFactory(_schemaContext.Schema).Create;
            _elementResolver = _referenceResolver.Resolve;
        }

        /// <inheritdoc />
        public IReadOnlyCollection<SearchIndexEntry> Extract(IElement resource)
        {
            EnsureArg.IsNotNull(resource, nameof(resource));

            return ExtractCore(resource, rootJson: null);
        }

        /// <inheritdoc />
        public IReadOnlyCollection<SearchIndexEntry> Extract(
            JsonElement root,
            string resourceType,
            DateTimeOffset? lastUpdatedOverride = null,
            string versionIdOverride = null)
        {
            EnsureArg.IsNotNullOrWhiteSpace(resourceType, nameof(resourceType));

            string lastUpdatedString = lastUpdatedOverride?.ToInstantString();
            var resource = new JsonElementElement(root, resourceType, _schemaContext.Schema, lastUpdatedString, versionIdOverride);

            return ExtractCore(resource, root.ValueKind == JsonValueKind.Object ? root : null);
        }

        internal IReadOnlyList<Expression> GetSurvivingBranches(string resourceType, string expression, out bool failedToParse)
        {
            CompiledExpression compiled = GetOrCompileExpression(
                searchParameterDefinitionUrl: null,
                resourceType,
                expression,
                allowMultiBranch: true);

            failedToParse = compiled.IsFailed;
            if (compiled.IsEmpty)
            {
                return Array.Empty<Expression>();
            }

            if (compiled.Branches is not null)
            {
                var result = new Expression[compiled.Branches.Length];
                for (int i = 0; i < compiled.Branches.Length; i++)
                {
                    result[i] = compiled.Branches[i].Ast;
                }

                return result;
            }

            return new[] { compiled.SingleBranch.Ast };
        }

        private List<SearchIndexEntry> ExtractCore(IElement resource, JsonElement? rootJson)
        {
            var entries = new List<SearchIndexEntry>(32);
            var valueBuffer = new List<ISearchValue>(8);
            string resourceType = resource.InstanceType;

            var context = new FhirEvaluationContext
            {
                Schema = _schemaContext.Schema,
                InstanceCreator = _instanceCreator,
                ContextNode = resource,
                Resource = resource,
                RootResource = resource,
                ElementResolver = _elementResolver,
            };

            Span<int> runStarts = stackalloc int[64];
            int runCount = 0;
            bool hasCrossParamDuplicate = false;

            foreach (SearchParameterInfo searchParameter in _searchParameterDefinitionManager.GetSearchParameters(resourceType))
            {
                if (searchParameter.Code == SearchParameterNames.ResourceType)
                {
                    continue;
                }

                bool isComposite = searchParameter.Type == SearchParamType.Composite;
                if (!TryCompileExpression(
                    searchParameter.Url,
                    resourceType,
                    searchParameter.Expression,
                    allowMultiBranch: true,
                    out CompiledExpression compiled) || compiled.IsEmpty)
                {
                    continue;
                }

                if (rootJson.HasValue && !HasAnyRequiredRootKey(rootJson.Value, compiled.RequiredRootJsonKeys))
                {
                    continue;
                }

                int paramStart = entries.Count;
                if (isComposite)
                {
                    ProcessCompositeSearchParameter(searchParameter, compiled, resource, rootJson, context, valueBuffer, entries);
                }
                else
                {
                    ProcessNonCompositeSearchParameter(searchParameter, compiled, resource, context, valueBuffer, entries);
                }

                int added = entries.Count - paramStart;
                if (added == 0)
                {
                    continue;
                }

                if (!hasCrossParamDuplicate)
                {
                    if (runCount < runStarts.Length)
                    {
                        for (int i = 0; i < runCount; i++)
                        {
                            SearchParameterInfo previous = entries[runStarts[i]].SearchParameter;
                            if (previous.Url == searchParameter.Url
                                && previous.Code.Equals(searchParameter.Code, StringComparison.OrdinalIgnoreCase))
                            {
                                hasCrossParamDuplicate = true;
                                break;
                            }
                        }

                        if (!hasCrossParamDuplicate)
                        {
                            runStarts[runCount++] = paramStart;
                        }
                    }
                    else
                    {
                        hasCrossParamDuplicate = true;
                    }
                }

                if (added == 2)
                {
                    if (entries[paramStart].Value.Equals(entries[paramStart + 1].Value))
                    {
                        entries[paramStart] = new SearchIndexEntry(
                            searchParameter,
                            MergeOverlongResourceIdLength(entries[paramStart].Value, entries[paramStart + 1].Value));
                        entries.RemoveAt(paramStart + 1);
                    }
                }
                else if (added > 2)
                {
                    DeduplicateParameterEntriesInPlace(entries, paramStart, searchParameter);
                }
            }

            return hasCrossParamDuplicate ? Distinct(entries) : entries;
        }

        private static void DeduplicateParameterEntriesInPlace(
            List<SearchIndexEntry> entries,
            int startIndex,
            SearchParameterInfo searchParameter)
        {
            int count = entries.Count - startIndex;
            var indexes = new Dictionary<ISearchValue, int>(count);
            int writeIndex = startIndex;

            for (int readIndex = startIndex; readIndex < entries.Count; readIndex++)
            {
                SearchIndexEntry entry = entries[readIndex];
                ref int keptIndex = ref CollectionsMarshal.GetValueRefOrAddDefault(indexes, entry.Value, out bool exists);
                if (!exists)
                {
                    keptIndex = writeIndex;
                    entries[writeIndex++] = entry;
                }
                else
                {
                    entries[keptIndex] = new SearchIndexEntry(
                        searchParameter,
                        MergeOverlongResourceIdLength(entries[keptIndex].Value, entry.Value));
                }
            }

            if (writeIndex < entries.Count)
            {
                entries.RemoveRange(writeIndex, entries.Count - writeIndex);
            }
        }

        // Deduplicates identical search index entries while keeping the largest OverlongResourceIdLength
        // when two truncated references collapse to the same key (matching TypedElementSearchIndexer.Distinct).
        private static List<SearchIndexEntry> Distinct(List<SearchIndexEntry> entries)
        {
            var indexes = new Dictionary<SearchIndexEntry, int>(entries.Count);
            var result = new List<SearchIndexEntry>(entries.Count);
            foreach (SearchIndexEntry entry in entries)
            {
                ref int index = ref CollectionsMarshal.GetValueRefOrAddDefault(indexes, entry, out bool exists);
                if (!exists)
                {
                    index = result.Count;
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

        private static bool HasAnyRequiredRootKey(JsonElement root, string[] requiredRootJsonKeys)
        {
            if (requiredRootJsonKeys is null)
            {
                return true;
            }

            for (int i = 0; i < requiredRootJsonKeys.Length; i++)
            {
                if (root.TryGetProperty(requiredRootJsonKeys[i], out _))
                {
                    return true;
                }
            }

            return false;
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

        private void ProcessNonCompositeSearchParameter(
            SearchParameterInfo searchParameter,
            CompiledExpression compiled,
            IElement resource,
            FhirEvaluationContext context,
            List<ISearchValue> valueBuffer,
            List<SearchIndexEntry> entries)
        {
            Debug.Assert(searchParameter.Type != SearchParamType.Composite, "The search parameter must be non-composite.");

            valueBuffer.Clear();
            ExtractSearchValues(
                compiled,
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

        private void ProcessCompositeSearchParameter(
            SearchParameterInfo searchParameter,
            CompiledExpression compiledRoot,
            IElement resource,
            JsonElement? rootJson,
            FhirEvaluationContext context,
            List<ISearchValue> valueBuffer,
            List<SearchIndexEntry> entries)
        {
            Debug.Assert(searchParameter?.Type == SearchParamType.Composite, "The search parameter must be composite.");
            Uri searchParameterUrl = EnsureArg.IsNotNull(searchParameter.Url, nameof(searchParameter.Url));

            if (compiledRoot.Branches is not null)
            {
                CompiledBranch[] branches = compiledRoot.Branches;
                CompositeRootDeduplicator deduplicator = default;

                for (int b = 0; b < branches.Length; b++)
                {
                    IEnumerable<IElement> branchValues = EvaluateBranch(branches[b], resource, context, searchParameterUrl);
                    IEnumerator<IElement> rootEnumerator = GetEnumeratorOrThrow(branchValues, searchParameterUrl);
                    using (rootEnumerator)
                    {
                        while (TryMoveNextOrThrow(rootEnumerator, searchParameterUrl, out IElement rootObject))
                        {
                            if (!deduplicator.TryAdd(rootObject))
                            {
                                continue;
                            }

                            ProcessCompositeRootObject(searchParameter, searchParameterUrl, rootObject, resource, rootJson, context, valueBuffer, entries);
                        }
                    }
                }

                return;
            }

            IEnumerable<IElement> rootValues = EvaluateCompiled(compiledRoot, resource, context, searchParameterUrl);
            IEnumerator<IElement> singleEnumerator = GetEnumeratorOrThrow(rootValues, searchParameterUrl);
            using (singleEnumerator)
            {
                while (TryMoveNextOrThrow(singleEnumerator, searchParameterUrl, out IElement rootObject))
                {
                    ProcessCompositeRootObject(searchParameter, searchParameterUrl, rootObject, resource, rootJson, context, valueBuffer, entries);
                }
            }
        }

        private void ProcessCompositeRootObject(
            SearchParameterInfo searchParameter,
            Uri searchParameterUrl,
            IElement rootObject,
            IElement resource,
            JsonElement? rootJson,
            FhirEvaluationContext context,
            List<ISearchValue> valueBuffer,
            List<SearchIndexEntry> entries)
        {
            int numberOfComponents = searchParameter.Component.Count;
            bool skip = false;
            var componentValues = new IReadOnlyList<ISearchValue>[numberOfComponents];
            bool isRootResource = ReferenceEquals(rootObject, resource);
            FhirEvaluationContext componentContext = isRootResource
                ? context
                : context with { ContextNode = rootObject };

            for (int i = 0; i < numberOfComponents; i++)
            {
                SearchParameterComponentInfo component = searchParameter.Component[i];
                SearchParameterInfo componentDef = component.ResolvedSearchParameter;

                if (!TryCompileExpression(
                    componentDef.Url,
                    isRootResource ? resource.InstanceType : null,
                    component.Expression,
                    allowMultiBranch: false,
                    out CompiledExpression compiledComponent) || compiledComponent.IsEmpty)
                {
                    skip = true;
                    break;
                }

                if (isRootResource && rootJson.HasValue && !HasAnyRequiredRootKey(rootJson.Value, compiledComponent.RequiredRootJsonKeys))
                {
                    skip = true;
                    break;
                }

                valueBuffer.Clear();
                ExtractSearchValues(
                    compiledComponent,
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

        private void ExtractSearchValues(
            CompiledExpression compiled,
            SearchParamType? searchParameterType,
            IReadOnlyList<string> allowedReferenceResourceTypes,
            IElement element,
            string fhirPathExpression,
            FhirEvaluationContext context,
            Uri evaluationErrorSearchParameterUrl,
            List<ISearchValue> results)
        {
            Type targetSearchValueType = TypedElementSearchIndexer.GetSearchValueTypeForSearchParamType(searchParameterType);
            bool filterResourceReferences = searchParameterType == SearchParamType.Reference && allowedReferenceResourceTypes?.Count > 0;
            string singleAllowedResourceType = searchParameterType == SearchParamType.Reference && allowedReferenceResourceTypes?.Count == 1
                ? allowedReferenceResourceTypes[0]
                : null;

            if (compiled.Branches is not null)
            {
                CompiledBranch[] branches = compiled.Branches;
                for (int b = 0; b < branches.Length; b++)
                {
                    IEnumerable<IElement> branchValues = EvaluateBranch(branches[b], element, context, evaluationErrorSearchParameterUrl);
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
            string contextTypeKey,
            string fhirPathExpression,
            bool allowMultiBranch,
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

            compiled = GetOrCompileExpression(searchParameterDefinitionUrl, contextTypeKey, fhirPathExpression, allowMultiBranch);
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

            return EvaluateBranch(compiled.SingleBranch, element, context, evaluationErrorSearchParameterUrl);
        }

        private IEnumerable<IElement> EvaluateBranch(
            CompiledBranch branch,
            IElement element,
            FhirEvaluationContext context,
            Uri evaluationErrorSearchParameterUrl)
        {
            if (branch.CompiledDelegate is not null)
            {
                return InvokeDelegateOrThrow(branch.CompiledDelegate, element, context, evaluationErrorSearchParameterUrl);
            }

            try
            {
                return _evaluator.Evaluate(element, branch.Ast, context);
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
            string expression,
            bool allowMultiBranch)
        {
            var key = new ExpressionCacheKey(contextTypeKey, expression, allowMultiBranch);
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

                IType resolvedSchemaType = !string.IsNullOrEmpty(contextTypeKey)
                    ? _schemaContext.Schema.GetTypeDefinition(contextTypeKey)
                    : null;

                cached = CompileSpecialized(parsed, contextTypeKey, resolvedSchemaType, allowMultiBranch);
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
            bool allowMultiBranch)
        {
            if (string.IsNullOrEmpty(contextTypeKey))
            {
                return CompiledExpression.Single(parsed, _delegateCompiler.TryCompile(parsed), requiredRootJsonKeys: null);
            }

            var branches = new List<Expression>();
            FlattenTopLevelUnion(parsed, branches);

            List<Expression> surviving = null;
            if (contextSchemaType is not null)
            {
                for (int i = 0; i < branches.Count; i++)
                {
                    Expression branch = branches[i];
                    if (IsBranchGuaranteedEmptyForResourceType(branch, contextTypeKey, contextSchemaType))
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

            string[] requiredRootJsonKeys = contextSchemaType is not null
                ? ComputeRequiredRootJsonKeys(activeBranches, contextSchemaType, contextTypeKey)
                : null;

            if (activeBranches.Count == 1)
            {
                Expression single = activeBranches[0];
                return CompiledExpression.Single(single, _delegateCompiler.TryCompile(single), requiredRootJsonKeys);
            }

            // Evaluate surviving top-level union branches individually rather than through Ignixa.FhirPath's
            // O(N^2) deep-equality union operator. Final SearchIndexEntry deduplication runs in Distinct(),
            // and composite roots additionally deduplicate structurally equal root nodes in O(N).
            if (allowMultiBranch)
            {
                var compiledBranches = new CompiledBranch[activeBranches.Count];
                for (int i = 0; i < activeBranches.Count; i++)
                {
                    Expression branch = activeBranches[i];
                    compiledBranches[i] = new CompiledBranch(branch, _delegateCompiler.TryCompile(branch));
                }

                return CompiledExpression.MultiBranch(compiledBranches, requiredRootJsonKeys);
            }

            // Rebuild a smaller union AST containing only the surviving branches.
            Expression specialized = activeBranches[0];
            for (int i = 1; i < activeBranches.Count; i++)
            {
                specialized = new BinaryExpression("|", specialized, activeBranches[i]);
            }

            return CompiledExpression.Single(specialized, _delegateCompiler.TryCompile(specialized), requiredRootJsonKeys);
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

        private bool IsBranchGuaranteedEmptyForResourceType(Expression branch, string resourceType, IType currentResourceType)
        {
            string leadingIdentifier = TryGetStrictLeadingIdentifier(branch);
            if (string.IsNullOrEmpty(leadingIdentifier)
                || string.Equals(leadingIdentifier, resourceType, StringComparison.Ordinal)
                || leadingIdentifier is "Resource" or "DomainResource")
            {
                return false;
            }

            if (!_schemaContext.IsSchemaConcreteResourceType(leadingIdentifier))
            {
                return false;
            }

            // Guard against any hypothetical property on the target resource sharing a concrete resource type name.
            return FindSchemaChild(currentResourceType, leadingIdentifier) is null;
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

        private static string[] ComputeRequiredRootJsonKeys(List<Expression> activeBranches, IType rootSchemaType, string resourceType)
        {
            HashSet<string> keys = null;

            for (int i = 0; i < activeBranches.Count; i++)
            {
                string firstProp = TryGetStrictLeadingRootProperty(activeBranches[i], rootSchemaType, resourceType);
                if (string.IsNullOrEmpty(firstProp) || string.Equals(firstProp, "meta", StringComparison.Ordinal))
                {
                    return null;
                }

                IType childDef = FindSchemaChild(rootSchemaType, firstProp);
                if (childDef is null)
                {
                    return null;
                }

                keys ??= new HashSet<string>(StringComparer.Ordinal);
                if (childDef.Info.IsChoiceElement && childDef is ITypeExtended ext && ext.Types is { Count: > 0 })
                {
                    for (int t = 0; t < ext.Types.Count; t++)
                    {
                        string code = ext.Types[t].Code;
                        if (string.IsNullOrEmpty(code))
                        {
                            continue;
                        }

                        string concreteKey = string.Concat(firstProp, char.ToUpperInvariant(code[0]).ToString(), code.AsSpan(1));
                        keys.Add(concreteKey);
                        keys.Add("_" + concreteKey);
                    }
                }
                else
                {
                    keys.Add(firstProp);
                    if (childDef.Info.IsPrimitive)
                    {
                        keys.Add("_" + firstProp);
                    }
                }
            }

            if (keys is null || keys.Count == 0)
            {
                return null;
            }

            var result = new string[keys.Count];
            keys.CopyTo(result);
            return result;
        }

        private static string TryGetStrictLeadingRootProperty(Expression expression, IType rootSchemaType, string resourceType)
        {
            string lastChildName = null;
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
                        lastChildName = child.ChildName;
                        current = child.Focus;
                        break;
                    case FunctionCallExpression func when func.Focus is not null && string.Equals(func.FunctionName, "extension", StringComparison.Ordinal):
                        lastChildName = "extension";
                        current = func.Focus;
                        break;
                    case FunctionCallExpression func when func.Focus is not null && StrictFocusPreservingFunctions.Contains(func.FunctionName):
                        current = func.Focus;
                        break;
                    case FunctionCallExpression func when func.Focus is not null && StrictOnEmptyFunctions.Contains(func.FunctionName):
                        lastChildName = null;
                        current = func.Focus;
                        break;
                    case ScopeExpression scope when string.Equals(scope.ScopeName, "this", StringComparison.Ordinal):
                        return lastChildName;
                    case PropertyAccessExpression prop when prop.Focus is null:
                        if (string.Equals(prop.PropertyName, resourceType, StringComparison.Ordinal) ||
                            prop.PropertyName is "Resource" or "DomainResource")
                        {
                            return lastChildName;
                        }

                        return FindSchemaChild(rootSchemaType, prop.PropertyName) is not null ? prop.PropertyName : null;
                    case PropertyAccessExpression prop:
                        lastChildName = prop.PropertyName;
                        current = prop.Focus;
                        break;
                    default:
                        return null;
                }
            }

            return null;
        }

        private static IType FindSchemaChild(IType parent, string childName)
        {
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

        private readonly record struct ExpressionCacheKey(string ContextTypeKey, string Expression, bool AllowMultiBranch);

        private readonly record struct CompiledBranch(
            Expression Ast,
            Func<IElement, EvaluationContext, IEnumerable<IElement>> CompiledDelegate);

        // Deduplicates multi-branch composite roots by deep structural FHIRPath equality (matching '|' union semantics)
        // in O(N) while deferring hashing per InstanceType so singleton roots (e.g. root Observation) are never hashed.
        private struct CompositeRootDeduplicator
        {
            private string _firstType;
            private IElement _firstElement;
            private HashSet<IElement> _firstSet;
            private string _secondType;
            private IElement _secondElement;
            private HashSet<IElement> _secondSet;
            private Dictionary<string, object> _overflow;

            public bool TryAdd(IElement element)
            {
                string typeKey = element.InstanceType ?? string.Empty;

                if (_firstType is null)
                {
                    _firstType = typeKey;
                    _firstElement = element;
                    return true;
                }

                if (string.Equals(_firstType, typeKey, StringComparison.Ordinal))
                {
                    return TryAddToSlot(element, ref _firstElement, ref _firstSet);
                }

                if (_secondType is null)
                {
                    _secondType = typeKey;
                    _secondElement = element;
                    return true;
                }

                if (string.Equals(_secondType, typeKey, StringComparison.Ordinal))
                {
                    return TryAddToSlot(element, ref _secondElement, ref _secondSet);
                }

                _overflow ??= new Dictionary<string, object>(StringComparer.Ordinal);
                if (!_overflow.TryGetValue(typeKey, out object existing))
                {
                    _overflow.Add(typeKey, element);
                    return true;
                }

                if (existing is HashSet<IElement> set)
                {
                    return set.Add(element);
                }

                var first = (IElement)existing;
                if (ElementStructuralEqualityComparer.Instance.Equals(first, element))
                {
                    return false;
                }

                var promoted = new HashSet<IElement>(ElementStructuralEqualityComparer.Instance) { first, element };
                _overflow[typeKey] = promoted;
                return true;
            }

            private static bool TryAddToSlot(IElement element, ref IElement firstElement, ref HashSet<IElement> set)
            {
                if (set is not null)
                {
                    return set.Add(element);
                }

                if (ElementStructuralEqualityComparer.Instance.Equals(firstElement, element))
                {
                    return false;
                }

                set = new HashSet<IElement>(ElementStructuralEqualityComparer.Instance) { firstElement, element };
                return true;
            }
        }

        private sealed class CompiledExpression
        {
            private static readonly CompiledExpression EmptyInstance = new(default, null, null, isEmpty: true, isFailed: false);
            private static readonly CompiledExpression FailedInstance = new(default, null, null, isEmpty: true, isFailed: true);

            private CompiledExpression(
                CompiledBranch singleBranch,
                CompiledBranch[] branches,
                string[] requiredRootJsonKeys,
                bool isEmpty,
                bool isFailed)
            {
                SingleBranch = singleBranch;
                Branches = branches;
                RequiredRootJsonKeys = requiredRootJsonKeys;
                IsEmpty = isEmpty;
                IsFailed = isFailed;
            }

            public CompiledBranch SingleBranch { get; }

            public CompiledBranch[] Branches { get; }

            public string[] RequiredRootJsonKeys { get; }

            public bool IsEmpty { get; }

            public bool IsFailed { get; }

            public static CompiledExpression Empty() => EmptyInstance;

            public static CompiledExpression Failed() => FailedInstance;

            public static CompiledExpression Single(
                Expression ast,
                Func<IElement, EvaluationContext, IEnumerable<IElement>> compiledDelegate,
                string[] requiredRootJsonKeys)
            {
                EnsureArg.IsNotNull(ast, nameof(ast));
                return new CompiledExpression(new CompiledBranch(ast, compiledDelegate), null, requiredRootJsonKeys, isEmpty: false, isFailed: false);
            }

            public static CompiledExpression MultiBranch(
                CompiledBranch[] branches,
                string[] requiredRootJsonKeys)
            {
                EnsureArg.IsNotNull(branches, nameof(branches));
                return new CompiledExpression(default, branches, requiredRootJsonKeys, isEmpty: false, isFailed: false);
            }
        }

        private sealed class ElementStructuralEqualityComparer : IEqualityComparer<IElement>
        {
            public static readonly ElementStructuralEqualityComparer Instance = new();

            public bool Equals(IElement x, IElement y)
            {
                if (ReferenceEquals(x, y))
                {
                    return true;
                }

                if (x is null || y is null)
                {
                    return false;
                }

                if (!string.IsNullOrEmpty(x.Location)
                    && string.Equals(x.Location, y.Location, StringComparison.Ordinal))
                {
                    return true;
                }

                if (!Equals(x.Value, y.Value))
                {
                    return false;
                }

                IReadOnlyList<IElement> xc = x.Children();
                IReadOnlyList<IElement> yc = y.Children();
                int count = xc.Count;
                if (count != yc.Count)
                {
                    return false;
                }

                if (count == 0)
                {
                    return true;
                }

                int i = 0;
                for (; i < count; i++)
                {
                    if (!string.Equals(xc[i].Name, yc[i].Name, StringComparison.Ordinal))
                    {
                        break;
                    }

                    if (!Equals(xc[i], yc[i]))
                    {
                        return false;
                    }
                }

                if (i == count)
                {
                    return true;
                }

                // JSON object keys can appear in different orders across structurally identical elements,
                // while repeated array items with the same property name remain order-sensitive.
                int remaining = count - i;
                if (remaining <= 64)
                {
                    ulong matched = 0;
                    for (int xi = i; xi < count; xi++)
                    {
                        IElement xChild = xc[xi];
                        string xName = xChild.Name;
                        bool found = false;
                        for (int yi = i; yi < count; yi++)
                        {
                            ulong bit = 1UL << (yi - i);
                            if ((matched & bit) != 0)
                            {
                                continue;
                            }

                            if (string.Equals(xName, yc[yi].Name, StringComparison.Ordinal))
                            {
                                if (!Equals(xChild, yc[yi]))
                                {
                                    return false;
                                }

                                matched |= bit;
                                found = true;
                                break;
                            }
                        }

                        if (!found)
                        {
                            return false;
                        }
                    }

                    return true;
                }

                var yByName = new Dictionary<string, Queue<IElement>>(remaining, StringComparer.Ordinal);
                for (int yi = i; yi < count; yi++)
                {
                    IElement yChild = yc[yi];
                    if (!yByName.TryGetValue(yChild.Name, out Queue<IElement> queue))
                    {
                        queue = new Queue<IElement>(2);
                        yByName.Add(yChild.Name, queue);
                    }

                    queue.Enqueue(yChild);
                }

                for (int xi = i; xi < count; xi++)
                {
                    IElement xChild = xc[xi];
                    if (!yByName.TryGetValue(xChild.Name, out Queue<IElement> queue)
                        || queue.Count == 0
                        || !Equals(xChild, queue.Dequeue()))
                    {
                        return false;
                    }
                }

                return true;
            }

            public int GetHashCode(IElement obj)
            {
                if (obj is null)
                {
                    return 0;
                }

                int valueHash = obj.HasPrimitiveValue && obj.Value is not null ? obj.Value.GetHashCode() : 0;
                IReadOnlyList<IElement> children = obj.Children();
                int count = children.Count;
                if (count == 0)
                {
                    return valueHash;
                }

                int childHashSum = 0;
                string prevName = null;
                int occurrence = 0;
                Dictionary<string, int> nonConsecutiveCounts = null;

                for (int i = 0; i < count; i++)
                {
                    IElement child = children[i];
                    string childName = child.Name;
                    int occ;
                    if (nonConsecutiveCounts is not null)
                    {
                        nonConsecutiveCounts.TryGetValue(childName, out occ);
                        nonConsecutiveCounts[childName] = occ + 1;
                    }
                    else if (string.Equals(childName, prevName, StringComparison.Ordinal))
                    {
                        occ = ++occurrence;
                    }
                    else
                    {
                        if (i > 0 && obj is not JsonElementElement && HasEarlierName(children, i, childName))
                        {
                            nonConsecutiveCounts = new Dictionary<string, int>(count, StringComparer.Ordinal);
                            for (int j = 0; j < i; j++)
                            {
                                string n = children[j].Name;
                                nonConsecutiveCounts[n] = nonConsecutiveCounts.TryGetValue(n, out int c) ? c + 1 : 1;
                            }

                            nonConsecutiveCounts.TryGetValue(childName, out occ);
                            nonConsecutiveCounts[childName] = occ + 1;
                        }
                        else
                        {
                            prevName = childName;
                            occurrence = 0;
                            occ = 0;
                        }
                    }

                    int contribution = HashCode.Combine(
                        StringComparer.Ordinal.GetHashCode(childName),
                        occ,
                        GetHashCode(child));
                    childHashSum = unchecked(childHashSum + contribution);
                }

                return HashCode.Combine(valueHash, count, childHashSum);
            }

            private static bool HasEarlierName(IReadOnlyList<IElement> children, int beforeIndex, string name)
            {
                for (int i = 0; i < beforeIndex; i++)
                {
                    if (string.Equals(children[i].Name, name, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }
}
