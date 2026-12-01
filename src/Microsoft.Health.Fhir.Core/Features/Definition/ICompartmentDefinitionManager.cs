// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.Core.Features.Definition
{
    public interface ICompartmentDefinitionManager
    {
        bool TryGetSearchParams(string resourceType, CompartmentType compartmentType, out HashSet<string> searchParams);

        bool TryGetResourceTypes(CompartmentType compartmentType, out HashSet<string> resourceTypes);

        /// <summary>
        /// Gets the compartment search parameters of a resource type in the order the compartment definition lists them.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <param name="compartmentType">The compartment type.</param>
        /// <param name="searchParams">The search parameter codes, in definition order.</param>
        /// <returns><c>true</c> if the resource type is a member of the compartment; otherwise <c>false</c>.</returns>
        bool TryGetSearchParamsInDefinitionOrder(string resourceType, CompartmentType compartmentType, out IReadOnlyList<string> searchParams);
    }
}
