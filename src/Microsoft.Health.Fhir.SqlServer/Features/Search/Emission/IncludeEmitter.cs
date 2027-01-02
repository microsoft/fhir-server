// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

internal sealed class IncludeEmitter(KeySetEmitter keys, HashingSqlQueryParameterManager parameters)
{
    internal void Emit(IncludePlan plan, List<string> relations)
    {
        var producers = plan.Edges.SelectMany(e => e.Producers).OfType<ProducerRef.Edge>().Select(p => p.Id).ToHashSet();
        bool count = plan.Mode == IncludeMode.OperationCount;
        var limit = count ? null : parameters.AddParameter(plan.PerEdgeLimit, false);
        var fetch = count ? null : parameters.AddParameter((long)plan.PerEdgeLimit + 1, false);
        var cursor = string.Empty;
        if (!count && plan.Cursor != null)
        {
            var type = parameters.AddParameter(plan.Cursor.ResourceTypeId, false);
            var sid = parameters.AddParameter(plan.Cursor.SurrogateId, false);
            cursor = $" AND (T1 > {type} OR (T1 = {type} AND Sid1 > {sid}))";
        }

        var outputs = new List<string>();
        foreach (var edge in plan.Edges)
        {
            var edgeName = $"edge{edge.Id}";
            var candidates = $"candidate{edge.Id}";
            relations.Add($"{candidates} AS ({Candidates(edge)})");
            string exclusion = $"NOT EXISTS (SELECT 1 FROM PageMatches pm WHERE pm.T1 = {candidates}.T1 AND pm.Sid1 = {candidates}.Sid1)";
            bool producer = producers.Contains(edge.Id);
            var top = count || producer ? string.Empty : $"TOP ({fetch}) ";
            var order = count || producer ? string.Empty : " ORDER BY T1, Sid1";
            var seek = producer ? string.Empty : cursor;
            relations.Add($"{edgeName} AS (SELECT {top}T1, Sid1 FROM {candidates} WHERE {exclusion}{seek}{order})");
            if (count)
            {
                outputs.Add($"SELECT T1, Sid1, 0 AS IsPartial FROM {edgeName}");
                continue;
            }

            // A page cursor restricts the output of a producer, never the rows its descendants can traverse.
            var visible = producer ? $"(SELECT TOP ({fetch}) T1, Sid1 FROM {edgeName} WHERE 1 = 1{cursor} ORDER BY T1, Sid1) visible" : edgeName;
            outputs.Add($"SELECT T1, Sid1, CASE WHEN COUNT_BIG(*) OVER () > {limit} THEN 1 ELSE 0 END AS IsPartial FROM {visible}");
        }

        relations.Add($"Included AS (SELECT T1, Sid1, MAX(IsPartial) AS IsPartial FROM ({string.Join("\nUNION ALL\n", outputs)}) AS combined GROUP BY T1, Sid1)");
    }

    private string Candidates(IncludeEdge edge)
    {
        if (edge.Producers.Count == 0)
        {
            return "SELECT T1, Sid1 FROM PageMatches WHERE 1 = 0";
        }

        var seeds = edge.Producers.Select(producer => producer is ProducerRef.Edge prior
            ? $"SELECT T1, Sid1 FROM edge{prior.Id}"
            : "SELECT T1, Sid1 FROM PageMatches");
        var candidate = edge.Reversed ? "refSource" : "refTarget";
        var join = edge.Reversed
            ? """
              JOIN dbo.Resource refTarget ON refTarget.ResourceTypeId = seed.T1 AND refTarget.ResourceSurrogateId = seed.Sid1
              JOIN dbo.ReferenceSearchParam link ON link.ReferenceResourceTypeId = refTarget.ResourceTypeId AND link.ReferenceResourceId = refTarget.ResourceId
              JOIN dbo.Resource refSource ON refSource.ResourceTypeId = link.ResourceTypeId AND refSource.ResourceSurrogateId = link.ResourceSurrogateId
              """
            : """
              JOIN dbo.ReferenceSearchParam link ON link.ResourceTypeId = seed.T1 AND link.ResourceSurrogateId = seed.Sid1
              JOIN dbo.Resource refTarget ON refTarget.ResourceTypeId = link.ReferenceResourceTypeId AND refTarget.ResourceId = link.ReferenceResourceId
              """;
        var predicates = new List<string> { "link.BaseUri IS NULL", $"{candidate}.IsHistory = 0", $"{candidate}.IsDeleted = 0" };
        if (edge.ReferenceSearchParamId is short parameter)
        {
            predicates.Add($"link.SearchParamId = {parameter}");
        }

        if (edge.SeedTypes.Count != 0)
        {
            predicates.Add(KeySetEmitter.Types("seed.T1", edge.SeedTypes));
        }

        if (edge.ProducedTypes.Count != 0)
        {
            predicates.Add(KeySetEmitter.Types($"{candidate}.ResourceTypeId", edge.ProducedTypes));
        }

        return $"""
            SELECT {candidate}.ResourceTypeId AS T1, {candidate}.ResourceSurrogateId AS Sid1
            FROM ({string.Join("\nUNION ALL\n", seeds)}) AS seed
            {join}
            WHERE {string.Join(" AND ", predicates)}{keys.Authorize(edge.Auth, candidate)}
            GROUP BY {candidate}.ResourceTypeId, {candidate}.ResourceSurrogateId
            """;
    }
}
