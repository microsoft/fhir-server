// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features.Caching;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Definition
{
    /// <summary>
    /// The search parameters from the embedded FHIR specification (<c>search-parameters.json</c>) and Microsoft
    /// default (<c>ms-search-parameters.json</c>) files, in that order. Loaded once while the app starts; the files never change.
    /// </summary>
    /// <remarks>
    /// Only the values needed to build search parameters are kept; the parsed files are freed after loading. Each
    /// <see cref="SearchParameterDefinitionManager"/> builds its own search parameter objects from them, because those hold per-database statuses.
    /// </remarks>
    public sealed class BuiltInSearchParameterCache : GlobalCache<IReadOnlyList<SearchParameterDefinition>>
    {
        private readonly IModelInfoProvider _modelInfoProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="BuiltInSearchParameterCache"/> class.
        /// </summary>
        /// <param name="modelInfoProvider">The model info provider for the FHIR version whose files are read.</param>
        /// <param name="logger">The logger.</param>
        public BuiltInSearchParameterCache(IModelInfoProvider modelInfoProvider, ILogger<BuiltInSearchParameterCache> logger)
            : base(logger)
        {
            _modelInfoProvider = EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider));
        }

        /// <inheritdoc />
        protected override ValueTask<IReadOnlyList<SearchParameterDefinition>> GetRemoteDataAsync(bool async, CancellationToken cancellationToken) =>
            new(Array.AsReadOnly(Read("search-parameters.json").Concat(Read("ms-search-parameters.json")).ToArray()));

        private IEnumerable<SearchParameterDefinition> Read(string fileName) =>
            SearchParameterDefinitionBuilder.ReadEmbeddedSearchParameters(fileName, _modelInfoProvider).Entries.Select(e => SearchParameterDefinition.Create(e.Resource));
    }
}
