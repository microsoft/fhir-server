// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal sealed record ChainLink(
    short ReferenceSearchParamId,
    EquatableArray<short> SourceTypes,
    EquatableArray<short> TargetTypes,
    bool Reversed,
    TraversalAuth Auth)
{
    /// <summary>Gets the authorization for the resource reached by this link.</summary>
    public TraversalAuth Auth { get; } = Auth ?? throw new ArgumentNullException(nameof(Auth));
}
