// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// The result of <see cref="ShardSearchRouting.Analyze"/>.
    /// </summary>
    internal sealed class ShardSearchAnalysis
    {
        public ShardSearchAnalysis(
            IReadOnlySet<string> types,
            IReadOnlyList<Expression> typeConjuncts,
            IReadOnlyList<Expression> otherConjuncts,
            IReadOnlyList<IReadOnlyList<ShardRouteAtom>> routableConjuncts,
            bool hasIncludes)
        {
            Types = types;
            TypeConjuncts = typeConjuncts;
            OtherConjuncts = otherConjuncts;
            RoutableConjuncts = routableConjuncts;
            HasIncludes = hasIncludes;
        }

        /// <summary>
        /// Gets the resource types the search can return, or <c>null</c> when it doesn't restrict them.
        /// </summary>
        public IReadOnlySet<string> Types { get; }

        /// <summary>
        /// Gets the <c>_type</c> conditions.
        /// </summary>
        public IReadOnlyList<Expression> TypeConjuncts { get; }

        /// <summary>
        /// Gets the other top-level conditions.
        /// </summary>
        public IReadOnlyList<Expression> OtherConjuncts { get; }

        /// <summary>
        /// Gets the routable conditions. Each names the union of the shards of its atoms.
        /// </summary>
        public IReadOnlyList<IReadOnlyList<ShardRouteAtom>> RoutableConjuncts { get; }

        /// <summary>
        /// Gets a value indicating whether the search has <c>_include</c> or <c>_revinclude</c> parameters.
        /// </summary>
        public bool HasIncludes { get; }
    }
}
