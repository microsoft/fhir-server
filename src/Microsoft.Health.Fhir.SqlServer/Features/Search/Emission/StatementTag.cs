// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.SqlServer;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

internal static class StatementTag
{
    internal const string ParametersHashStart = "/* HASH ";
    internal const string ParametersHashEnd = " */";

    internal static void Append(IndentedStringBuilder sql, string hash, StatementId statement, HashingSqlQueryParameterManager parameters, bool reusePlans, string queryShape)
    {
        // The FHIR query shape keeps its documented key. The plan hash is the one a custom query is named after.
        sql.Append("/* ");
        if (!string.IsNullOrEmpty(queryShape))
        {
            sql.Append("fhir=").Append(queryShape).Append(' ');
        }

        sql.Append("plan=").Append(hash).Append(" stmt=").Append(Name(statement)).Append(" */");
        if (!reusePlans && parameters.HasParametersToHash)
        {
            sql.Append(ParametersHashStart);
            parameters.AppendHash(sql);
            parameters.AppendHashedParameterNames(sql);
            sql.Append(ParametersHashEnd);
        }
    }

    private static string Name(StatementId statement) => statement switch
    {
        StatementId.Match => "match",
        StatementId.Page => "page",
        StatementId.Includes => "includes",
        StatementId.Count => "count",
        _ => throw new ArgumentOutOfRangeException(nameof(statement)),
    };
}
