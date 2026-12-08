// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration.Merge;
using Microsoft.Health.SqlServer.Features.Schema.Model;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration
{
    internal abstract class MergeSearchParameterRowGenerator<TSearchValue, TRow> : ITableValuedParameterRowGenerator<IReadOnlyList<MergeResourceWrapper>, TRow>
        where TRow : struct
    {
        private readonly SearchParameterToSearchValueTypeMap _searchParameterTypeMap;

        // Generated structs have no custom hashing. Full-field comparers avoid quadratic chains
        // when many distinct search rows share the resource type at the start of the struct.
        private readonly IEqualityComparer<TRow> _rowComparer;
        private readonly bool _isConvertSearchValueOverridden;
        private bool _isInitialized;

        protected MergeSearchParameterRowGenerator(SqlServerFhirModel model, SearchParameterToSearchValueTypeMap searchParameterTypeMap, IEqualityComparer<TRow> rowComparer = null)
        {
            EnsureArg.IsNotNull(model, nameof(model));
            EnsureArg.IsNotNull(searchParameterTypeMap, nameof(searchParameterTypeMap));

            Model = model;
            _searchParameterTypeMap = searchParameterTypeMap;
            _rowComparer = rowComparer;
            _isConvertSearchValueOverridden = GetType().GetMethod(nameof(ConvertSearchValue), BindingFlags.Instance | BindingFlags.NonPublic).DeclaringType != typeof(MergeSearchParameterRowGenerator<TSearchValue, TRow>);
        }

        protected SqlServerFhirModel Model { get; }

        public virtual IEnumerable<TRow> GenerateRows(IReadOnlyList<MergeResourceWrapper> resources)
        {
            EnsureInitialized();

            var resultsForDedupping = new HashSet<TRow>(_rowComparer);

            for (int i = 0; i < resources.Count; i++)
            {
                MergeResourceWrapper merge = resources[i];
                if (merge.ResourceWrapper.IsHistory)
                {
                    continue;
                }

                IReadOnlyCollection<SearchIndexEntry> searchIndices = merge.ResourceWrapper.SearchIndices;
                if (searchIndices == null || searchIndices.Count == 0)
                {
                    continue;
                }

                short typeId = Model.GetResourceTypeId(merge.ResourceWrapper.ResourceTypeName);
                long resourceSurrogateId = merge.ResourceWrapper.ResourceSurrogateId;
                resultsForDedupping.Clear();

                foreach (SearchIndexEntry v in searchIndices)
                {
                    if (v.SearchParameter.VectorConfig != null || _searchParameterTypeMap.GetSearchValueType(v) != typeof(TSearchValue))
                    {
                        continue;
                    }

                    short searchParamId = Model.GetSearchParamId(v.SearchParameter.Url);

                    if (!_isConvertSearchValueOverridden)
                    {
                        var searchValue = (TSearchValue)v.Value;

                        // save an array allocation
                        if (TryGenerateRow(typeId, resourceSurrogateId, searchParamId, searchValue, resultsForDedupping, out TRow row))
                        {
                            yield return row;
                        }
                    }
                    else
                    {
                        foreach (var searchValue in ConvertSearchValue(v))
                        {
                            if (TryGenerateRow(typeId, resourceSurrogateId, searchParamId, searchValue, resultsForDedupping, out TRow row))
                            {
                                yield return row;
                            }
                        }
                    }
                }
            }
        }

        protected void EnsureInitialized()
        {
            if (Volatile.Read(ref _isInitialized))
            {
                return;
            }

            Initialize();

            Volatile.Write(ref _isInitialized, true);
        }

        protected virtual IEnumerable<TSearchValue> ConvertSearchValue(SearchIndexEntry entry) => new[] { (TSearchValue)entry.Value };

        protected virtual void Initialize()
        {
        }

        internal abstract bool TryGenerateRow(short resourceTypeId, long resourceRecordId, short searchParamId, TSearchValue searchValue, HashSet<TRow> results, out TRow row);
    }
}
