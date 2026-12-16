// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Models;
using SearchParamType = Microsoft.Health.Fhir.ValueSets.SearchParamType;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage
{
    /// <summary>
    /// Maintains a mapping from search parameters to a "representative" type. This is
    /// either one that implements ISearchValue, or for composites, a ValueTuple with the component types as type arguments,
    /// for example: <see cref="ValueTuple{UriSearchValue}"/>
    /// </summary>
    internal class SearchParameterToSearchValueTypeMap
    {
        private readonly ConcurrentDictionary<string, Type> _compositeMap = new ConcurrentDictionary<string, Type>();

        public Type GetSearchValueType(SearchParameterInfo searchParameter)
        {
            if (searchParameter.Type != SearchParamType.Composite)
            {
                return GetSearchValueTypeForSearchParameterType(searchParameter.Type);
            }

            var componentTypes = searchParameter.Component
                .Select(component => GetSearchValueTypeForSearchParameterType(component.ResolvedSearchParameter.Type))
                .ToArray();
            string key = string.Join("|", componentTypes.Select(type => type.FullName));
            return _compositeMap.GetOrAdd(key, _ => GetCompositeSearchValueType(componentTypes));
        }

        public Type GetSearchValueType(SearchIndexEntry searchIndexEntry)
        {
            if (searchIndexEntry.Value is CompositeSearchValue)
            {
                return GetSearchValueType(searchIndexEntry.SearchParameter);
            }

            Type searchValueType = searchIndexEntry.Value.GetType();

            Debug.Assert(searchValueType == GetSearchValueType(searchIndexEntry.SearchParameter), "Getting the search value type from the search parameter produced a different result from calling searchValue.GetType()");

            return searchValueType;
        }

        private static Type GetCompositeSearchValueType(Type[] componentTypes)
        {
            return typeof(Tuple).Assembly.GetType($"{typeof(ValueTuple).FullName}`{componentTypes.Length}", throwOnError: true)
                .MakeGenericType(componentTypes);
        }

        private static Type GetSearchValueTypeForSearchParameterType(SearchParamType searchParameterType) =>
            searchParameterType switch
            {
                SearchParamType.Number => typeof(NumberSearchValue),
                SearchParamType.Date => typeof(DateTimeSearchValue),
                SearchParamType.String => typeof(StringSearchValue),
                SearchParamType.Token => typeof(TokenSearchValue),
                SearchParamType.Reference => typeof(ReferenceSearchValue),
                SearchParamType.Quantity => typeof(QuantitySearchValue),
                SearchParamType.Uri => typeof(UriSearchValue),
                _ => throw new ArgumentOutOfRangeException(nameof(searchParameterType)),
            };
    }
}
