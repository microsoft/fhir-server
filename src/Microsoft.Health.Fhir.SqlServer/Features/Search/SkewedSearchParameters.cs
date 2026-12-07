// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using EnsureThat;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    /// <summary>
    /// The URLs of one partition's search parameters whose data is so uneven that SQL shouldn't reuse a cached query plan for them.
    /// </summary>
    internal sealed class SkewedSearchParameters
    {
        private readonly FrozenSet<string> _urls;

        public SkewedSearchParameters(IEnumerable<string> urls)
        {
            _urls = EnsureArg.IsNotNull(urls, nameof(urls)).ToFrozenSet(StringComparer.Ordinal);
        }

        /// <summary>
        /// Gets the value when no search parameter is skewed, or the check is off.
        /// </summary>
        public static SkewedSearchParameters None { get; } = new([]);

        /// <summary>
        /// Gets whether a search parameter is skewed.
        /// </summary>
        /// <param name="url">The search parameter URL.</param>
        /// <returns><see langword="true"/> if the search parameter is skewed.</returns>
        public bool Contains(string url) => _urls.Contains(url);
    }
}
