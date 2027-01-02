// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using SearchParamType = Microsoft.Health.Fhir.ValueSets.SearchParamType;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

internal sealed class SearchSqlEmitter(ISqlServerFhirModel model, SchemaInformation schema)
{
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
        var leaves = new LeafPredicateEmitter(model, schema, parameters, isAsyncOperation);
        var keys = new KeySetEmitter(model, parameters, leaves, new CompartmentAuthEmitter(model, parameters), physicalShape);
        bool hasMinMax = schema.Current >= SchemaVersionConstants.AddMinMaxForDateAndStringSearchParamVersion;
        bool includeCount = plan.Includes.Mode == IncludeMode.OperationCount;
        bool count = includeCount || plan.Projection == Projection.Count;
        List<string> relations = [$"Matched AS ({keys.EmitKeySet(plan.Filter, plan.Scope)})"];
        var statement = count ? StatementId.Count : plan.Includes.Mode == IncludeMode.None ? StatementId.Page : StatementId.Includes;
        RowShape page = null;
        string matchRelations = null;
        if (includeCount)
        {
            relations.Add("PageMatches AS (SELECT T1, Sid1 FROM Matched)");
        }
        else if (!count)
        {
            page = new PageEmitter(model, parameters, hasMinMax).Emit(plan.Page, relations);
            if (plan.Includes.Mode != IncludeMode.None)
            {
                matchRelations = string.Join(",\n", relations);
                relations.Clear();
                relations.Add("Fetched AS (SELECT T1, Sid1, [Row]" + (page.AvailableColumns.HasFlag(ColumnSet.SortValue) ? ", SortValue" : string.Empty) + " FROM @FilteredData)");
                var size = parameters.AddParameter(plan.Page.PageSize, false);
                relations.Add($"PageMatches AS (SELECT T1, Sid1 FROM Fetched WHERE [Row] <= {size})");
                page = page with { StatementId = StatementId.Includes };
            }
        }

        if (includeCount || (!count && plan.Includes.Mode != IncludeMode.None))
        {
            new IncludeEmitter(keys, parameters).Emit(plan.Includes, relations);
        }

        var result = new ResultShape(
            count ? Projection.Count : plan.Projection,
            !count && plan.Includes.Mode != IncludeMode.Operation && plan.Page.Phase == SortPhase.Valued,
            !count && plan.Scope.Versions.IsHistory != false);
        string select = count
            ? $"COUNT_BIG(*) FROM {(includeCount ? "Included" : "Matched")}"
            : Project(plan, result, page, relations, parameters);
        var signature = command.Parameters.Cast<SqlParameter>().Select(p => new ParameterSignature(p.ParameterName, p.SqlDbType, p.Size, p.Precision, p.Scale));
        string hint = recompile ? " OPTION (RECOMPILE)" : reusePlans ? " OPTION (OPTIMIZE FOR UNKNOWN)" : string.Empty;
        string version = $"v1:{physicalShape}:{hasMinMax}:{recompile}:{reusePlans}";
        var hash = PlanShapeWriter.Fingerprint(plan, version, signature);
        var tag = StatementTag.Create(hash, statement, parameters, reusePlans, queryShape);
        var prefix = matchRelations == null
            ? string.Empty
            : PersistPage(plan.Page, matchRelations, StatementTag.Create(hash, StatementId.Match, parameters, reusePlans, queryShape), hint);
        var sql = $"{prefix}WITH {string.Join(",\n", relations)}\nSELECT {tag} {select}{hint};";
        return new(sql, [.. command.Parameters.Cast<SqlParameter>()], hash, result, SearchParamIds: [.. parameters.SearchParamIds.Order()]);
    }

    private static string PersistPage(OrderAndPage page, string relations, string tag, string hint)
    {
        var sort = page.Phase == SortPhase.Valued ? (OrderSpec.SearchValue)page.Order : null;
        var column = sort == null ? string.Empty : ", SortValue";
        var declaration = sort?.Parameter.Type switch
        {
            SearchParamType.Date => ", SortValue datetime2(7)",
            SearchParamType.String => ", SortValue nvarchar(256) COLLATE Latin1_General_100_CI_AI_SC",
            _ => string.Empty,
        };
        return $"""
            DECLARE @FilteredData TABLE (T1 smallint, Sid1 bigint, [Row] bigint{declaration});
            WITH {tag} {relations}
            INSERT INTO @FilteredData (T1, Sid1, [Row]{column})
            SELECT T1, Sid1, [Row]{column} FROM Fetched{hint};

            """;
    }

    private static string Project(
        SqlSearchPlan plan,
        ResultShape result,
        RowShape page,
        List<string> relations,
        HashingSqlQueryParameterManager parameters)
    {
        string rows;
        string order;
        if (plan.Includes.Mode == IncludeMode.Operation)
        {
            var fetch = parameters.AddParameter((long)plan.Includes.PerEdgeLimit + 1, false);
            rows = $"SELECT TOP ({fetch}) T1, Sid1, 0 AS IsMatch, IsPartial FROM Included ORDER BY T1, Sid1";
            order = "k.T1, k.Sid1";
        }
        else
        {
            rows = "SELECT T1, Sid1, 1 AS IsMatch, 0 AS IsPartial" + (result.HasSortValue ? ", SortValue" : string.Empty) + " FROM Fetched";
            order = PageEmitter.OrderBy(page.Ordering, "k.");
            if (plan.Includes.Mode == IncludeMode.Inline)
            {
                rows += "\nUNION ALL\nSELECT T1, Sid1, 0, IsPartial" + (result.HasSortValue ? ", NULL" : string.Empty) + " FROM Included";
                order = "k.IsMatch DESC, " + order;
            }
        }

        relations.Add($"ResultKeys AS ({rows})");
        var raw = result.Projection == Projection.KeysOnly ? "CAST(NULL AS varbinary(max)) AS RawResource" : "r.RawResource";
        var sort = result.HasSortValue ? ", k.SortValue" : string.Empty;
        var history = result.HasHistory ? ", r.IsHistory" : string.Empty;
        return $"""
            r.ResourceTypeId, r.ResourceId, r.Version, r.IsDeleted, r.ResourceSurrogateId, r.RequestMethod,
            CAST(k.IsMatch AS bit) AS IsMatch, CAST(k.IsPartial AS bit) AS IsPartial, r.IsRawResourceMetaSet, r.SearchParamHash, {raw}{sort}{history}
            FROM ResultKeys k JOIN dbo.Resource r ON r.ResourceTypeId = k.T1 AND r.ResourceSurrogateId = k.Sid1
            ORDER BY {order}
            """;
    }
}
