// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

internal sealed class PageEmitter(ISqlServerFhirModel model, HashingSqlQueryParameterManager parameters, bool hasMinMax)
{
    internal RowShape Emit(OrderAndPage page, List<string> relations)
    {
        var ordering = Ordering(page);
        bool valued = page.Phase == SortPhase.Valued;
        var columns = valued ? ColumnSet.Key | ColumnSet.SortValue : ColumnSet.Key;
        var shape = new RowShape(columns, [new(ColumnSet.Key, KeyProvenance.Index)], ordering, StatementId.Page, AuthDomain.Matches);
        if (valued)
        {
            var sort = (OrderSpec.SearchValue)page.Order;
            bool date = sort.Parameter.Type == SearchParamType.Date;
            bool ascending = sort.Direction == SortOrder.Ascending;
            var table = date ? VLatest.DateTimeSearchParam.TableName : VLatest.StringSearchParam.TableName;
            var column = date ? "s.StartDateTime" : "s.Text";
            var id = model.GetSearchParamId(sort.Parameter.Url);
            var source = $"FROM Matched m JOIN {table} s ON s.ResourceTypeId = m.T1 AND s.ResourceSurrogateId = m.Sid1 WHERE s.SearchParamId = {id}";
            var sql = hasMinMax
                ? $"SELECT m.T1, m.Sid1, {column} AS SortValue {source} AND s.{(ascending ? "IsMin" : "IsMax")} = 1"
                : $"SELECT m.T1, m.Sid1, {(ascending ? "MIN" : "MAX")}({column}) AS SortValue {source} GROUP BY m.T1, m.Sid1";
            if (hasMinMax)
            {
                shape = shape with { UniqueKeys = [new(ColumnSet.Key, KeyProvenance.Writer)] };
            }

            relations.Add($"Sorted AS ({KeySetEmitter.EnsureUnique(sql, shape)})");
        }

        var order = OrderBy(ordering);
        var sortColumn = valued ? ", SortValue" : string.Empty;
        var fetch = parameters.AddParameter(page.Fetch, false);
        var seek = page.Cursor == null ? string.Empty : " WHERE " + Seek(page, ordering);
        relations.Add($"""
            Fetched AS (SELECT TOP ({fetch}) T1, Sid1{sortColumn}, ROW_NUMBER() OVER (ORDER BY {order}) AS [Row]
            FROM {(valued ? "Sorted" : "Matched")}{seek} ORDER BY {order})
            """);
        return shape with { AvailableColumns = columns | ColumnSet.Row };
    }

    internal static string OrderBy(EquatableArray<OrderColumn> order, string prefix = "") =>
        string.Join(", ", order.Select(c => $"{prefix}{Name(c.Column)} {(c.Direction == SortOrder.Ascending ? "ASC" : "DESC")}"));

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

    private string Seek(OrderAndPage page, EquatableArray<OrderColumn> ordering)
    {
        var cursor = page.Cursor;
        var equals = new List<string>();
        var after = new List<string>();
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
                _ => throw new ArgumentOutOfRangeException(nameof(page)),
            };
            var name = Name(column.Column);
            var comparison = column.Direction == SortOrder.Ascending ? ">" : "<";
            after.Add("(" + string.Join(" AND ", equals.Append($"{name} {comparison} {parameter}")) + ")");
            equals.Add($"{name} = {parameter}");
        }

        return "(" + string.Join(" OR ", after) + ")";
    }
}
