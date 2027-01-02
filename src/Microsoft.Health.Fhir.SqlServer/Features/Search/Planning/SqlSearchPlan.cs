// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal enum Projection
{
    Count,
    KeysOnly,
    KeysAndResource,
}

internal sealed record SqlSearchPlan(SearchScope Scope, MatchFilter Filter, OrderAndPage Page, IncludePlan Includes, Projection Projection);
