// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using SearchParamType = Microsoft.Health.Fhir.ValueSets.SearchParamType;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

internal sealed class SearchSqlEmitter(ISqlServerFhirModel model, SchemaInformation schema)
{
    private const int MaxRetainedCapacity = 16 * 1024;

    // A thread writes one statement at a time, so it keeps the buffer of the last one for the next, unless that one was unusually long.
    [ThreadStatic]
    private static StringBuilder _retained;

    internal SearchStatement Emit(
        SqlSearchPlan plan,
        PhysicalShape physicalShape = PhysicalShape.SemiJoin,
        bool reusePlans = false,
        bool recompile = false,
        bool isAsyncOperation = false,
        string queryShape = null)
    {
        using var command = new SqlCommand();
        var parameters = new HashingSqlQueryParameterManager(new SqlQueryParameterManager(command.Parameters));

        // Every emitter appends to this one statement. The shared query generators and the parameter hash need the wrapper.
        var sql = _retained ?? new StringBuilder(1024);
        _retained = null;
        var text = new IndentedStringBuilder(sql);
        var leaves = new LeafPredicateEmitter(sql, new(text, parameters, model, schema, isAsyncOperation));
        var keys = new KeySetEmitter(sql, model, parameters, leaves, new CompartmentAuthEmitter(model, parameters), physicalShape);
        bool hasMinMax = schema.Current >= SchemaVersionConstants.AddMinMaxForDateAndStringSearchParamVersion;
        bool includeCount = plan.Includes.Mode == IncludeMode.OperationCount;
        bool count = includeCount || plan.Projection == Projection.Count;
        bool includes = !count && plan.Includes.Mode != IncludeMode.None;
        var statement = count ? StatementId.Count : includes ? StatementId.Includes : StatementId.Page;
        var result = new ResultShape(
            count ? Projection.Count : plan.Projection,
            !count && plan.Includes.Mode != IncludeMode.Operation && plan.Page.Phase == SortPhase.Valued,
            !count && plan.Scope.Versions.IsHistory != false);
        string hint = recompile ? " OPTION (RECOMPILE)" : reusePlans ? " OPTION (OPTIMIZE FOR UNKNOWN)" : string.Empty;

        if (includes)
        {
            sql.Append($"DECLARE @FilteredData TABLE (T1 smallint, Sid1 bigint, [Row] bigint{SortValueDeclaration(plan.Page)});\n");
        }

        sql.Append("WITH ");
        int matchTag = sql.Length;
        sql.Append("Matched AS (");
        keys.EmitKeySet(plan.Filter, plan.Scope);
        sql.Append(')');
        RowShape page = null;
        if (includeCount)
        {
            sql.Append(",\nPageMatches AS (SELECT T1, Sid1 FROM Matched)");
        }
        else if (!count)
        {
            sql.Append(",\n");
            page = new PageEmitter(sql, model, parameters, hasMinMax).Emit(plan.Page, numbered: includes);
            if (includes)
            {
                // Included rows are found from the persisted page, so the page query runs once.
                string sortColumn = page.AvailableColumns.HasFlag(ColumnSet.SortValue) ? ", SortValue" : string.Empty;
                sql.Append($"\nINSERT INTO @FilteredData (T1, Sid1, [Row]{sortColumn})\nSELECT T1, Sid1, [Row]{sortColumn} FROM Fetched{hint};\n");
                sql.Append($"WITH Fetched AS (SELECT T1, Sid1, [Row]{sortColumn} FROM @FilteredData),\n");
                sql.Append($"PageMatches AS (SELECT T1, Sid1 FROM Fetched WHERE [Row] <= {parameters.AddParameter(plan.Page.PageSize, false)})");
            }
        }

        if (includeCount || includes)
        {
            new IncludeEmitter(sql, keys, parameters).Emit(plan.Includes);
        }

        if (!count)
        {
            ResultKeys(sql, plan, result, parameters);
        }

        var bound = new SqlParameter[command.Parameters.Count];
        command.Parameters.CopyTo(bound, 0);
        var hash = PlanShapeWriter.Fingerprint(plan, $"v1:{physicalShape}:{hasMinMax}:{recompile}:{reusePlans}", bound);
        sql.Append("\nSELECT ");
        StatementTag.Append(text, hash, statement, parameters, reusePlans, queryShape);
        if (count)
        {
            sql.Append(includeCount ? " COUNT_BIG(*) FROM Included" : " COUNT_BIG(*) FROM Matched");
        }
        else
        {
            Project(sql, plan, result, page.Ordering);
        }

        sql.Append(hint).Append(';');

        // The match statement precedes the parameters that complete its plan hash, so its tag is written last and read at its place.
        int tail = sql.Length;
        if (includes)
        {
            StatementTag.Append(text, hash, StatementId.Match, parameters, reusePlans, queryShape);
            sql.Append(' ');
        }

        var batch = ReadWithTailAt(sql, tail, matchTag);
        if (sql.Capacity <= MaxRetainedCapacity)
        {
            _retained = sql.Clear();
        }

        return new(batch, ImmutableCollectionsMarshal.AsImmutableArray(bound), hash, result, SearchParamIds: Sorted(parameters.SearchParamIds), Plan: plan);
    }

