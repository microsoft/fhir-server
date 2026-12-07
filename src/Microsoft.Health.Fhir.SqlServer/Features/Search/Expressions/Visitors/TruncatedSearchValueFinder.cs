// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors
{
    /// <summary>
    /// Finds identifier system, quantity code, and reference base URI search values that are at least as long as the part
    /// the SQL data store compares. Such values can also match resources whose stored value shares that prefix.
    /// Returns the codes of the affected search parameters, or <c>null</c> if there are none.
    /// </summary>
    internal sealed class TruncatedSearchValueFinder : DefaultExpressionVisitor<SearchParameterInfo, IReadOnlyCollection<string>>
    {
        internal static readonly TruncatedSearchValueFinder Instance = new TruncatedSearchValueFinder();

        private TruncatedSearchValueFinder()
            : base(Merge)
        {
        }

        /// <summary>
        /// Gets the number of characters of an identifier system that a search can rely on. Schema versions before
        /// <see cref="Schema.SchemaVersionConstants.FullLengthSystemIdLookup"/> store systems through an nvarchar(255)
        /// parameter, and rows they wrote remain after an upgrade, so a search value of this length can match a longer system.
        /// </summary>
        internal static int SystemComparedLength { get; } = 255;

        /// <summary>
        /// Gets the number of characters of a quantity code that dbo.GetQuantityCodeId stores (its nvarchar(255) parameter).
        /// </summary>
        internal static int QuantityCodeComparedLength { get; } = 255;

        /// <summary>
        /// Gets the number of bytes of a reference base URI that the reference search index stores and compares.
        /// </summary>
        internal static int BaseUriComparedBytes { get; } = (int)VLatest.ReferenceSearchParam.BaseUri.Metadata.MaxLength;

        public override IReadOnlyCollection<string> VisitSearchParameter(SearchParameterExpression expression, SearchParameterInfo context)
        {
            return expression.Expression.AcceptVisitor(this, expression.Parameter);
        }

        public override IReadOnlyCollection<string> VisitString(StringExpression expression, SearchParameterInfo context)
        {
            int? comparedLength = expression.FieldName switch
            {
                FieldName.TokenSystem or FieldName.QuantitySystem => SystemComparedLength,
                FieldName.QuantityCode => QuantityCodeComparedLength,

                // BaseUri is varchar(128) in a single-byte collation, where each UTF-16 code unit becomes at most one byte.
                // Comparing UTF-16 length is therefore conservative: it never misses a value that reaches 128 bytes.
                FieldName.ReferenceBaseUri => BaseUriComparedBytes,
                _ => null,
            };

            if (comparedLength != null && expression.Value?.Length >= comparedLength)
            {
                return new[] { context?.Code ?? expression.FieldName.ToString() };
            }

            return null;
        }

        private static IReadOnlyCollection<string> Merge(IReadOnlyCollection<string> accumulated, IReadOnlyCollection<string> current)
        {
            if (accumulated == null)
            {
                return current;
            }

            if (current == null)
            {
                return accumulated;
            }

            return accumulated.Union(current).ToList();
        }
    }
}
