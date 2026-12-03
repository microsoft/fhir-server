// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using EnsureThat;
using Hl7.Fhir.Model;
using Hl7.Fhir.Rest;
using Hl7.Fhir.Specification;
using Hl7.Fhir.Utility;
using Hl7.FhirPath;
using Hl7.FhirPath.Expressions;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Models;
using Expression = Hl7.FhirPath.Expressions.Expression;

namespace Microsoft.Health.Fhir.Shared.Core.Features.Search.Parameters
{
    public class SearchParameterComparer : ISearchParameterComparer<SearchParameterInfo>
    {
        private const int MaxCachedExpressions = 4096;
        private const int MaxCachedExpressionChars = 8 * 1024 * 1024;
        private const int MaxSingleExpressionChars = 65536;

        private static readonly HashSet<Type> SupportedNodeTypes = new HashSet<Type>
        {
            typeof(AxisExpression),
            typeof(BinaryExpression),
            typeof(ChildExpression),
            typeof(IdentifierExpression),
            typeof(ConstantExpression),
            typeof(IndexerExpression),
            typeof(NewNodeListInitExpression),
            typeof(UnaryExpression),
            typeof(VariableRefExpression),
            typeof(FunctionCallExpression),
        };

        private readonly object _cacheLock = new object();
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cache = new Dictionary<string, LinkedListNode<CacheEntry>>(StringComparer.Ordinal);
        private readonly LinkedList<CacheEntry> _lru = new LinkedList<CacheEntry>();
        private readonly FhirPathCompiler _compiler;
        private readonly ILogger<ISearchParameterComparer<SearchParameterInfo>> _logger;
        private long _cachedChars;

        public SearchParameterComparer(ILogger<ISearchParameterComparer<SearchParameterInfo>> logger)
        {
            EnsureArg.IsNotNull(logger, nameof(logger));

            _compiler = new FhirPathCompiler();
            _logger = logger;
        }

