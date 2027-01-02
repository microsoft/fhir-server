// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Data.Common;
using System.Globalization;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

internal static class SearchRowReader
{
    internal static SearchRow Read(DbDataReader reader, ResultShape shape)
    {
        if (shape.Projection == Projection.Count)
        {
            throw new InvalidOperationException("Counts do not contain resource rows.");
        }

        // SequentialAccess requires reading columns once in ordinal order.
        return new(
            reader.GetInt16(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetBoolean(3),
            reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetBoolean(6),
            reader.GetBoolean(7),
            reader.GetBoolean(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) || shape.Projection == Projection.KeysOnly ? null : reader.GetFieldValue<byte[]>(10),
            shape.HasSortValue && !reader.IsDBNull(11) ? SortValue(reader.GetValue(11)) : null,
            shape.HasHistory && reader.GetBoolean(shape.HasSortValue ? 12 : 11));
    }

    private static string SortValue(object value) => value switch
    {
        DateTime date => date.ToString("o", CultureInfo.InvariantCulture),
        DateTimeOffset offset => offset.ToString("o", CultureInfo.InvariantCulture),
        string text => text,
        _ => throw new InvalidOperationException("Unknown search sort column."),
    };
}
