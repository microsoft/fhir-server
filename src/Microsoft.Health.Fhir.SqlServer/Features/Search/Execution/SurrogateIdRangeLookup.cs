// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

/// <summary>
/// Reads the resources of one type in a surrogate id range through <c>dbo.GetResourcesByTypeAndSurrogateIdRange</c>.
/// </summary>
internal static class SurrogateIdRangeLookup
{
    internal static readonly ResultShape Result = new(Projection.KeysAndResource, false, true);

    /// <summary>Returns the statement for the range a background job passed as query hints, or null when there is none.</summary>
    internal static SearchStatement TryCreate(SearchOptions options, ISqlServerFhirModel model)
    {
        var hints = options.QueryHints;
        if (hints == null || !hints.Any(x => string.Equals(KnownQueryParameterNames.StartSurrogateId, x.Param, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var globalEnd = hints.FirstOrDefault(x => x.Param == KnownQueryParameterNames.GlobalEndSurrogateId).Value;
        return Create(
            model.GetResourceTypeId(hints.First(x => x.Param == KnownQueryParameterNames.Type).Value),
            Parse(hints.First(x => x.Param == KnownQueryParameterNames.StartSurrogateId).Value),
            Parse(hints.First(x => x.Param == KnownQueryParameterNames.EndSurrogateId).Value),
            string.IsNullOrEmpty(globalEnd) ? null : Parse(globalEnd),
            options.ResourceVersionTypes.HasFlag(ResourceVersionType.History),
            options.ResourceVersionTypes.HasFlag(ResourceVersionType.SoftDeleted));
    }

    internal static SearchStatement Create(short resourceTypeId, long startId, long endId, long? globalEndId, bool includeHistory, bool includeDeleted)
    {
        List<SqlParameter> parameters =
        [
            new() { ParameterName = "@ResourceTypeId", Value = resourceTypeId },
            new() { ParameterName = "@StartId", Value = startId },
            new() { ParameterName = "@EndId", Value = endId },
        ];
        if (globalEndId.HasValue)
        {
            parameters.Add(new() { ParameterName = "@GlobalEndId", Value = globalEndId.Value });
        }

        parameters.Add(new() { ParameterName = "@IncludeHistory", Value = includeHistory });
        parameters.Add(new() { ParameterName = "@IncludeDeleted", Value = includeDeleted });
        return new("dbo.GetResourcesByTypeAndSurrogateIdRange", [.. parameters], null, Result, CommandType.StoredProcedure);
    }

    private static long Parse(string value) => long.Parse(value, CultureInfo.InvariantCulture);
}
