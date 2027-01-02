// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

internal sealed class IncludeEmitter(StringBuilder sql, KeySetEmitter keys, HashingSqlQueryParameterManager parameters)
{
    /// <summary>Appends the include relations to a statement that already has a relation.</summary>
    /// <param name="plan">The edges to traverse from the page matches.</param>
    internal void Emit(IncludePlan plan)
    {
        HashSet<int> producers = null;
        foreach (var edge in plan.Edges)
        {
            foreach (var producer in edge.Producers)
            {
                if (producer is ProducerRef.Edge prior)
                {
                    (producers ??= []).Add(prior.Id);
                }
            }
        }

        bool count = plan.Mode == IncludeMode.OperationCount;
        var limit = count ? null : parameters.AddParameter(plan.PerEdgeLimit, false);
        var fetch = count ? null : parameters.AddParameter((long)plan.PerEdgeLimit + 1, false);
        bool seek = !count && plan.Cursor != null;
        var type = seek ? parameters.AddParameter(plan.Cursor.ResourceTypeId, false) : null;
        var sid = seek ? parameters.AddParameter(plan.Cursor.SurrogateId, false) : null;
        foreach (var edge in plan.Edges)
        {
            bool producer = producers?.Contains(edge.Id) == true;
            sql.Append($",\ncandidate{edge.Id} AS (");
            Candidates(edge);
            sql.Append($"),\nedge{edge.Id} AS (SELECT ");
            if (!count && !producer)
            {
                sql.Append($"TOP ({fetch}) ");
            }

            sql.Append($"T1, Sid1 FROM candidate{edge.Id} WHERE NOT EXISTS (SELECT 1 FROM PageMatches pm WHERE pm.T1 = candidate{edge.Id}.T1 AND pm.Sid1 = candidate{edge.Id}.Sid1)");
            if (!producer)
            {
                After(type, sid);
                sql.Append(count ? string.Empty : " ORDER BY T1, Sid1");
            }

            sql.Append(')');
        }

        sql.Append(",\nIncluded AS (SELECT T1, Sid1, MAX(IsPartial) AS IsPartial FROM (");
        for (int i = 0; i < plan.Edges.Count; i++)
        {
            var edge = plan.Edges[i];
            sql.Append(i == 0 ? string.Empty : "\nUNION ALL\n");
            if (count)
            {
                sql.Append($"SELECT T1, Sid1, 0 AS IsPartial FROM edge{edge.Id}");
                continue;
            }

            sql.Append($"SELECT T1, Sid1, CASE WHEN COUNT_BIG(*) OVER () > {limit} THEN 1 ELSE 0 END AS IsPartial FROM ");
            if (producers?.Contains(edge.Id) == true)
            {
                // A page cursor restricts the output of a producer, never the rows its descendants can traverse.
                sql.Append($"(SELECT TOP ({fetch}) T1, Sid1 FROM edge{edge.Id} WHERE 1 = 1");
                After(type, sid);
                sql.Append(" ORDER BY T1, Sid1) visible");
            }
            else
            {
                sql.Append($"edge{edge.Id}");
            }
        }

        sql.Append(") AS combined GROUP BY T1, Sid1)");
    }

    private void After(SqlParameter type, SqlParameter sid)
    {
        if (sid != null)
        {
            sql.Append($" AND (T1 > {type} OR (T1 = {type} AND Sid1 > {sid}))");
        }
    }

    private void Candidates(IncludeEdge edge)
    {
        if (edge.Producers.Count == 0)
        {
            sql.Append("SELECT T1, Sid1 FROM PageMatches WHERE 1 = 0");
            return;
        }

        var candidate = edge.Reversed ? "refSource" : "refTarget";
        sql.Append($"SELECT {candidate}.ResourceTypeId AS T1, {candidate}.ResourceSurrogateId AS Sid1\nFROM (");
        for (int i = 0; i < edge.Producers.Count; i++)
        {
            sql.Append(i == 0 ? string.Empty : "\nUNION ALL\n");
            if (edge.Producers[i] is ProducerRef.Edge prior)
            {
                sql.Append($"SELECT T1, Sid1 FROM edge{prior.Id}");
            }
            else
            {
                sql.Append("SELECT T1, Sid1 FROM PageMatches");
            }
        }

        sql.Append(edge.Reversed
            ? ") AS seed\n" +
              "JOIN dbo.Resource refTarget ON refTarget.ResourceTypeId = seed.T1 AND refTarget.ResourceSurrogateId = seed.Sid1\n" +
              "JOIN dbo.ReferenceSearchParam link ON link.ReferenceResourceTypeId = refTarget.ResourceTypeId AND link.ReferenceResourceId = refTarget.ResourceId\n" +
              "JOIN dbo.Resource refSource ON refSource.ResourceTypeId = link.ResourceTypeId AND refSource.ResourceSurrogateId = link.ResourceSurrogateId\n"
            : ") AS seed\n" +
              "JOIN dbo.ReferenceSearchParam link ON link.ResourceTypeId = seed.T1 AND link.ResourceSurrogateId = seed.Sid1\n" +
              "JOIN dbo.Resource refTarget ON refTarget.ResourceTypeId = link.ReferenceResourceTypeId AND refTarget.ResourceId = link.ReferenceResourceId\n");
        sql.Append($"WHERE link.BaseUri IS NULL AND {candidate}.IsHistory = 0 AND {candidate}.IsDeleted = 0");
        if (edge.ReferenceSearchParamId is short parameter)
        {
            sql.Append($" AND link.SearchParamId = {parameter}");
        }

        if (edge.SeedTypes.Count != 0)
        {
            sql.Append(" AND ");
            KeySetEmitter.Types(sql, "seed", "T1", edge.SeedTypes);
        }

        if (edge.ProducedTypes.Count != 0)
        {
            sql.Append(" AND ");
            KeySetEmitter.Types(sql, candidate, "ResourceTypeId", edge.ProducedTypes);
        }

        keys.Authorize(edge.Auth, candidate);
        sql.Append($"\nGROUP BY {candidate}.ResourceTypeId, {candidate}.ResourceSurrogateId");
    }
}
