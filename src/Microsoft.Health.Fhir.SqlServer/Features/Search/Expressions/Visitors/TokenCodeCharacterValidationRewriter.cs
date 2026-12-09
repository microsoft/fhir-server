// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors
{
    /// <summary>
    /// Rejects SMART scope token code predicates containing characters that cannot be represented in the
    /// Latin1_General (Windows-1252) varchar columns that store token codes. SQL Server converts such
    /// characters to '?' or a best-fit substitute, so different codes would compare equal and the scope
    /// restriction would grant access to resources it should not.
    /// Only predicates inside expressions flagged with <see cref="Expression.IsSmartV2UnionExpressionForScopesSearchParameters"/>
    /// are validated; other search predicates are left unchanged.
    /// </summary>
    internal class TokenCodeCharacterValidationRewriter : SqlExpressionRewriterWithInitialContext<TokenCodeCharacterValidationRewriter.Context>
    {
        public static readonly TokenCodeCharacterValidationRewriter Instance = new();

        public override Expression VisitUnion(UnionExpression expression, Context context)
        {
            return base.VisitUnion(expression, EnterSmartScopeIfFlagged(expression, context));
        }

        public override Expression VisitMultiary(MultiaryExpression expression, Context context)
        {
            return base.VisitMultiary(expression, EnterSmartScopeIfFlagged(expression, context));
        }

        public override Expression VisitSearchParameter(SearchParameterExpression expression, Context context)
        {
            return base.VisitSearchParameter(expression, context with { Parameter = expression });
        }

        public override Expression VisitString(StringExpression expression, Context context)
        {
            if (context.InSmartScope && expression.FieldName == FieldName.TokenCode && !IsRepresentableInTokenCodeColumn(expression.Value))
            {
                throw new BadRequestException(string.Format(CultureInfo.InvariantCulture, Resources.UnsupportedTokenCodeCharacters, context.Parameter?.Parameter?.Code));
            }

            return expression;
        }

        private static Context EnterSmartScopeIfFlagged(Expression expression, Context context)
        {
            return expression.IsSmartV2UnionExpressionForScopesSearchParameters ? context with { InSmartScope = true } : context;
        }

        internal static bool IsRepresentableInTokenCodeColumn(string value)
        {
            if (value == null)
            {
                return true;
            }

            foreach (char c in value)
            {
                if (!IsWindows1252Character(c))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsWindows1252Character(char c)
        {
            if (c < '\u0080' || (c >= '\u00A0' && c <= '\u00FF'))
            {
                return true;
            }

            // Characters Windows-1252 maps into the 0x80-0x9F range.
            switch (c)
            {
                case '\u20AC': // €
                case '\u201A': // ‚
                case '\u0192': // ƒ
                case '\u201E': // „
                case '\u2026': // …
                case '\u2020': // †
                case '\u2021': // ‡
                case '\u02C6': // ˆ
                case '\u2030': // ‰
                case '\u0160': // Š
                case '\u2039': // ‹
                case '\u0152': // Œ
                case '\u017D': // Ž
                case '\u2018': // ‘
                case '\u2019': // ’
                case '\u201C': // “
                case '\u201D': // ”
                case '\u2022': // •
                case '\u2013': // –
                case '\u2014': // —
                case '\u02DC': // ˜
                case '\u2122': // ™
                case '\u0161': // š
                case '\u203A': // ›
                case '\u0153': // œ
                case '\u017E': // ž
                case '\u0178': // Ÿ
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Visitor context tracking the enclosing search parameter and whether the visitor is inside a SMART scope expression.
        /// </summary>
        /// <param name="Parameter">The enclosing search parameter expression.</param>
        /// <param name="InSmartScope">Whether the current expression is part of a SMART scope restriction.</param>
        internal record struct Context(SearchParameterExpression Parameter, bool InSmartScope);
    }
}
