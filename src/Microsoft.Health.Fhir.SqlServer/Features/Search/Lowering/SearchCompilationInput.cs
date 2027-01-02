// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Lowering;

internal sealed record SearchCompilationInput(
    ResourceVersionType Versions,
    OrderAndPage Page,
    Projection Projection,
    IncludeMode IncludeMode,
    int IncludeLimit,
    string CompartmentResourceType,
    IncludeCursor IncludeCursor = null,
    SurrogateIdRange ReplayRange = default,
    bool EnableFhirDateContainment = true,
    bool EnableScalarTemporalEquality = true,
    bool EnableInstantDateTime = true)
{
    internal static OrderAndPage CreatePage(OrderSpec order, ContinuationToken token, SortPhase phase, int pageSize, bool lookahead)
    {
        PageCursor cursor = null;
        if (token != null && token.SortValue != SqlSearchConstants.SortSentinelValueForCt && phase == SortPhasePlanner.Remaining(order, token)[0])
        {
            cursor = new(token.ResourceSurrogateId, token.ResourceTypeId, null);
            if (phase == SortPhase.Valued && order is OrderSpec.SearchValue sort)
            {
                if (sort.Parameter.Type == SearchParamType.String)
                {
                    cursor = cursor with { TextValue = token.SortValue };
                }
                else if (DateTime.TryParseExact(token.SortValue, "o", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
                {
                    cursor = cursor with { SortValue = value };
                }
                else
                {
                    throw new BadRequestException(Resources.InvalidContinuationToken);
                }
            }
        }

        return new(order, phase, cursor, pageSize, lookahead);
    }
}
