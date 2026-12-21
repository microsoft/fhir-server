// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search
{
    /// <summary>
    /// Extracts <see cref="SearchIndexEntry"/> instances directly from an Ignixa <see cref="IElement"/>
    /// without converting to Firely <c>ITypedElement</c> or <c>ResourceElement</c>.
    /// </summary>
    public interface IIgnixaElementSearchIndexer
    {
        /// <summary>
        /// Extracts all search index entries for the specified resource element.
        /// </summary>
        /// <param name="resource">The Ignixa resource element.</param>
        /// <returns>The extracted, deduplicated search index entries.</returns>
        IReadOnlyCollection<SearchIndexEntry> Extract(IElement resource);
    }
}
