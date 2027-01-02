// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Data;
using System.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer.Features.Schema.Model;
using SortOrder = Microsoft.Health.Fhir.Core.Features.Search.SortOrder;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;

/// <summary>
/// Runs the first page of a search over one resource type by one token parameter through <c>dbo.GetResourcesByTokens</c>.
/// </summary>
internal static class TokenLookup
{
    internal static SearchStatement TryCreate(SqlSearchPlan plan, ISqlServerFhirModel model)
    {
        // The procedure returns current resources of one type in ascending surrogate order, and takes no cursor or range.
        if (plan.Projection == Projection.Count ||
            plan.Includes.Mode != IncludeMode.None ||
            plan.Page.Cursor != null ||
            plan.Page.Order is OrderSpec.SearchValue ||
            plan.Page.Order.Direction != SortOrder.Ascending ||
            plan.Scope.Types.Ids.Count != 1 ||
            plan.Scope.SurrogateIds != default ||
            plan.Scope.Versions != VersionFilter.From(ResourceVersionType.Latest) ||
            plan.Filter is not MatchFilter.TableExists { Probe: var probe } ||
            probe.Generator.Table.TableName != VLatest.TokenSearchParam.TableName ||
            probe.Arms is not [{ Negated: false, Expression: SearchParameterExpression parameter }])
        {
            return null;
        }

        var tokens = new List<Token>();
        if (!TryReadTokens(parameter.Expression, model, tokens))
        {
            return null;
        }

        using var command = new SqlCommand();
        command.Parameters.AddWithValue("@ResourceTypeId", plan.Scope.Types.Ids[0]);
        command.Parameters.AddWithValue("@SearchParamId", probe.SearchParamId);
        new TokenListTableValuedParameterDefinition("@Tokens").AddParameter(command.Parameters, new TokenListRowGenerator().GenerateRows(tokens));
        command.Parameters.AddWithValue("@Top", (int)plan.Page.Fetch);
        var parameters = command.Parameters.Cast<SqlParameter>().ToArray();
        command.Parameters.Clear();
        return new("dbo.GetResourcesByTokens", [.. parameters], null, new(plan.Projection, false, false), CommandType.StoredProcedure);
    }

    private static bool TryReadTokens(Expression expression, ISqlServerFhirModel model, List<Token> tokens)
    {
        switch (expression)
        {
            case MultiaryExpression { MultiaryOperation: MultiaryOperator.Or } alternatives:
                return alternatives.Expressions.All(x => x is not MultiaryExpression { MultiaryOperation: MultiaryOperator.Or } && TryReadTokens(x, model, tokens));
            case MultiaryExpression { MultiaryOperation: MultiaryOperator.And, Expressions: [StringExpression first, StringExpression second] }:
                var system = first.FieldName == FieldName.TokenSystem ? first : second;
                var code = ReferenceEquals(system, first) ? second : first;
                if (!IsEquality(system, FieldName.TokenSystem) || !IsEquality(code, FieldName.TokenCode))
                {
                    return false;
                }

                tokens.Add(new(code.Value, model.TryGetSystemId(system.Value, out var id) ? id : null, system.Value));
                return true;
            case StringExpression text when IsEquality(text, FieldName.TokenCode):
                tokens.Add(new(text.Value, null, null));
                return true;
            default:
                return false;
        }
    }

    // The procedure compares with the column collation only, so it cannot enforce a binary match.
    private static bool IsEquality(StringExpression expression, FieldName field) =>
        expression.FieldName == field && expression.StringOperator == StringOperator.Equals && !expression.RequiresBinaryMatch;

    internal sealed class Token
    {
        internal Token(string code, int? systemId, string systemValue)
        {
            Code = code;
            SystemId = systemId;
            SystemValue = systemId.HasValue ? null : systemValue;
        }

        internal string Code { get; }

        internal int? SystemId { get; }

        internal string SystemValue { get; }
    }

    internal sealed class TokenListRowGenerator : ITableValuedParameterRowGenerator<IList<Token>, TokenListRow>
    {
        private readonly int _codeMaxLength = (int)VLatest.TokenSearchParam.Code.Metadata.MaxLength;

        /// <inheritdoc/>
        public IEnumerable<TokenListRow> GenerateRows(IList<Token> tokens)
        {
            foreach (var token in tokens)
            {
                bool overflows = token.Code.Length > _codeMaxLength;
                yield return new TokenListRow(
                    overflows ? token.Code[.._codeMaxLength] : token.Code,
                    overflows ? token.Code[_codeMaxLength..] : null,
                    token.SystemId,
                    token.SystemValue);
            }
        }
    }
}
