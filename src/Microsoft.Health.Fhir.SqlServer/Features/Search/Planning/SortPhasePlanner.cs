// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.Fhir.Core.Features.Search;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal enum SortPhase
{
    None,
    Missing,
    Valued,
}

internal static class SortPhasePlanner
{
    internal static bool IsSentinel(ContinuationToken token) =>
        token is { SortValue: SqlSearchConstants.SortSentinelValueForCt, ResourceSurrogateId: 0 };

    internal static EquatableArray<SortPhase> Remaining(OrderSpec order, ContinuationToken token)
    {
        if (order is not OrderSpec.SearchValue)
        {
            return [SortPhase.None];
        }

        var (first, second) = order.Direction == SortOrder.Ascending
            ? (SortPhase.Missing, SortPhase.Valued)
            : (SortPhase.Valued, SortPhase.Missing);
        return token switch
        {
            null => [first, second],
            _ when IsSentinel(token) => [second],
            { SortValue: null } when second == SortPhase.Missing => [second],
            { SortValue: not null } when second == SortPhase.Valued => [second],
            _ => [first, second],
        };
    }
}