        public int Compare(SearchParameterInfo x, SearchParameterInfo y)
        {
            EnsureArg.IsNotNull(x, nameof(x));
            EnsureArg.IsNotNull(y, nameof(y));

            // TODO: need 'derivedFrom' to compare the url properly. (https://hl7.org/fhir/searchparameter-definitions.html#SearchParameter.derivedFrom)
            var isBaseTypeSearchParameter = x.IsBaseTypeSearchParameter() || y.IsBaseTypeSearchParameter();
            var result = 0;
            if (!isBaseTypeSearchParameter)
            {
                if (!string.Equals(x.Url.OriginalString, y.Url.OriginalString, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation("Url mismatch: '{UrlX}', '{UrlY}'", x.Url, y.Url);
                    return int.MinValue;
                }

                var baseX = x.BaseResourceTypes?.Where(x => x != null).Select(x => x?.ToString()).ToList() ?? new List<string>();
                var baseY = y.BaseResourceTypes?.Where(x => x != null).Select(x => x?.ToString()).ToList() ?? new List<string>();
                result = CompareBase(baseX, baseY);
                if (result == int.MinValue)
                {
                    _logger.LogInformation("Base mismatch: '{BaseX}', '{BaseY}'", string.Join(",", baseX), string.Join(",", baseY));
                    return result;
                }
            }

            if (!string.Equals(x.Code, y.Code, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Code mismatch: '{CodeX}', '{CodeY}'", x.Code, y.Code);
                return int.MinValue;
            }

            if (x.Type != y.Type)
            {
                _logger.LogInformation("Type mismatch: '{TypeX}', '{TypeY}'", x.Type, y.Type);
                return int.MinValue;
            }

            var expressionResult = CompareExpression(x.Expression, y.Expression, isBaseTypeSearchParameter);
            if (expressionResult == int.MinValue)
            {
                _logger.LogInformation("Expression mismatch: '{ExpressionX}', '{ExpressionY}'", x.Expression, y.Expression);
                return expressionResult;
            }

            result = result == 0 ? expressionResult : result;
            if (x.Type == ValueSets.SearchParamType.Composite)
            {
                var componentX = x.Component.Select<SearchParameterComponentInfo, (string, string)>(x => new(x.DefinitionUrl.OriginalString, x.Expression)).ToList();
                var componentY = y.Component.Select<SearchParameterComponentInfo, (string, string)>(x => new(x.DefinitionUrl.OriginalString, x.Expression)).ToList();
                var componentResult = CompareComponent(componentX, componentY);
                if (componentResult == int.MinValue)
                {
                    _logger.LogInformation("Component mismatch: '{ComponentCountX} components', '{ComponentCountY} components'", componentX.Count, componentY.Count);
                    return componentResult;
                }

                if ((result != 0 && componentResult != 0 && result != componentResult) || (expressionResult != 0 && componentResult != 0 && expressionResult != componentResult))
                {
                    _logger.LogInformation("Superset/subset relation mismatch: base={BaseResult}, component={ComponentResult}", result, componentResult);
                    return int.MinValue;
                }

                result = result == 0 ? componentResult : result;
            }

            return result;
        }

        public int CompareBase(IEnumerable<string> x, IEnumerable<string> y)
        {
            EnsureArg.IsNotNull(x, nameof(x));
            EnsureArg.IsNotNull(y, nameof(y));

            var basesX = x.ToList();
            var basesY = y.ToList();
            if (basesX.Count <= basesY.Count)
            {
                if (!basesX.All(x => basesY.Any(y => string.Equals(x, y, StringComparison.OrdinalIgnoreCase))))
                {
                    return int.MinValue;
                }

                return basesX.Count == basesY.Count ? 0 : -1;
            }

            if (!basesY.All(y => basesX.Any(x => string.Equals(x, y, StringComparison.OrdinalIgnoreCase))))
            {
                return int.MinValue;
            }

            return basesX.Count == basesY.Count ? 0 : 1;
        }

        public int CompareComponent(IEnumerable<(string definition, string expression)> x, IEnumerable<(string definition, string expression)> y)
        {
            EnsureArg.IsNotNull(x, nameof(x));
            EnsureArg.IsNotNull(y, nameof(y));

            var compsX = x.ToList();
            var compsY = y.ToList();
            if (compsX.Count <= compsY.Count)
            {
                if (!compsX.All(x => compsY.Any(y => string.Equals(x.definition, y.definition, StringComparison.OrdinalIgnoreCase) && CompareExpression(x.expression, y.expression) == 0)))
                {
                    return int.MinValue;
                }

                return compsX.Count == compsY.Count ? 0 : -1;
            }

            if (!compsY.All(y => compsX.Any(x => string.Equals(x.definition, y.definition, StringComparison.OrdinalIgnoreCase) && CompareExpression(x.expression, y.expression) == 0)))
            {
                return int.MinValue;
            }

            return compsX.Count == compsY.Count ? 0 : 1;
        }

        public int CompareExpression(string x, string y, bool baseTypeExpression = false)
        {
            if (x == null || y == null)
            {
                return int.MinValue;
            }

            try
            {
                if (baseTypeExpression)
                {
                    return CompareBaseTypeExpression(x, y);
                }

                ParsedExpression parsedX = GetOrParse(x);
                ParsedExpression parsedY = GetOrParse(y);

                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Flatten '{ExpressionX}' to {CountX} expressions and '{ExpressionY}' to {CountY} expressions.",
                        parsedX.Root,
                        parsedX.Flattened.Length,
                        parsedY.Root,
                        parsedY.Flattened.Length);
                }

                if (string.Equals(x, y, StringComparison.Ordinal) && parsedX.AllNodesSupported)
                {
                    return 0;
                }

                return CompareFlattened(parsedX.Flattened, parsedY.Flattened);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to compare expressions: '{ExpressionX}', '{ExpressionY}'", x, y);
                throw;
            }
        }

