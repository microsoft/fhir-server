// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.SqlServer;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

internal static class StatementTag
{
    internal const string ParametersHashStart = "/* HASH ";
    internal const string ParametersHashEnd = " */";

    internal static string Create(string hash, StatementId statement, HashingSqlQueryParameterManager parameters, bool reusePlans)
    {
        var tag = new IndentedStringBuilder(new StringBuilder());
        tag.Append($"/* fhir={hash} stmt={statement.ToString().ToLowerInvariant()} */");
        if (!reusePlans && parameters.HasParametersToHash)
        {
            tag.Append(ParametersHashStart);
            parameters.AppendHash(tag);
            parameters.AppendHashedParameterNames(tag);
            tag.Append(ParametersHashEnd);
        }

        return tag.ToString();
    }
}
