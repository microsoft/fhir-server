// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal readonly record struct ResourceTypeSet
{
    internal ResourceTypeSet(IEnumerable<short> types)
    {
        Ids = [.. types.Distinct().Order()];
        IsRestricted = true;
    }

    internal static ResourceTypeSet All => default;

    internal bool IsRestricted { get; }

    internal EquatableArray<short> Ids { get; }
}
