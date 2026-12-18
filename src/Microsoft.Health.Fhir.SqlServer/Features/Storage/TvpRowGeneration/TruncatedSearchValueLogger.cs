// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration.Merge;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.TvpRowGeneration
{
    /// <summary>
    /// Logs token and quantity systems, quantity codes, and reference base URIs that are longer than the SQL data store keeps.
    /// SQL Server truncates them when they are passed to dbo.GetSystemId, dbo.GetQuantityCodeId, or the reference base URI
    /// column, so they share an index entry with other values that have the same prefix.
    /// Also logs number and quantity values that need more decimal places than the SQL data store keeps. SQL Server rounds
    /// them, so they share an index entry with other values that round to the same number.
    /// </summary>
    internal static class TruncatedSearchValueLogger
    {
        /// <summary>
        /// Logs one warning per resource type, search parameter, and value kind. The values are not logged because they
        /// may contain sensitive data.
        /// </summary>
        /// <param name="resources">The resources being written.</param>
        /// <param name="logger">The logger.</param>
        internal static void Log(IReadOnlyList<MergeResourceWrapper> resources, ILogger logger)
        {
            EnsureArg.IsNotNull(resources, nameof(resources));
            EnsureArg.IsNotNull(logger, nameof(logger));

            if (!logger.IsEnabled(LogLevel.Warning))
            {
                return;
            }

            Dictionary<(string ResourceType, Uri SearchParameter, string ValueKind, int IndexedLength), (int Count, int MaxLength)> truncated = null;

            foreach (MergeResourceWrapper merge in resources)
            {
                if (merge.ResourceWrapper.IsHistory || merge.ResourceWrapper.SearchIndices == null)
                {
                    continue;
                }

                foreach (SearchIndexEntry entry in merge.ResourceWrapper.SearchIndices)
                {
                    foreach ((string valueKind, int length, int indexedLength) in GetOverlongValues(entry.Value))
                    {
                        truncated ??= new();
                        var key = (merge.ResourceWrapper.ResourceTypeName, entry.SearchParameter.Url, valueKind, indexedLength);
                        truncated.TryGetValue(key, out (int Count, int MaxLength) current);
                        truncated[key] = (current.Count + 1, Math.Max(current.MaxLength, length));
                    }
                }
            }

            if (truncated == null)
            {
                return;
            }

            foreach (var item in truncated)
            {
                logger.LogWarning(
                    "Search values longer or more precise than the SQL data store keeps may be truncated or rounded. ResourceType={ResourceType}, SearchParameter={SearchParameter}, ValueKind={ValueKind}, Count={Count}, MaxLength={MaxLength}, IndexedLength={IndexedLength}",
                    item.Key.ResourceType,
                    item.Key.SearchParameter,
                    item.Key.ValueKind,
                    item.Value.Count,
                    item.Value.MaxLength,
                    item.Key.IndexedLength);
            }
        }

        private static IEnumerable<(string ValueKind, int Length, int IndexedLength)> GetOverlongValues(ISearchValue value)
        {
            IEnumerable<ISearchValue> values = value is CompositeSearchValue composite ? composite.Components.SelectMany(component => component) : [value];

            foreach (ISearchValue component in values)
            {
                switch (component)
                {
                    // Tokens without a code are not stored, so their systems are never truncated.
                    case TokenSearchValue token when !string.IsNullOrWhiteSpace(token.Code) && token.System?.Length > TruncatedSearchValueFinder.SystemComparedLength:
                        yield return ("System", token.System.Length, TruncatedSearchValueFinder.SystemComparedLength);
                        break;
                    case QuantitySearchValue quantity:
                        if (quantity.System?.Length > TruncatedSearchValueFinder.SystemComparedLength)
                        {
                            yield return ("System", quantity.System.Length, TruncatedSearchValueFinder.SystemComparedLength);
                        }

                        if (quantity.Code?.Length > TruncatedSearchValueFinder.QuantityCodeComparedLength)
                        {
                            yield return ("QuantityCode", quantity.Code.Length, TruncatedSearchValueFinder.QuantityCodeComparedLength);
                        }

                        if (GetExcessDecimalPlaces(quantity.Low, quantity.High) is int quantityScale)
                        {
                            yield return ("DecimalPlaces", quantityScale, TruncatedSearchValueFinder.DecimalScale);
                        }

                        break;
                    case NumberSearchValue number:
                        if (GetExcessDecimalPlaces(number.Low, number.High) is int numberScale)
                        {
                            yield return ("DecimalPlaces", numberScale, TruncatedSearchValueFinder.DecimalScale);
                        }

                        break;

                    // BaseUri uses a single-byte collation, where each UTF-16 code unit becomes at most one byte, so a UTF-16
                    // length within BaseUriComparedBytes always fits. Longer values are reported by UTF-16 length; the byte count
                    // stored can be lower only for characters outside the Basic Multilingual Plane.
                    case ReferenceSearchValue { BaseUri: { } baseUri }:
                        int baseUriLength = baseUri.ToString().Length;
                        if (baseUriLength > TruncatedSearchValueFinder.BaseUriComparedBytes)
                        {
                            yield return ("ReferenceBaseUri", baseUriLength, TruncatedSearchValueFinder.BaseUriComparedBytes);
                        }

                        break;
                }
            }
        }

        /// <summary>
        /// Returns the larger number of decimal places of <paramref name="low"/> and <paramref name="high"/> when either is
        /// rounded by the index, or <c>null</c> when both fit.
        /// </summary>
        private static int? GetExcessDecimalPlaces(decimal? low, decimal? high)
        {
            int? scale = null;
            foreach (decimal? value in new[] { low, high })
            {
                if (value is decimal d && TruncatedSearchValueFinder.ExceedsDecimalScale(d))
                {
                    scale = Math.Max(scale ?? 0, d.Scale);
                }
            }

            return scale;
        }
    }
}
