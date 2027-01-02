// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.Fhir.Core.Features.Search.Expressions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal abstract record MatchFilter
{
    private MatchFilter()
    {
    }

    internal sealed record All : MatchFilter;

    internal sealed record Empty : MatchFilter;

    internal sealed record And(EquatableArray<MatchFilter> Operands) : MatchFilter;

    internal sealed record Or(EquatableArray<MatchFilter> Operands) : MatchFilter;

    internal sealed record TableExists(TableProbe Probe) : MatchFilter;

    internal sealed record TableNotExists(TableProbe Probe) : MatchFilter;

    internal sealed record ResourcePredicate(ScalarPredicate Predicate) : MatchFilter;

    internal sealed record Chain(ChainLink Link, MatchFilter Target) : MatchFilter;

    internal sealed record NotReferenced(NotReferencedExpression Expression) : MatchFilter;

    internal sealed record NotReferencing(NotReferencingExpression Expression) : MatchFilter;

    internal sealed record Compartment(CompartmentSearchExpression Expression) : MatchFilter;
}