    /// <summary>Reads the text with everything from <paramref name="tail"/> moved to <paramref name="position"/>.</summary>
    private static string ReadWithTailAt(StringBuilder sql, int tail, int position) =>
        string.Create(sql.Length, (sql, tail, position), static (text, state) =>
        {
            var (sql, tail, position) = state;
            int moved = sql.Length - tail;
            sql.CopyTo(0, text, position);
            sql.CopyTo(tail, text[position..], moved);
            sql.CopyTo(position, text[(position + moved)..], tail - position);
        });

    private static string SortValueDeclaration(OrderAndPage page) =>
        page.Phase != SortPhase.Valued ? string.Empty : ((OrderSpec.SearchValue)page.Order).Parameter.Type switch
        {
            SearchParamType.Date => ", SortValue datetime2(7)",
            SearchParamType.String => ", SortValue nvarchar(256) COLLATE Latin1_General_100_CI_AI_SC",
            _ => string.Empty,
        };

    private static void ResultKeys(StringBuilder sql, SqlSearchPlan plan, ResultShape result, HashingSqlQueryParameterManager parameters)
    {
        if (plan.Includes.Mode == IncludeMode.Operation)
        {
            sql.Append($",\nResultKeys AS (SELECT TOP ({parameters.AddParameter((long)plan.Includes.PerEdgeLimit + 1, false)}) T1, Sid1, 0 AS IsMatch, IsPartial FROM Included ORDER BY T1, Sid1)");
            return;
        }

        sql.Append(result.HasSortValue
            ? ",\nResultKeys AS (SELECT T1, Sid1, 1 AS IsMatch, 0 AS IsPartial, SortValue FROM Fetched"
            : ",\nResultKeys AS (SELECT T1, Sid1, 1 AS IsMatch, 0 AS IsPartial FROM Fetched");
        if (plan.Includes.Mode == IncludeMode.Inline)
        {
            sql.Append(result.HasSortValue
                ? "\nUNION ALL\nSELECT T1, Sid1, 0, IsPartial, NULL FROM Included"
                : "\nUNION ALL\nSELECT T1, Sid1, 0, IsPartial FROM Included");
        }

        sql.Append(')');
    }

    private static void Project(StringBuilder sql, SqlSearchPlan plan, ResultShape result, EquatableArray<OrderColumn> ordering)
    {
        sql.Append(
            " r.ResourceTypeId, r.ResourceId, r.Version, r.IsDeleted, r.ResourceSurrogateId, r.RequestMethod,\n" +
            "CAST(k.IsMatch AS bit) AS IsMatch, CAST(k.IsPartial AS bit) AS IsPartial, r.IsRawResourceMetaSet, r.SearchParamHash, ");
        sql.Append(result.Projection == Projection.KeysOnly ? "CAST(NULL AS varbinary(max)) AS RawResource" : "r.RawResource");
        sql.Append(result.HasSortValue ? ", k.SortValue" : string.Empty);
        sql.Append(result.HasHistory ? ", r.IsHistory" : string.Empty);
        sql.Append("\nFROM ResultKeys k JOIN dbo.Resource r ON r.ResourceTypeId = k.T1 AND r.ResourceSurrogateId = k.Sid1\nORDER BY ");
        if (plan.Includes.Mode == IncludeMode.Operation)
        {
            sql.Append("k.T1, k.Sid1");
            return;
        }

        sql.Append(plan.Includes.Mode == IncludeMode.Inline ? "k.IsMatch DESC, " : string.Empty);
        PageEmitter.OrderBy(sql, ordering, "k.");
    }

    private static ImmutableArray<short> Sorted(HashSet<short> ids)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var sorted = new short[ids.Count];
        ids.CopyTo(sorted);
        Array.Sort(sorted);
        return ImmutableCollectionsMarshal.AsImmutableArray(sorted);
    }
}
