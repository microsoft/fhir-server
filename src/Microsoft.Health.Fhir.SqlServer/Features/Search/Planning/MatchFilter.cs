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

    internal abstract T Accept<T>(IMatchFilterVisitor<T> visitor);

    internal sealed record All : MatchFilter
    {
        internal override T Accept<T>(IMatchFilterVisitor<T> visitor) => visitor.Visit(this);
    }

    internal sealed record Empty : MatchFilter
    {
        internal override T Accept<T>(IMatchFilterVisitor<T> visitor) => visitor.Visit(this);
    }

    internal sealed record And(EquatableArray<MatchFilter> Operands) : MatchFilter
    {
        internal override T Accept<T>(IMatchFilterVisitor<T> visitor) => visitor.Visit(this);
    }

    internal sealed record Or(EquatableArray<MatchFilter> Operands) : MatchFilter
    {
        internal override T Accept<T>(IMatchFilterVisitor<T> visitor) => visitor.Visit(this);
    }

    internal sealed record TableExists(TableProbe Probe) : MatchFilter
    {
        internal override T Accept<T>(IMatchFilterVisitor<T> visitor) => visitor.Visit(this);
    }

    internal sealed record TableNotExists(TableProbe Probe) : MatchFilter
    {
        internal override T Accept<T>(IMatchFilterVisitor<T> visitor) => visitor.Visit(this);
    }

    internal sealed record ResourcePredicate(ScalarPredicate Predicate) : MatchFilter
    {
        internal override T Accept<T>(IMatchFilterVisitor<T> visitor) => visitor.Visit(this);
    }

    internal sealed record Chain(ChainLink Link, MatchFilter Target) : MatchFilter
    {
        internal override T Accept<T>(IMatchFilterVisitor<T> visitor) => visitor.Visit(this);
    }

    internal sealed record NotReferenced(NotReferencedExpression Expression) : MatchFilter
    {
        internal override T Accept<T>(IMatchFilterVisitor<T> visitor) => visitor.Visit(this);
    }

    internal sealed record NotReferencing(NotReferencingExpression Expression) : MatchFilter
    {
        internal override T Accept<T>(IMatchFilterVisitor<T> visitor) => visitor.Visit(this);
    }

    internal sealed record Compartment(CompartmentSearchExpression Expression) : MatchFilter
    {
        internal override T Accept<T>(IMatchFilterVisitor<T> visitor) => visitor.Visit(this);
    }
}
