// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Data;
using Microsoft.Health.Fhir.Core.Features.Caching;
using Microsoft.Health.Fhir.Core.Models;
using Newtonsoft.Json;

namespace Microsoft.Health.Fhir.Core.Features.Search
{
    /// <summary>
    /// The code system of each coded element whose system is implicit, from the FHIR version's
    /// resourcepath-codesystem-mappings.json, keyed by element path without indexes (for example, <c>Observation.status</c>).
    /// Loaded once while the app starts; the map never changes.
    /// </summary>
    /// <remarks>
    /// Registered as a required cache, so an invalid file stops the app from starting.
    /// </remarks>
    public sealed class CodeSystemMapCache : GlobalCache<IReadOnlyDictionary<string, string>>
    {
        private readonly IModelInfoProvider _modelInfoProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="CodeSystemMapCache"/> class.
        /// </summary>
        /// <param name="modelInfoProvider">The model info provider that opens the FHIR version's mapping file.</param>
        /// <param name="logger">The logger.</param>
        public CodeSystemMapCache(IModelInfoProvider modelInfoProvider, ILogger<CodeSystemMapCache> logger)
            : base(logger)
        {
            _modelInfoProvider = EnsureArg.IsNotNull(modelInfoProvider, nameof(modelInfoProvider));
        }

        /// <inheritdoc />
        protected override ValueTask<IReadOnlyDictionary<string, string>> GetRemoteDataAsync(bool async, CancellationToken cancellationToken) => new(LoadMap());

        // The file is embedded in the assembly, so it is read synchronously.
        private FrozenDictionary<string, string> LoadMap()
        {
            using Stream file = _modelInfoProvider.OpenVersionedFileStream("resourcepath-codesystem-mappings.json");
            using var reader = new StreamReader(file);
            Dictionary<string, string> map = JsonConvert.DeserializeObject<Dictionary<string, string>>(reader.ReadToEnd())
                ?? throw new InvalidOperationException("The code system mapping file is empty.");

            return map.ToFrozenDictionary(StringComparer.Ordinal);
        }
    }
}
