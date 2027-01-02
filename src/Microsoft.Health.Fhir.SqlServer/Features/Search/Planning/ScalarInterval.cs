// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Numerics;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal readonly record struct ScalarInterval<T>
    where T : struct, IBinaryInteger<T>, IMinMaxValue<T>
{
    internal ScalarInterval(Bound<T>? lower, Bound<T>? upper)
    {
        if ((lower is { Inclusive: false } min && min.Value == T.MaxValue) ||
            (upper is { Inclusive: false } max && max.Value == T.MinValue))
        {
            Lower = T.MaxValue;
            Upper = T.MinValue;
            return;
        }

        Lower = lower is { } left ? left.Value + (left.Inclusive ? T.Zero : T.One) : T.MinValue;
        Upper = upper is { } right ? right.Value - (right.Inclusive ? T.Zero : T.One) : T.MaxValue;
    }

    internal T Lower { get; }

    internal T Upper { get; }

    internal bool IsEmpty => Lower > Upper;

    internal bool Contains(T value) => Lower <= value && value <= Upper;

    internal ScalarInterval<T> Intersect(ScalarInterval<T> other) =>
        new(new(T.Max(Lower, other.Lower), true), new(T.Min(Upper, other.Upper), true));
}
