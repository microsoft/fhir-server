// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal sealed record TraversalAuth
{
    private TraversalAuth(SmartCompartmentMembershipContext compartment, MatchFilter granularScope, ResourceTypeSet allowedTypes)
    {
        Compartment = compartment;
        GranularScope = granularScope;
        AllowedTypes = allowedTypes;
    }

    internal static TraversalAuth Unrestricted { get; } = new(null, MatchFilterFactory.All, ResourceTypeSet.All);

    internal SmartCompartmentMembershipContext Compartment { get; }

    internal MatchFilter GranularScope { get; }

    internal ResourceTypeSet AllowedTypes { get; }

    internal static TraversalAuth Create(
        string compartmentResourceType,
        SmartCompartmentMembershipContext membership,
        MatchFilter granularScope,
        ResourceTypeSet allowedTypes)
    {
        if (!string.IsNullOrWhiteSpace(compartmentResourceType) &&
            (membership == null || membership.CompartmentResourceType != compartmentResourceType || string.IsNullOrWhiteSpace(membership.CompartmentResourceId)))
        {
            throw new UnauthorizedFhirActionException();
        }

        ArgumentNullException.ThrowIfNull(granularScope);
        return membership == null && granularScope is MatchFilter.All && !allowedTypes.IsRestricted
            ? Unrestricted
            : new(membership, granularScope, allowedTypes);
    }
}
