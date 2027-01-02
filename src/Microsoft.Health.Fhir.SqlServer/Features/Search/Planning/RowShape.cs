// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

[Flags]
internal enum ColumnSet
{
    None = 0,
    Type = 1,
    Surrogate = 2,
    Key = Type | Surrogate,
    SortValue = 4,
    Row = 8,
    RawResource = 16,
}

internal enum KeyProvenance
{
    Index,
    Writer,
}

internal enum StatementId
{
    Match,
    Page,
    Includes,
    Count,
}

internal enum AuthDomain
{
    Matches,
    Traversal,
}

internal sealed record RowShape(
    ColumnSet AvailableColumns,
    EquatableArray<UniqueKey> UniqueKeys,
    EquatableArray<OrderColumn> Ordering,
    StatementId StatementId,
    AuthDomain AuthDomain)
{
    internal bool IsUniqueOn(ColumnSet columns) =>
        AvailableColumns.HasFlag(columns) && UniqueKeys.Any(k => k.Provenance == KeyProvenance.Index && columns.HasFlag(k.Columns));
}
