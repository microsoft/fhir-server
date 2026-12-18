// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Frozen;
using System.Collections.Generic;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Core.Features.Definition
{
    /// <summary>
    /// The compartment lookups that <see cref="CompartmentDefinitionManager"/> builds from compartment.json.
    /// </summary>
    /// <param name="SearchParams">The compartment search parameters, by resource type and then compartment type.</param>
    /// <param name="ResourceTypes">The resource types that have compartment search parameters, by compartment type.</param>
    public sealed record CompartmentLookups(
        FrozenDictionary<string, FrozenDictionary<CompartmentType, HashSet<string>>> SearchParams,
        FrozenDictionary<CompartmentType, HashSet<string>> ResourceTypes);
}
