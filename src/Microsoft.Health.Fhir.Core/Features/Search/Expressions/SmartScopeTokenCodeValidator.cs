// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Search.Expressions
{
    /// <summary>
    /// Rejects SMART scope constraints whose token code values contain characters outside the Windows-1252 (Latin1)
    /// character set. Token codes are indexed in that character set, so other characters are stored as '?' or a
    /// best-fit substitute and different codes compare equal. A scope constraint such as <c>code=日本</c> would then
    /// also grant access to resources with code <c>中国</c>. Ordinary search predicates are not validated here.
    /// </summary>
    internal sealed class SmartScopeTokenCodeValidator : DefaultExpressionVisitor<SearchParameterInfo, string>
    {
        private static readonly SmartScopeTokenCodeValidator Instance = new SmartScopeTokenCodeValidator();

        private SmartScopeTokenCodeValidator()
            : base((first, second) => first ?? second)
        {
        }

        /// <summary>
        /// Throws a <see cref="BadRequestException"/> when <paramref name="scopeExpression"/>, parsed from a SMART
        /// scope search parameter, compares a token code with a value outside the Windows-1252 character set.
        /// </summary>
        /// <param name="scopeExpression">The parsed scope search parameter.</param>
        /// <param name="parameterName">The scope search parameter name, reported when no search parameter encloses the value.</param>
        public static void EnsureTokenCodesAreSupported(Expression scopeExpression, string parameterName)
        {
            EnsureArg.IsNotNull(scopeExpression, nameof(scopeExpression));

            string offendingParameter = scopeExpression.AcceptVisitor(Instance, null);
            if (offendingParameter != null)
            {
                throw new BadRequestException(string.Format(
                    CultureInfo.InvariantCulture,
                    Core.Resources.SmartScopeTokenCodeCharactersNotSupported,
                    offendingParameter.Length == 0 ? parameterName : offendingParameter));
            }
        }

        public override string VisitSearchParameter(SearchParameterExpression expression, SearchParameterInfo context)
        {
            return expression.Expression.AcceptVisitor(this, expression.Parameter);
        }

        public override string VisitString(StringExpression expression, SearchParameterInfo context)
        {
            if (expression.FieldName == FieldName.TokenCode && !IsWindows1252(expression.Value))
            {
                return context?.Code ?? string.Empty;
            }

            return null;
        }

        internal static bool IsWindows1252(string value)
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
    }
}
