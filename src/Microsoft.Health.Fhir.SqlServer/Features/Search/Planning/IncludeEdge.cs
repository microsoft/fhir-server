// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal sealed record IncludeEdge(
    int Id,
    bool Reversed,
    short? ReferenceSearchParamId,
    EquatableArray<short> SeedTypes,
    EquatableArray<short> ProducedTypes,
    EquatableArray<ProducerRef> Producers,
    TraversalAuth Auth)
{
    /// <summary>Gets the authorization for included resources.</summary>
    public TraversalAuth Auth { get; } = Auth ?? throw new ArgumentNullException(nameof(Auth));
}
