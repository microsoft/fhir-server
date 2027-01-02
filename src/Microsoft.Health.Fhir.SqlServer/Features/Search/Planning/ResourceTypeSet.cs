// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal readonly record struct ResourceTypeSet
{
    internal ResourceTypeSet(IEnumerable<short> types)
    {
        short[] ids = types.ToArray();
        Array.Sort(ids);
        int count = 0;
        foreach (short id in ids)
        {
            if (count == 0 || ids[count - 1] != id)
            {
                ids[count++] = id;
            }
        }

        Ids = EquatableArray.Create<short>(ids.AsSpan(0, count));
        IsRestricted = true;
    }

    internal static ResourceTypeSet All => default;

    internal bool IsRestricted { get; }

    internal EquatableArray<short> Ids { get; }
}
