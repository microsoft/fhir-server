// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal enum IncludeMode
{
    None,
    Inline,
    Operation,
    OperationCount,
}

internal sealed record IncludePlan(EquatableArray<IncludeEdge> Edges, int PerEdgeLimit, IncludeCursor Cursor, IncludeMode Mode)
{
    internal static IncludePlan None { get; } = new([], 0, null, IncludeMode.None);
}
