// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors
{
    /// <summary>
    /// Selects the index table for a normalized search parameter. Token fields can use different tables.
    /// </summary>
    internal sealed class SearchParamTableExpressionQueryGeneratorFactory : DefaultExpressionVisitor<object, SearchParamTableExpressionQueryGenerator>
    {
        private readonly SearchParameterToSearchValueTypeMap _searchParameterToSearchValueTypeMap;
        private readonly ConcurrentDictionary<Uri, SearchParamTableExpressionQueryGenerator> _cache = new ConcurrentDictionary<Uri, SearchParamTableExpressionQueryGenerator>();

        public SearchParamTableExpressionQueryGeneratorFactory(SearchParameterToSearchValueTypeMap searchParameterToSearchValueTypeMap)
        {
            EnsureArg.IsNotNull(searchParameterToSearchValueTypeMap, nameof(searchParameterToSearchValueTypeMap));
            _searchParameterToSearchValueTypeMap = searchParameterToSearchValueTypeMap;
        }

        public SearchParamTableExpressionQueryGenerator GetGenerator(SearchParameterInfo param)
        {
            switch (param.Type)
            {
                case SearchParamType.Token:
                    return TokenQueryGenerator.Instance;
                case SearchParamType.Date:
                    return DateTimeQueryGenerator.Instance;
                case SearchParamType.Number:
                    return NumberQueryGenerator.Instance;
                case SearchParamType.Quantity:
                    return QuantityQueryGenerator.Instance;
                case SearchParamType.Reference:
                    return ReferenceQueryGenerator.Instance;
                case SearchParamType.String:
                    return StringQueryGenerator.Instance;
                case SearchParamType.Uri:
                    return UriQueryGenerator.Instance;
                case SearchParamType.Composite:
                    Type searchValueType = _searchParameterToSearchValueTypeMap.GetSearchValueType(param);
                    if (searchValueType == typeof(ValueTuple<TokenSearchValue, QuantitySearchValue>))
                    {
                        return TokenQuantityCompositeQueryGenerator.Instance;
                    }

                    if (searchValueType == typeof(ValueTuple<ReferenceSearchValue, TokenSearchValue>))
                    {
                        return ReferenceTokenCompositeQueryGenerator.Instance;
                    }

                    if (searchValueType == typeof(ValueTuple<TokenSearchValue, TokenSearchValue>))
                    {
                        return TokenTokenCompositeQueryGenerator.Instance;
                    }

                    if (searchValueType == typeof(ValueTuple<TokenSearchValue, DateTimeSearchValue>))
                    {
                        return TokenDateTimeCompositeQueryGenerator.Instance;
                    }

                    if (searchValueType == typeof(ValueTuple<TokenSearchValue, StringSearchValue>))
                    {
                        return TokenStringCompositeQueryGenerator.Instance;
                    }

                    if (searchValueType == typeof(ValueTuple<TokenSearchValue, NumberSearchValue, NumberSearchValue>))
                    {
                        return TokenNumberNumberQueryGenerator.Instance;
                    }

                    throw new InvalidOperationException($"Unexpected composite search parameter {param.Url}");

                default:
                    throw new InvalidOperationException($"Unexpected search parameter type {param.Type}");
            }
        }

        public override SearchParamTableExpressionQueryGenerator VisitSearchParameter(SearchParameterExpression expression, object context)
        {
            var searchParameterInfo = expression.Parameter;
            if (searchParameterInfo.ColumnLocation().HasFlag(SearchParameterColumnLocation.ResourceTable))
            {
                return null;
            }

            if (searchParameterInfo.Type == SearchParamType.Token)
            {
                return expression.Expression.AcceptVisitor(this, context);
            }

            if (!_cache.TryGetValue(searchParameterInfo.Url, out var generator))
            {
                generator = GetGenerator(searchParameterInfo);
                _cache.TryAdd(searchParameterInfo.Url, generator);
            }

            return generator;
        }

        public override SearchParamTableExpressionQueryGenerator VisitBinary(BinaryExpression expression, object context)
        {
            throw new InvalidOperationException("Not expecting a BinaryExpression under a Token search param.");
        }

        public override SearchParamTableExpressionQueryGenerator VisitMissingField(MissingFieldExpression expression, object context)
        {
            return expression.FieldName switch
            {
                FieldName.ReferenceResourceType or FieldName.ReferenceBaseUri => ReferenceQueryGenerator.Instance,
                _ => TokenQueryGenerator.Instance,
            };
        }

        public override SearchParamTableExpressionQueryGenerator VisitString(StringExpression expression, object context)
        {
            if (expression.FieldName == FieldName.TokenText)
            {
                return TokenTextQueryGenerator.Instance;
            }

            return TokenQueryGenerator.Instance;
        }

        public override SearchParamTableExpressionQueryGenerator VisitMultiary(MultiaryExpression expression, object context) =>
            FirstGenerator(expression, context);

        public override SearchParamTableExpressionQueryGenerator VisitUnion(UnionExpression expression, object context) =>
            FirstGenerator(expression, context);

        private SearchParamTableExpressionQueryGenerator FirstGenerator(IExpressionsContainer expression, object context)
        {
            for (int i = 0; i < expression.Expressions.Count; i++)
            {
                if (expression.Expressions[i].AcceptVisitor(this, context) is { } generator)
                {
                    return generator;
                }
            }

            return null;
        }
    }
}
