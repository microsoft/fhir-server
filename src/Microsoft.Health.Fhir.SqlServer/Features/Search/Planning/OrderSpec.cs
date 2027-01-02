// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal abstract record OrderSpec(SortOrder Direction)
{
    internal sealed record Surrogate(SortOrder Direction) : OrderSpec(Direction);

    internal sealed record TypeThenSurrogate(SortOrder Direction) : OrderSpec(Direction);

    internal sealed record SearchValue(SearchParameterInfo Parameter, SortOrder Direction) : OrderSpec(Direction);
}
