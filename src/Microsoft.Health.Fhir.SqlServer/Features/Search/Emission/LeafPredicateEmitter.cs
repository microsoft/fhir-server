// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Text;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

/// <summary>Writes leaf predicates through the shared query generators, which append to the statement in <paramref name="context"/>.</summary>
internal sealed class LeafPredicateEmitter(StringBuilder sql, SearchParameterQueryGeneratorContext context)
{
    internal void Probe(TableProbe probe, ReadOnlySpan<ScalarPredicate> arms)
    {
        sql.Append($"SearchParamId = {context.Parameters.AddParameter(VLatest.SearchParam.SearchParamId, probe.SearchParamId, true)}");
        if (arms.IsEmpty)
        {
            return;
        }

        sql.Append(" AND (");
        for (int i = 0; i < arms.Length; i++)
        {
            sql.Append(i == 0 ? string.Empty : " OR ");
            Scalar(arms[i].Negated, ((SearchParameterExpression)arms[i].Expression).Expression, probe.Generator);
        }

        sql.Append(')');
    }

    internal void Scalar(ScalarPredicate predicate, SearchParameterQueryGenerator generator, string tableAlias = null) =>
        Scalar(predicate.Negated, predicate.Expression, generator, tableAlias);

    internal void Emit(Expression expression, SearchParameterQueryGenerator generator, string tableAlias = null)
    {
        sql.Append('(');
        int start = sql.Length;
        var target = tableAlias == null ? context :
            new SearchParameterQueryGeneratorContext(context.StringBuilder, context.Parameters, context.Model, context.SchemaInformation, context.IsAsyncOperation, tableAlias);
        expression.AcceptVisitor(generator, target);
        if (sql.Length == start)
        {
            throw new NotSupportedException(expression.GetType().Name);
        }

        sql.Append(')');
    }

    private void Scalar(bool negated, Expression expression, SearchParameterQueryGenerator generator, string tableAlias = null)
    {
        sql.Append(negated ? "NOT " : string.Empty);
        Emit(expression, generator, tableAlias);
    }
}
