// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    /// <summary>
    /// Collects the value a search sorted by a search parameter ordered each match by, so that the results of several
    /// databases can be merged in the same order. A match without a collected value was read in the phase of the search
    /// that returns the resources missing the sort value.
    /// </summary>
    internal sealed class SortValueCollector
    {
        private readonly ConcurrentDictionary<(short ResourceTypeId, long ResourceSurrogateId), object> _values = new();

        /// <summary>
        /// Records the sort value of a match: a <see cref="System.DateTime"/> for a date parameter, or a string.
        /// </summary>
        public void Add(short resourceTypeId, long resourceSurrogateId, object value)
        {
            _values[(resourceTypeId, resourceSurrogateId)] = value;
        }

        public bool TryGetValue(short resourceTypeId, long resourceSurrogateId, out object value)
        {
            return _values.TryGetValue((resourceTypeId, resourceSurrogateId), out value);
        }
    }
}
