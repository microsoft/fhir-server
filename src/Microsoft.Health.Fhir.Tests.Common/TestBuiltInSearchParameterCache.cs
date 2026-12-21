// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Tests.Common
{
    /// <summary>
    /// Creates the <see cref="BuiltInSearchParameterCache"/> that tests pass to a <see cref="SearchParameterDefinitionManager"/>.
    /// </summary>
    public static class TestBuiltInSearchParameterCache
    {
        /// <summary>
        /// Creates a cache that reads the embedded search parameter files of the given model.
        /// </summary>
        /// <param name="modelInfoProvider">The model info provider for the FHIR version whose files are read.</param>
        /// <returns>The cache.</returns>
        public static BuiltInSearchParameterCache Create(IModelInfoProvider modelInfoProvider) =>
            new(modelInfoProvider, NullLogger<BuiltInSearchParameterCache>.Instance);
    }
}
