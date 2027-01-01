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
    /// Finds token or quantity system, quantity code, and reference base URI search values that are at least as long as the
    /// prefix the SQL data store indexes. Such values can match resources whose stored value shares that prefix, or miss
    /// resources whose stored value was truncated.
    /// Also finds number and quantity search values, including the range bounds implied by their precision, that need more
    /// decimal places than the SQL data store indexes. SQL Server rounds them, so they can match resources whose stored value
    /// rounds to the same number.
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
        /// Gets the number of characters of a token or quantity system that dbo.GetSystemId stores (its nvarchar(255) parameter).
        /// </summary>
        /// <remarks>
        /// This and <see cref="QuantityCodeComparedLength"/> are hard-coded, unlike <see cref="BaseUriComparedBytes"/>, because
        /// truncation happens at the stored procedure parameter, not at the nvarchar(256) table column, and the generated schema
        /// model does not expose procedure parameter widths. Update them if dbo.GetSystemId or dbo.GetQuantityCodeId changes width.
        /// </remarks>
        internal static int SystemComparedLength { get; } = 255;

        /// <summary>
        /// Gets the number of characters of a quantity code that dbo.GetQuantityCodeId stores (its nvarchar(255) parameter).
        /// </summary>
        internal static int QuantityCodeComparedLength { get; } = 255;

        /// <summary>
        /// Gets the number of bytes of a reference base URI that the reference search index stores and compares.
        /// </summary>
        internal static int BaseUriComparedBytes { get; } = (int)VLatest.ReferenceSearchParam.BaseUri.Metadata.MaxLength;

        /// <summary>
        /// Gets the number of decimal places that the number and quantity search indexes store.
        /// </summary>
        internal static int DecimalScale { get; } = VLatest.QuantitySearchParam.SingleValue.Metadata.Scale;

        /// <summary>
        /// Returns whether <paramref name="value"/> changes when SQL Server stores it with <see cref="DecimalScale"/> decimal places.
        /// </summary>
        /// <param name="value">The value to check.</param>
        /// <returns><c>true</c> if the value needs more decimal places than the index stores; otherwise <c>false</c>.</returns>
        internal static bool ExceedsDecimalScale(decimal value) => decimal.Round(value, DecimalScale) != value;

        public override IReadOnlyCollection<string> VisitSearchParameter(SearchParameterExpression expression, SearchParameterInfo context)
        {
            return expression.Expression.AcceptVisitor(this, expression.Parameter);
        }

        public override IReadOnlyCollection<string> VisitBinary(BinaryExpression expression, SearchParameterInfo context)
        {
            if (expression.FieldName is FieldName.Number or FieldName.Quantity
                && expression.Value is decimal value
                && ExceedsDecimalScale(value))
            {
                return new[] { context?.Code ?? expression.FieldName.ToString() };
            }

            return null;
        }

        public override IReadOnlyCollection<string> VisitString(StringExpression expression, SearchParameterInfo context)
        {
            int? comparedLength = expression.FieldName switch
            {
                FieldName.TokenSystem or FieldName.QuantitySystem => SystemComparedLength,
                FieldName.QuantityCode => QuantityCodeComparedLength,

                // BaseUri uses a single-byte collation, where each UTF-16 code unit becomes at most one byte. Comparing UTF-16
                // length is therefore conservative: it never misses a value that reaches BaseUriComparedBytes.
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
