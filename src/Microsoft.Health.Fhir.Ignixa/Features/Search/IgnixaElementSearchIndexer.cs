// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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
    /// <see cref="IElement"/> and converts results through <see cref="IgnixaElementToSearchValueConverterManager"/>.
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
            if (string.IsNullOrWhiteSpace(fhirPathExpression))
            {
                _logger.LogWarning(
                    "Failed to extract search parameter '{SearchParameterDefinitionUrl}' using empty FHIRPath expression against '{ElementType}'.",
                    searchParameterDefinitionUrl,
                    specializeForResourceType);

                compiled = null;
                return false;
            }

            compiled = GetOrCompileExpression(searchParameterDefinitionUrl, specializeForResourceType, fhirPathExpression, allowMultiBranchDelegates);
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
            string resourceType,
            string expression,
            bool allowMultiBranchDelegates)
        {
            var key = new ExpressionCacheKey(resourceType, expression, allowMultiBranchDelegates);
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
                        resourceType);

                    cached = CompiledExpression.Failed();
                    CacheCompiledExpressionLocked(key, cached);
                    return cached;
                }

                cached = CompileSpecialized(parsed, resourceType, allowMultiBranchDelegates);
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

        private CompiledExpression CompileSpecialized(Expression parsed, string resourceType, bool allowMultiBranchDelegates)
        {
            if (string.IsNullOrEmpty(resourceType))
            {
                return CompiledExpression.Single(parsed, _delegateCompiler.TryCompile(parsed));
            }

            var branches = new List<Expression>();
            FlattenTopLevelUnion(parsed, branches);

            List<Expression> surviving = null;
            for (int i = 0; i < branches.Count; i++)
            {
                Expression branch = branches[i];
                if (IsBranchGuaranteedEmptyForResourceType(branch, resourceType))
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

            List<Expression> activeBranches = surviving ?? branches;
            if (activeBranches.Count == 0)
            {
                return CompiledExpression.Empty();
            }

            if (activeBranches.Count == 1)
            {
                Expression single = activeBranches[0];
                return CompiledExpression.Single(single, _delegateCompiler.TryCompile(single));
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
                    return CompiledExpression.Branches(compiledBranches);
                }
            }

            // Rebuild a smaller union AST containing only the surviving branches.
            Expression specialized = activeBranches[0];
            for (int i = 1; i < activeBranches.Count; i++)
            {
                specialized = new BinaryExpression("|", specialized, activeBranches[i]);
            }

            return CompiledExpression.Single(specialized, _delegateCompiler.TryCompile(specialized));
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

        private readonly record struct ExpressionCacheKey(string ResourceType, string Expression, bool AllowMultiBranchDelegates);

        private sealed class CompiledExpression
        {
            private static readonly CompiledExpression EmptyInstance = new(null, null, null, isEmpty: true, isFailed: false);
            private static readonly CompiledExpression FailedInstance = new(null, null, null, isEmpty: true, isFailed: true);

            private CompiledExpression(
                Expression ast,
                Func<IElement, EvaluationContext, IEnumerable<IElement>> compiledDelegate,
                Func<IElement, EvaluationContext, IEnumerable<IElement>>[] branchDelegates,
                bool isEmpty,
                bool isFailed)
            {
                Ast = ast;
                CompiledDelegate = compiledDelegate;
                BranchDelegates = branchDelegates;
                IsEmpty = isEmpty;
                IsFailed = isFailed;
            }

            public Expression Ast { get; }

            public Func<IElement, EvaluationContext, IEnumerable<IElement>> CompiledDelegate { get; }

            public Func<IElement, EvaluationContext, IEnumerable<IElement>>[] BranchDelegates { get; }

            public bool IsEmpty { get; }

            public bool IsFailed { get; }

            public static CompiledExpression Empty() => EmptyInstance;

            public static CompiledExpression Failed() => FailedInstance;

            public static CompiledExpression Single(Expression ast, Func<IElement, EvaluationContext, IEnumerable<IElement>> compiledDelegate)
            {
                EnsureArg.IsNotNull(ast, nameof(ast));
                return new CompiledExpression(ast, compiledDelegate, null, isEmpty: false, isFailed: false);
            }

            public static CompiledExpression Branches(Func<IElement, EvaluationContext, IEnumerable<IElement>>[] branchDelegates)
            {
                EnsureArg.IsNotNull(branchDelegates, nameof(branchDelegates));
                return new CompiledExpression(null, null, branchDelegates, isEmpty: false, isFailed: false);
            }
        }
    }
}
