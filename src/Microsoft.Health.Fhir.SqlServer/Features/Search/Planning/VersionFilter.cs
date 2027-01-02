// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Health.Fhir.Core.Features.Search;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal readonly record struct VersionFilter(bool? IsHistory, bool? IsDeleted, bool ExcludeInvisible)
{
    internal static VersionFilter From(ResourceVersionType types)
    {
        const ResourceVersionType all = ResourceVersionType.Latest | ResourceVersionType.History | ResourceVersionType.SoftDeleted;
        if (types == 0 || (types & ~all) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(types));
        }

        bool latest = types.HasFlag(ResourceVersionType.Latest);
        bool history = types.HasFlag(ResourceVersionType.History);
        bool deleted = types.HasFlag(ResourceVersionType.SoftDeleted);
        return new(latest == history ? null : history, latest == deleted ? null : deleted, history || deleted);
    }
}
