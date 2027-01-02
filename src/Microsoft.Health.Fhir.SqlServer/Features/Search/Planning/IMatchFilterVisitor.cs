// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal interface IMatchFilterVisitor<out T>
{
    T Visit(MatchFilter.All filter);

    T Visit(MatchFilter.Empty filter);

    T Visit(MatchFilter.And filter);

    T Visit(MatchFilter.Or filter);

    T Visit(MatchFilter.TableExists filter);

    T Visit(MatchFilter.TableNotExists filter);

    T Visit(MatchFilter.ResourcePredicate filter);

    T Visit(MatchFilter.Chain filter);

    T Visit(MatchFilter.NotReferenced filter);

    T Visit(MatchFilter.NotReferencing filter);

    T Visit(MatchFilter.Compartment filter);
}
