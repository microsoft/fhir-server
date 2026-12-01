// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Schema.Model;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators
{
    internal abstract class SearchParameterQueryGenerator : DefaultExpressionVisitor<SearchParameterQueryGeneratorContext, SearchParameterQueryGeneratorContext>
    {
        private const string DefaultCaseInsensitiveCollation = "Latin1_General_100_CI_AI_SC";
        private const string DefaultCaseSensitiveCollation = "Latin1_General_100_CS_AS";

        private static readonly Regex LikeEscapingRegex = new Regex("[%!\\[\\]_]", RegexOptions.Compiled);

        public override SearchParameterQueryGeneratorContext VisitSearchParameter(SearchParameterExpression expression, SearchParameterQueryGeneratorContext context)
        {
            SearchParameterQueryGenerator delegatedGenerator = GetSearchParameterQueryGeneratorIfResourceColumnSearchParameter(expression);
            if (delegatedGenerator != null)
            {
                // This is a search parameter over a column that exists on the Resource table or both the Resource table and search parameter tables.
                // Delegate to the visitor specific to it.
                return expression.Expression.AcceptVisitor(delegatedGenerator, context);
            }

            short searchParamId = context.Model.GetSearchParamId(expression.Parameter.Url);
            SmallIntColumn searchParamIdColumn = VLatest.SearchParam.SearchParamId;

            context.StringBuilder
                .Append(searchParamIdColumn, context.TableAlias)
                .Append(" = ")
                .Append(context.Parameters.AddParameter(searchParamIdColumn, searchParamId, true)).AppendLine()
                .Append("AND ");

            return expression.Expression.AcceptVisitor(this, context);
        }

        public override SearchParameterQueryGeneratorContext VisitSortParameter(SortExpression expression, SearchParameterQueryGeneratorContext context)
        {
            short searchParamId = context.Model.GetSearchParamId(expression.Parameter.Url);
            var searchParamIdColumn = VLatest.SearchParam.SearchParamId;

            context.StringBuilder
                .Append(searchParamIdColumn, context.TableAlias)
                .Append(" = ")
                .Append(context.Parameters.AddParameter(searchParamIdColumn, searchParamId, true))
                .Append(" ");

            return context;
        }

        public override SearchParameterQueryGeneratorContext VisitMissingSearchParameter(MissingSearchParameterExpression expression, SearchParameterQueryGeneratorContext context)
        {
            SearchParameterQueryGenerator delegatedGenerator = GetSearchParameterQueryGeneratorIfResourceColumnSearchParameter(expression);
            if (delegatedGenerator != null)
            {
                // This is a search parameter over a column that exists on the Resource table or both the Resource table and search parameter tables.
                // Delegate to the visitor specific to it.
                return expression.AcceptVisitor(delegatedGenerator, context);
            }

            Debug.Assert(!expression.IsMissing, "IsMissing=true expressions should have been rewritten");

            short searchParamId = context.Model.GetSearchParamId(expression.Parameter.Url);
            SmallIntColumn searchParamIdColumn = VLatest.SearchParam.SearchParamId;

            context.StringBuilder
                .Append(searchParamIdColumn, context.TableAlias)
                .Append(" = ")
                .Append(context.Parameters.AddParameter(searchParamIdColumn, searchParamId, true))
                .Append(" ");

            return context;
        }

        public override SearchParameterQueryGeneratorContext VisitNotExpression(NotExpression expression, SearchParameterQueryGeneratorContext context)
        {
            context.StringBuilder.Append("NOT ");
            return base.VisitNotExpression(expression, context);
        }

        public override SearchParameterQueryGeneratorContext VisitMultiary(MultiaryExpression expression, SearchParameterQueryGeneratorContext context)
        {
            bool isOrMultinaryOperator = expression.MultiaryOperation == MultiaryOperator.Or;

            if (isOrMultinaryOperator)
            {
                context.StringBuilder.Append('(');
            }

            context.StringBuilder.AppendDelimited(
                sb => sb.AppendLine().Append(expression.MultiaryOperation == MultiaryOperator.And ? "AND " : "OR "),
                expression.Expressions,
                (sb, childExpr) =>
                {
                    if (isOrMultinaryOperator)
                    {
                        context.StringBuilder.Append('(');
                    }

                    childExpr.AcceptVisitor(this, context);

                    if (isOrMultinaryOperator)
                    {
                        context.StringBuilder.Append(')');
                    }
                });

            if (isOrMultinaryOperator)
            {
                context.StringBuilder.Append(')');
            }

            context.StringBuilder.Append(" "); // Replaced CR by space keeping code "protection".

            return context;
        }

        public override SearchParameterQueryGeneratorContext VisitNotReferenced(NotReferencedExpression expression, SearchParameterQueryGeneratorContext context)
        {
            context.StringBuilder.AppendLine($"{VLatest.Resource.IsHistory} = 0");
            context.StringBuilder.AppendLine($"AND {VLatest.Resource.IsDeleted} = 0");
            context.StringBuilder.AppendLine("AND NOT EXISTS ").AppendLine("(");
            using (context.StringBuilder.Indent())
            {
                context.StringBuilder.AppendLine($"SELECT *");
                context.StringBuilder.Append($"FROM (SELECT SourceResourceTypeId = {VLatest.ReferenceSearchParam.ResourceTypeId}, {VLatest.ReferenceSearchParam.SearchParamId}, {VLatest.ReferenceSearchParam.ReferenceResourceId}, {VLatest.ReferenceSearchParam.ReferenceResourceTypeId} FROM ").Append(VLatest.ReferenceSearchParam).AppendLine(") R");

                using (var nestedDelimited = context.StringBuilder.BeginDelimitedWhereClause())
                {
                    nestedDelimited.BeginDelimitedElement();
                    context.StringBuilder.Append($"{VLatest.ReferenceSearchParam.ReferenceResourceId} = {VLatest.Resource.ResourceId}");

                    nestedDelimited.BeginDelimitedElement();
                    context.StringBuilder.Append($"{VLatest.ReferenceSearchParam.ReferenceResourceTypeId} = {VLatest.Resource.ResourceTypeId}");

                    if (expression.SourceResourceType != null)
                    {
                        var resourceTypeId = context.Model.GetResourceTypeId(expression.SourceResourceType);

                        nestedDelimited.BeginDelimitedElement();
                        context.StringBuilder.Append($"SourceResourceTypeId = {resourceTypeId}");

                        if (expression.ReferenceSearchParameter != null)
                        {
                            var searchParamId = context.Model.GetSearchParamId(expression.ReferenceSearchParameter.Url);

                            nestedDelimited.BeginDelimitedElement();
                            context.StringBuilder.Append($"{VLatest.ReferenceSearchParam.SearchParamId} = {searchParamId}");
                        }
                    }
                }
            }

            context.StringBuilder.AppendLine(")");

            return base.VisitNotReferenced(expression, context);
        }

        public override SearchParameterQueryGeneratorContext VisitNotReferencing(NotReferencingExpression expression, SearchParameterQueryGeneratorContext context)
        {
            short sourceResourceTypeId = context.Model.GetResourceTypeId(expression.SourceResourceType);
            short referenceSearchParamId = context.Model.GetSearchParamId(expression.ReferenceSearchParameter.Url);

            context.StringBuilder.AppendLine($"{VLatest.Resource.ResourceTypeId} = {sourceResourceTypeId}");

            // Reference index rows are removed when a version becomes history or is deleted, so absence of a
            // reference only proves "unassigned" for the current, non-deleted version.
            context.StringBuilder.AppendLine($"AND {VLatest.Resource.IsHistory} = 0");
            context.StringBuilder.AppendLine($"AND {VLatest.Resource.IsDeleted} = 0");
            context.StringBuilder.AppendLine("AND NOT EXISTS ").AppendLine("(");
            using (context.StringBuilder.Indent())
            {
                context.StringBuilder.AppendLine("SELECT *");
                context.StringBuilder.Append($"FROM (SELECT RefResourceTypeId = {VLatest.ReferenceSearchParam.ResourceTypeId}, RefResourceSurrogateId = {VLatest.ReferenceSearchParam.ResourceSurrogateId}, {VLatest.ReferenceSearchParam.SearchParamId} FROM ").Append(VLatest.ReferenceSearchParam).AppendLine(") R");

                using (var nestedDelimited = context.StringBuilder.BeginDelimitedWhereClause())
                {
                    nestedDelimited.BeginDelimitedElement();
                    context.StringBuilder.Append($"RefResourceTypeId = {VLatest.Resource.ResourceTypeId}");

                    nestedDelimited.BeginDelimitedElement();
                    context.StringBuilder.Append($"RefResourceSurrogateId = {VLatest.Resource.ResourceSurrogateId}");

                    nestedDelimited.BeginDelimitedElement();
                    context.StringBuilder.Append($"{VLatest.ReferenceSearchParam.SearchParamId} = {referenceSearchParamId}");
                }
            }

            context.StringBuilder.AppendLine(")");

            return context;
        }

        protected static SearchParameterQueryGenerator GetSearchParameterQueryGeneratorIfResourceColumnSearchParameter(SearchParameterExpressionBase searchParameter)
        {
            switch (searchParameter.Parameter.Code)
            {
                case SearchParameterNames.Id:
                    return ResourceIdParameterQueryGenerator.Instance;
                case SearchParameterNames.ResourceType:
                    return ResourceTypeIdParameterQueryGenerator.Instance;
                case SqlSearchParameters.ResourceSurrogateIdParameterName:
                    return ResourceSurrogateIdParameterQueryGenerator.Instance;
                case SqlSearchParameters.PrimaryKeyParameterName:
                    return PrimaryKeyRangeParameterQueryGenerator.Instance;
                case SqlSearchParameters.ResourceKeyParameterName:
                    return ResourceKeyParameterQueryGenerator.Instance;
#if DEBUG
                case SearchParameterNames.LastUpdated:
                    throw new InvalidOperationException($"Expression with {SearchParameterNames.LastUpdated} parameter should have been rewritten to use {SqlSearchParameters.ResourceSurrogateIdParameterName}.");
#endif
                default:
                    return null;
            }
        }

        private static bool TryEscapeValueForLike(ref string value)
        {
            var escapedValue = LikeEscapingRegex.Replace(value, "!$0");
            if (escapedValue != value)
            {
                value = escapedValue;
                return true;
            }

            return false;
        }

        protected static SearchParameterQueryGeneratorContext VisitSimpleBinary(BinaryOperator binaryOperator, SearchParameterQueryGeneratorContext context, Column column, int? componentIndex, object value, bool includeInParameterHash = true)
        {
            AppendColumnName(context, column, componentIndex);

            switch (binaryOperator)
            {
                case BinaryOperator.Equal:
                    context.StringBuilder.Append(" = ");
                    break;
                case BinaryOperator.GreaterThan:
                    context.StringBuilder.Append(" > ");
                    break;
                case BinaryOperator.GreaterThanOrEqual:
                    context.StringBuilder.Append(" >= ");
                    break;
                case BinaryOperator.LessThan:
                    context.StringBuilder.Append(" < ");
                    break;
                case BinaryOperator.LessThanOrEqual:
                    context.StringBuilder.Append(" <= ");
                    break;
                case BinaryOperator.NotEqual:
                    context.StringBuilder.Append(" <> ");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(binaryOperator.ToString());
            }

            context.StringBuilder.Append(context.Parameters.AddParameter(column, value, includeInParameterHash));

            return context;
        }

        protected static SearchParameterQueryGeneratorContext VisitSimpleString(StringExpression expression, SearchParameterQueryGeneratorContext context, StringColumn column, string value)
        {
            if (expression.StringOperator != StringOperator.LeftSideStartsWith)
            {
                AppendColumnName(context, column, expression);
            }

            bool needsEscaping = false;
            switch (expression.StringOperator)
            {
                case StringOperator.Contains:
                    needsEscaping = TryEscapeValueForLike(ref value);
                    context.StringBuilder.Append(" LIKE ").Append(context.Parameters.AddParameter(column, $"%{value}%", true));
                    break;
                case StringOperator.EndsWith:
                    needsEscaping = TryEscapeValueForLike(ref value);
                    context.StringBuilder.Append(" LIKE ").Append(context.Parameters.AddParameter(column, $"%{value}", true));
                    break;
                case StringOperator.Equals:
                    context.StringBuilder.Append(" = ").Append(context.Parameters.AddParameter(column, value, true));
                    break;
                case StringOperator.NotContains:
                    context.StringBuilder.Append(" NOT ");
                    goto case StringOperator.Contains;
                case StringOperator.NotEndsWith:
                    context.StringBuilder.Append(" NOT ");
                    goto case StringOperator.EndsWith;
                case StringOperator.NotStartsWith:
                    context.StringBuilder.Append(" NOT ");
                    goto case StringOperator.StartsWith;
                case StringOperator.StartsWith:
                    needsEscaping = TryEscapeValueForLike(ref value);
                    context.StringBuilder.Append(" LIKE ").Append(context.Parameters.AddParameter(column, $"{value}%", true));
                    break;
                case StringOperator.LeftSideStartsWith:
                    needsEscaping = TryEscapeValueForLike(ref value);
                    context.StringBuilder.Append(context.Parameters.AddParameter(column, $"{value}", true)).Append(" LIKE ");
                    AppendColumnName(context, column, expression);
                    context.StringBuilder.Append("+'%'");
                    break;

                default:
                    throw new ArgumentOutOfRangeException(expression.StringOperator.ToString());
            }

            if (needsEscaping)
            {
                context.StringBuilder.Append(" ESCAPE '!'");
            }

            if (column.IsAcentSensitive == null || column.IsCaseSensitive == null ||
                column.IsAcentSensitive == expression.IgnoreCase ||
                column.IsCaseSensitive == expression.IgnoreCase)
            {
                if (!expression.IgnoreCase && expression.StringOperator == StringOperator.Equals && column.IsAcentSensitive != null && column.IsCaseSensitive != null)
                {
                    // We are doing a case/accent sensitive query over a column that is case/accent insensitive.
                    // We can improve efficiency of the query by including an accent/case insensitive predicate
                    // in addition to the sensitive one. This allows the optimizer choose an index seek.

                    context.StringBuilder.Append(" AND ");
                    AppendColumnName(context, column, expression);
                    context.StringBuilder.Append(" = ").Append(context.Parameters.AddParameter(column, value, true));
                }

                context.StringBuilder.Append(" COLLATE ").Append(expression.IgnoreCase ? DefaultCaseInsensitiveCollation : DefaultCaseSensitiveCollation);
            }

            return context;
        }

        protected static SearchParameterQueryGeneratorContext VisitSimpleIn<T>(SearchParameterQueryGeneratorContext context, Column column, IReadOnlyList<T> values)
        {
            context.StringBuilder.Append(column, context.TableAlias);
            context.StringBuilder.Append(" IN (");

            for (int index = 0; index < values.Count; index++)
            {
                T item = values[index];

                context.StringBuilder.Append(context.Parameters.AddParameter(column, item, true));

                if (index < values.Count - 1)
                {
                    context.StringBuilder.Append(",");
                }
            }

            context.StringBuilder.Append(") "); // Replaced CR by space keeping code "protection".

            return context;
        }

        /// <summary>
        /// Appends <c>column IN (values)</c> with the values in a single JSON parameter, so a long list stays within the parameter limit.
        /// </summary>
        /// <typeparam name="T">The value type. Each value is compared as its string form.</typeparam>
        /// <param name="context">The query generator context.</param>
        /// <param name="column">The column.</param>
        /// <param name="values">The values.</param>
        /// <returns>The context.</returns>
        protected static SearchParameterQueryGeneratorContext VisitJsonStringIn<T>(SearchParameterQueryGeneratorContext context, StringColumn column, IReadOnlyList<T> values)
        {
            var strings = new List<string>(values.Count);
            foreach (T value in values)
            {
                strings.Add(value.ToString());
            }

            context.StringBuilder.Append(column, context.TableAlias)
                .Append(" IN (SELECT value FROM OPENJSON(")
                .Append(context.Parameters.AddParameter(System.Text.Json.JsonSerializer.Serialize(strings), includeInHash: false))
                .Append(") WITH (value varchar(")
                .Append(column.Metadata.MaxLength)
                .Append(") '$')) ");

            return context;
        }

        protected static SearchParameterQueryGeneratorContext VisitMissingFieldImpl(MissingFieldExpression expression, SearchParameterQueryGeneratorContext context, FieldName expectedFieldName, Column column)
        {
            if (expression.FieldName != expectedFieldName)
            {
                throw new InvalidOperationException($"Unexpected missing field {expression.FieldName}");
            }

            AppendColumnName(context, column, expression).Append(" IS NULL");
            return context;
        }

        protected static IndentedStringBuilder AppendColumnName(SearchParameterQueryGeneratorContext context, Column column, IFieldExpression expression)
        {
            return AppendColumnName(context, column, expression.ComponentIndex);
        }

        protected static IndentedStringBuilder AppendColumnName(SearchParameterQueryGeneratorContext context, Column column, int? componentIndex)
        {
            return context.StringBuilder.Append(column, context.TableAlias).Append(componentIndex + 1);
        }
    }
}
