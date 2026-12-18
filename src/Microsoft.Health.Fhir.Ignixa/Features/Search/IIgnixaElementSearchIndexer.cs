// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Text.Json;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search
{
    /// <summary>
    /// Extracts <see cref="SearchIndexEntry"/> instances directly from an Ignixa <see cref="IElement"/>
    /// or <see cref="JsonElement"/> without converting to Firely <c>ITypedElement</c> or <c>ResourceElement</c>.
    /// </summary>
    public interface IIgnixaElementSearchIndexer
    {
        /// <summary>
        /// Extracts all search index entries for the specified resource element.
        /// </summary>
        /// <param name="resource">The Ignixa resource element.</param>
        /// <returns>The extracted, deduplicated search index entries.</returns>
        IReadOnlyCollection<SearchIndexEntry> Extract(IElement resource);

        /// <summary>
        /// Extracts all search index entries directly from a parsed <see cref="JsonElement"/>.
        /// </summary>
        /// <param name="root">The parsed resource JSON object.</param>
        /// <param name="resourceType">The FHIR resource type name.</param>
        /// <param name="lastUpdatedOverride">Optional <c>meta.lastUpdated</c> override applied during import.</param>
        /// <param name="versionIdOverride">Optional <c>meta.versionId</c> override applied during import.</param>
        /// <returns>The extracted, deduplicated search index entries.</returns>
        IReadOnlyCollection<SearchIndexEntry> Extract(
            JsonElement root,
            string resourceType,
            DateTimeOffset? lastUpdatedOverride = null,
            string versionIdOverride = null);
    }
}
