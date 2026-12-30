// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Hl7.Fhir.ElementModel;
using Microsoft.Health.Fhir.Core.Features.Definition.BundleWrappers;
using Microsoft.Health.Fhir.Core.Features.FhirPath;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Definition
{
    /// <summary>
    /// The values of a SearchParameter resource that are used to build a <see cref="SearchParameterInfo"/>.
    /// </summary>
    /// <remarks>
    /// Holds no parsed resource and is never changed, so the built-in definitions can be kept for the life of the app and
    /// shared by every <see cref="SearchParameterDefinitionManager"/>. Each manager builds its own <see cref="SearchParameterInfo"/>
    /// objects from them, because those hold per-database statuses.
    /// </remarks>
    /// <param name="Url">The canonical URL.</param>
    /// <param name="Name">The name.</param>
    /// <param name="Code">The code used in search URLs.</param>
    /// <param name="Type">The search parameter type, as written in the resource.</param>
    /// <param name="Expression">The FHIRPath expression.</param>
    /// <param name="Description">The description.</param>
    /// <param name="Base">The resource types the search parameter applies to.</param>
    /// <param name="Target">The resource types a reference search parameter can point to.</param>
    /// <param name="Component">The definition URL and expression of each component of a composite search parameter.</param>
    /// <param name="HasVectorSearchConfig">Whether the resource has the vector search configuration extension.</param>
    public sealed record SearchParameterDefinition(
#pragma warning disable CA1056 // URI-like properties should not be strings. Each SearchParameterInfo parses it, so an invalid URL is reported as an issue.
        string Url,
#pragma warning restore CA1056
        string Name,
        string Code,
        string Type,
        string Expression,
        string Description,
        IReadOnlyList<string> Base,
        IReadOnlyList<string> Target,
        IReadOnlyList<(string Definition, string Expression)> Component,
        bool HasVectorSearchConfig)
    {
        internal static SearchParameterDefinition Create(ITypedElement searchParameter) => Create(new SearchParameterWrapper(searchParameter));

        // The collections are immutable because the built-in definitions are shared by every manager.
        internal static SearchParameterDefinition Create(SearchParameterWrapper wrapper) => new(
            wrapper.Url,
            wrapper.Name,
            wrapper.Code,
            wrapper.Type,
            wrapper.Expression,
            wrapper.Description,
            wrapper.Base.ToImmutableArray(),
            wrapper.Target.ToImmutableArray(),
            wrapper.Component.Select(component => (GetComponentDefinition(component), component.Scalar("expression")?.ToString())).ToImmutableArray(),
            wrapper.HasVectorSearchConfig);

        // In Stu3 the URL is under 'definition.reference'.
        private static string GetComponentDefinition(ITypedElement component) =>
            component.Scalar("definition.reference")?.ToString() ?? component.Scalar("definition")?.ToString();
    }
}
