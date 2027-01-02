// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

internal sealed record SearchRow(
    short ResourceTypeId,
    string ResourceId,
    int Version,
    bool IsDeleted,
    long ResourceSurrogateId,
    string RequestMethod,
    bool IsMatch,
    bool IsPartial,
    bool IsRawResourceMetaSet,
    string SearchParamHash,
    byte[] RawResource,
    string SortValue,
    bool IsHistory)
{
    internal bool IsInvisible => RawResource is [0xF];
}
