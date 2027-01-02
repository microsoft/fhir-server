// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal sealed record OrderAndPage(OrderSpec Order, SortPhase Phase, PageCursor Cursor, int PageSize, bool Lookahead)
{
    internal long Fetch => Lookahead ? (long)PageSize + 1 : PageSize;
}
