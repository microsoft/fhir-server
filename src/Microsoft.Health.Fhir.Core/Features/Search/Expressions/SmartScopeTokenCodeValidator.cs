// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Linq;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Core.Features.Search.Expressions
{
    /// <summary>
    /// Rejects SMART scope constraints whose token code values contain characters outside the Windows-1252 (Latin1)
    /// character set. Token codes are indexed in that character set, so other characters are stored as '?' or a
    /// best-fit substitute and different codes compare equal. A scope constraint such as <c>code=日本</c> would then
    /// also grant access to resources with code <c>中国</c>. '?' is rejected too, because it is the substitute stored for
    /// unsupported characters, so a scope code of <c>??</c> would match a resource coded <c>日本</c>. Ordinary search
    /// predicates are not validated here.
    /// Known limitation: a resource code that was stored as a best-fit substitute (for example <c>Ａ</c> stored as
    /// <c>A</c>) still matches a scope code equal to that substitute, because the original character is not stored.
    /// Removing this requires storing token codes as Unicode, tracked by AB#216649.
    /// </summary>
    internal sealed class SmartScopeTokenCodeValidator : DefaultExpressionVisitor<SearchParameterInfo, string>
    {
        // Windows-1252: ASCII, Latin-1 Supplement (0xA0-0xFF), and the characters it maps into 0x80-0x9F, excluding '?'.
        private static readonly System.Buffers.SearchValues<char> SupportedCharacters = System.Buffers.SearchValues.Create(
            new string(Enumerable.Range(0, 0x80).Concat(Enumerable.Range(0xA0, 0x60)).Where(i => i != '?').Select(i => (char)i).ToArray()) +
            "\u20AC\u201A\u0192\u201E\u2026\u2020\u2021\u02C6\u2030\u0160\u2039\u0152\u017D\u2018\u2019\u201C\u201D\u2022\u2013\u2014\u02DC\u2122\u0161\u203A\u0153\u017E\u0178");

        private static readonly SmartScopeTokenCodeValidator Instance = new SmartScopeTokenCodeValidator();

        private SmartScopeTokenCodeValidator()
            : base((first, second) => first ?? second)
        {
        }

        /// <summary>
        /// Validates the token codes in <paramref name="scopeExpression"/>, parsed from a SMART scope search parameter,
        /// and marks token code equality comparisons as requiring an exact binary match, so linguistic equivalences
        /// such as 'ß' = 'ss' cannot widen the scope.
        /// </summary>
        /// <param name="scopeExpression">The parsed scope search parameter.</param>
        /// <param name="parameterName">The scope search parameter name, reported when no search parameter encloses the value.</param>
        /// <returns>The scope expression with token code equality comparisons marked as requiring a binary match.</returns>
        /// <exception cref="BadRequestException">A token code value is outside the Windows-1252 character set or contains '?'.</exception>
        public static Expression ValidateAndRequireBinaryMatch(Expression scopeExpression, string parameterName)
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

            return scopeExpression.AcceptVisitor(BinaryMatchRewriter.Instance, null);
        }

        public override string VisitSearchParameter(SearchParameterExpression expression, SearchParameterInfo context)
        {
            return expression.Expression.AcceptVisitor(this, expression.Parameter);
        }

        public override string VisitString(StringExpression expression, SearchParameterInfo context)
        {
            if (expression.FieldName == FieldName.TokenCode && !IsSupported(expression.Value))
            {
                return context?.Code ?? string.Empty;
            }

            return null;
        }

        internal static bool IsSupported(string value)
        {
            return value == null || !value.AsSpan().ContainsAnyExcept(SupportedCharacters);
        }

        private sealed class BinaryMatchRewriter : ExpressionRewriter<object>
        {
            public static readonly BinaryMatchRewriter Instance = new BinaryMatchRewriter();

            public override Expression VisitString(StringExpression expression, object context)
            {
                if (expression.FieldName == FieldName.TokenCode &&
                    expression.StringOperator == StringOperator.Equals &&
                    !expression.RequiresBinaryMatch)
                {
                    return new StringExpression(
                        expression.StringOperator,
                        expression.FieldName,
                        expression.ComponentIndex,
                        expression.Value,
                        expression.IgnoreCase,
                        requiresBinaryMatch: true);
                }

                return expression;
            }
        }
    }
}