        private static int CompareBaseTypeExpression(string x, string y)
        {
            if (x == null || y == null)
            {
                return int.MinValue;
            }

            var resourceTypeX = x.Substring(0, x.IndexOf('.', StringComparison.Ordinal));
            var resourceTypeY = y.Substring(0, y.IndexOf('.', StringComparison.Ordinal));
            var expX = x.Substring(x.IndexOf('.', StringComparison.Ordinal));
            var expY = y.Substring(y.IndexOf('.', StringComparison.Ordinal));
            if (!string.Equals(expX, expY, StringComparison.OrdinalIgnoreCase))
            {
                return int.MinValue;
            }

            if (string.Equals(resourceTypeX, resourceTypeY, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            if (IsBaseResourceType(resourceTypeX))
            {
                return -1;
            }

            return IsBaseResourceType(resourceTypeY) ? 1 : int.MinValue;
        }

        private ParsedExpression GetOrParse(string expression)
        {
            if (expression.Length > MaxSingleExpressionChars)
            {
                return Parse(expression);
            }

            lock (_cacheLock)
            {
                if (_cache.TryGetValue(expression, out LinkedListNode<CacheEntry> node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                    return node.Value.Parsed;
                }
            }

            ParsedExpression parsed = Parse(expression);

            lock (_cacheLock)
            {
                if (_cache.TryGetValue(expression, out LinkedListNode<CacheEntry> existing))
                {
                    return existing.Value.Parsed;
                }

                _cache.Add(expression, _lru.AddFirst(new CacheEntry(expression, parsed)));
                _cachedChars += expression.Length;

                while (_cache.Count > MaxCachedExpressions || _cachedChars > MaxCachedExpressionChars)
                {
                    LinkedListNode<CacheEntry> oldest = _lru.Last;
                    _lru.RemoveLast();
                    _cache.Remove(oldest.Value.Expression);
                    _cachedChars -= oldest.Value.Expression.Length;
                }
            }

            return parsed;
        }

        private ParsedExpression Parse(string expression)
        {
            Expression root = _compiler.Parse(expression);
            var flattened = new List<Expression>();
            Flatten(root, flattened);
            Expression[] flattenedArray = flattened.ToArray();

            // Equals(e, e) is false exactly when e reaches a node type Equals does not handle, so an
            // expression compared with itself yields 0 only when this holds.
            bool allNodesSupported = Array.TrueForAll(flattenedArray, e => Equals(e, e));
            return new ParsedExpression(root, flattenedArray, allNodesSupported);
        }

        private static int CompareFlattened(Expression[] expsX, Expression[] expsY)
        {
            if (expsX.Length <= expsY.Length)
            {
                return ContainsAll(expsY, expsX) ? (expsX.Length == expsY.Length ? 0 : -1) : int.MinValue;
            }

            return ContainsAll(expsX, expsY) ? 1 : int.MinValue;
        }

        private static bool ContainsAll(Expression[] superset, Expression[] subset)
        {
            foreach (Expression candidate in subset)
            {
                bool found = false;
                foreach (Expression expression in superset)
                {
                    if (Equals(candidate, expression))
                    {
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

        private static bool Equals(Expression x, Expression y)
        {
            if (x == null || y == null)
            {
                return x == null && y == null;
            }

            if (x is BracketExpression || y is BracketExpression)
            {
                x = x is BracketExpression bracketX ? bracketX.Operand : x;
                y = y is BracketExpression bracketY ? bracketY.Operand : y;
                return Equals(x, y);
            }

            if (x.GetType() != y.GetType() || !SupportedNodeTypes.Contains(x.GetType()))
            {
                return false;
            }

            switch (x)
            {
                case AxisExpression axisX:
                    return string.Equals(axisX.AxisName, ((AxisExpression)y).AxisName, StringComparison.OrdinalIgnoreCase);

                case VariableRefExpression varX:
                    return string.Equals(varX.Name, ((VariableRefExpression)y).Name, StringComparison.OrdinalIgnoreCase);

                case ConstantExpression constX:
                    var constY = (ConstantExpression)y;
                    return string.Equals(constX.Value?.ToString(), constY.Value?.ToString(), StringComparison.OrdinalIgnoreCase)
                        && string.Equals(constX.Unit?.Value, constY.Unit?.Value, StringComparison.OrdinalIgnoreCase);

                case NewNodeListInitExpression newX:
                    return SequenceEquals(newX.Contents, ((NewNodeListInitExpression)y).Contents);

                case BinaryExpression binX:
                    return string.Equals(binX.Op, ((BinaryExpression)y).Op, StringComparison.OrdinalIgnoreCase)
                        && FunctionCallEquals(binX, (FunctionCallExpression)y);

                case ChildExpression childX:
                    return string.Equals(childX.ChildName, ((ChildExpression)y).ChildName, StringComparison.OrdinalIgnoreCase)
                        && FunctionCallEquals(childX, (FunctionCallExpression)y);

                case IndexerExpression idxX:
                    return Equals(idxX.Index, ((IndexerExpression)y).Index)
                        && FunctionCallEquals(idxX, (FunctionCallExpression)y);

                case UnaryExpression unaryX:
                    var unaryY = (UnaryExpression)y;
                    return string.Equals(unaryX.Op, unaryY.Op, StringComparison.OrdinalIgnoreCase)
                        && Equals(unaryX.Operand, unaryY.Operand)
                        && FunctionCallEquals(unaryX, unaryY);

                case FunctionCallExpression funcX:
                    return FunctionCallEquals(funcX, (FunctionCallExpression)y);

                default:
                    return false;
            }
        }

        private static bool FunctionCallEquals(FunctionCallExpression x, FunctionCallExpression y)
        {
            return string.Equals(x.FunctionName, y.FunctionName, StringComparison.OrdinalIgnoreCase)
                && Equals(x.Focus, y.Focus)
                && SequenceEquals(x.Arguments, y.Arguments);
        }

        private static bool SequenceEquals(IEnumerable<Expression> x, IEnumerable<Expression> y)
        {
            if (x is IReadOnlyList<Expression> listX && y is IReadOnlyList<Expression> listY)
            {
                if (listX.Count != listY.Count)
                {
                    return false;
                }

                for (int i = 0; i < listX.Count; i++)
                {
                    if (!Equals(listX[i], listY[i]))
                    {
                        return false;
                    }
                }

                return true;
            }

            using IEnumerator<Expression> enumeratorX = (x ?? Enumerable.Empty<Expression>()).GetEnumerator();
            using IEnumerator<Expression> enumeratorY = (y ?? Enumerable.Empty<Expression>()).GetEnumerator();
            while (true)
            {
                bool hasX = enumeratorX.MoveNext();
                if (hasX != enumeratorY.MoveNext())
                {
                    return false;
                }

                if (!hasX)
                {
                    return true;
                }

                if (!Equals(enumeratorX.Current, enumeratorY.Current))
                {
                    return false;
                }
            }
        }

        private static void Flatten(Expression expression, List<Expression> expressions)
        {
            if (expression == null || expressions == null)
            {
                return;
            }

            switch (expression)
            {
                case BinaryExpression binaryExpression:
                    if (binaryExpression.Op == "|")
                    {
                        foreach (var arg in binaryExpression.Arguments)
                        {
                            Flatten(arg, expressions);
                        }
                    }
                    else
                    {
                        expressions.Add(expression);
                    }

                    break;

                case BracketExpression bracketExpression:
                    Flatten(bracketExpression.Operand, expressions);
                    break;

                default:
                    expressions.Add(expression);
                    break;
            }
        }

        private static bool IsBaseResourceType(string resourceType)
        {
            return string.Equals(resourceType, KnownResourceTypes.Resource, StringComparison.OrdinalIgnoreCase)
                || string.Equals(resourceType, KnownResourceTypes.DomainResource, StringComparison.OrdinalIgnoreCase);
        }

        private readonly record struct CacheEntry(string Expression, ParsedExpression Parsed);

        private sealed class ParsedExpression
        {
            public ParsedExpression(Expression root, Expression[] flattened, bool allNodesSupported)
            {
                Root = root;
                Flattened = flattened;
                AllNodesSupported = allNodesSupported;
            }

            public Expression Root { get; }

            public Expression[] Flattened { get; }

            public bool AllNodesSupported { get; }
        }
    }
}
