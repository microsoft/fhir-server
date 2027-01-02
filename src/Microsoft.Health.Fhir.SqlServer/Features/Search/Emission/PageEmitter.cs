// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

internal sealed class PageEmitter(StringBuilder sql, ISqlServerFhirModel model, HashingSqlQueryParameterManager parameters, bool hasMinMax)
{
    private static readonly EquatableArray<UniqueKey> IndexKey = [new(ColumnSet.Key, KeyProvenance.Index)];
    private static readonly EquatableArray<UniqueKey> WriterKey = [new(ColumnSet.Key, KeyProvenance.Writer)];

    /// <summary>Writes the relations that order and cut the page.</summary>
    /// <param name="page">The requested order and page.</param>
    /// <param name="numbered">Whether later statements need the position of each row.</param>
    /// <returns>The shape of the fetched rows.</returns>
    internal RowShape Emit(OrderAndPage page, bool numbered)
    {
        var ordering = Ordering(page);
        bool valued = page.Phase == SortPhase.Valued;
        var columns = valued ? ColumnSet.Key | ColumnSet.SortValue : ColumnSet.Key;
        var shape = new RowShape(columns, valued && hasMinMax ? WriterKey : IndexKey, ordering);
        if (valued)
        {
            var sort = (OrderSpec.SearchValue)page.Order;
            bool date = sort.Parameter.Type == SearchParamType.Date;
            bool ascending = sort.Direction == SortOrder.Ascending;
            var table = date ? VLatest.DateTimeSearchParam.TableName : VLatest.StringSearchParam.TableName;
            var column = date ? "s.StartDateTime" : "s.Text";
            var value = hasMinMax ? column : ascending ? $"MIN({column})" : $"MAX({column})";
            sql.Append("Sorted AS (");
            var close = KeySetEmitter.OpenUnique(sql, shape);
            var id = parameters.AddParameter(VLatest.SearchParam.SearchParamId, model.GetSearchParamId(sort.Parameter.Url), true);
            sql.Append($"SELECT m.T1, m.Sid1, {value} AS SortValue FROM Matched m JOIN {table} s ON s.ResourceTypeId = m.T1 AND s.ResourceSurrogateId = m.Sid1 WHERE s.SearchParamId = {id}");
            sql.Append(!hasMinMax ? " GROUP BY m.T1, m.Sid1" : ascending ? " AND s.IsMin = 1" : " AND s.IsMax = 1");
            sql.Append(close).Append("),\n");
        }

        sql.Append($"Fetched AS (SELECT TOP ({parameters.AddParameter(page.Fetch, false)}) T1, Sid1");
        sql.Append(valued ? ", SortValue" : string.Empty);
        if (numbered)
        {
            sql.Append(", ROW_NUMBER() OVER (ORDER BY ");
            OrderBy(sql, ordering);
            sql.Append(") AS [Row]");
        }

        sql.Append(valued ? "\nFROM Sorted" : "\nFROM Matched");
        if (page.Cursor != null)
        {
            sql.Append(" WHERE ");
            Seek(page.Cursor, ordering);
        }

        sql.Append(" ORDER BY ");
        OrderBy(sql, ordering);
        sql.Append(')');
        return numbered ? shape with { AvailableColumns = columns | ColumnSet.Row } : shape;
    }

    internal static void OrderBy(StringBuilder sql, EquatableArray<OrderColumn> order, string prefix = "")
    {
        for (int i = 0; i < order.Count; i++)
        {
            sql.Append(i == 0 ? string.Empty : ", ");
            sql.Append(prefix).Append(Name(order[i].Column)).Append(order[i].Direction == SortOrder.Ascending ? " ASC" : " DESC");
        }
    }

    private static EquatableArray<OrderColumn> Ordering(OrderAndPage page)
    {
        var direction = page.Order.Direction;
        var type = new OrderColumn(ColumnSet.Type, SortOrder.Ascending);
        var sid = new OrderColumn(ColumnSet.Surrogate, SortOrder.Ascending);
        return page.Order switch
        {
            OrderSpec.TypeThenSurrogate => [new(ColumnSet.Type, direction), new(ColumnSet.Surrogate, direction)],
            OrderSpec.Surrogate => [new(ColumnSet.Surrogate, direction), type],
            OrderSpec.SearchValue when page.Phase == SortPhase.Missing => [sid, type],
            OrderSpec.SearchValue when page.Phase == SortPhase.Valued => [new(ColumnSet.SortValue, direction), sid, type],
            _ => throw new ArgumentOutOfRangeException(nameof(page)),
        };
    }

    private static string Name(ColumnSet column) => column switch
    {
        ColumnSet.Type => "T1",
        ColumnSet.Surrogate => "Sid1",
        ColumnSet.SortValue => "SortValue",
        _ => throw new ArgumentOutOfRangeException(nameof(column)),
    };

    private void Seek(PageCursor cursor, EquatableArray<OrderColumn> ordering)
    {
        List<(string Name, object Parameter)> equal = [];
        sql.Append('(');
        foreach (var column in ordering)
        {
            if (column.Column == ColumnSet.Type && !cursor.ResourceTypeId.HasValue)
            {
                continue;
            }

            object parameter = column.Column switch
            {
                ColumnSet.Type => parameters.AddParameter(cursor.ResourceTypeId.Value, false),
                ColumnSet.Surrogate => parameters.AddParameter(cursor.SurrogateId, false),
                ColumnSet.SortValue when cursor.TextValue != null => parameters.AddParameter(VLatest.StringSearchParam.Text, cursor.TextValue, false),
                ColumnSet.SortValue => parameters.AddParameter(VLatest.DateTimeSearchParam.StartDateTime, cursor.SortValue.Value, false),
                _ => throw new ArgumentOutOfRangeException(nameof(ordering)),
            };
            var name = Name(column.Column);
            sql.Append(equal.Count == 0 ? "(" : " OR (");
            foreach (var (prior, bound) in equal)
            {
                sql.Append($"{prior} = {bound} AND ");
            }

            sql.Append($"{name} {(column.Direction == SortOrder.Ascending ? ">" : "<")} {parameter})");
            equal.Add((name, parameter));
        }

        sql.Append(')');
    }
}
