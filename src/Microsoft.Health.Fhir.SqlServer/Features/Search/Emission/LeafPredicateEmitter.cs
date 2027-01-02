// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Schema;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;

internal sealed class LeafPredicateEmitter(
    ISqlServerFhirModel model,
    SchemaInformation schema,
    HashingSqlQueryParameterManager parameters,
    bool isAsyncOperation)
{
    internal string Probe(TableProbe probe)
    {
        var id = parameters.AddParameter(VLatest.SearchParam.SearchParamId, probe.SearchParamId, true);
        if (probe.Arms.Count == 0)
        {
            return $"SearchParamId = {id}";
        }

        var arms = probe.Arms.Select(arm =>
        {
            var expression = (SearchParameterExpression)arm.Expression;
            var predicate = Emit(expression.Expression, probe.Generator);
            return arm.Negated ? $"NOT {predicate}" : predicate;
        });
        return $"SearchParamId = {id} AND ({string.Join(" OR ", arms)})";
    }

    internal string Scalar(ScalarPredicate predicate, SearchParameterQueryGenerator generator)
    {
        var sql = Emit(predicate.Expression, generator);
        return predicate.Negated ? $"NOT {sql}" : sql;
    }

    internal string Emit(Expression expression, SearchParameterQueryGenerator generator)
    {
        var builder = new IndentedStringBuilder(new StringBuilder());
        var context = new SearchParameterQueryGeneratorContext(builder, parameters, model, schema, isAsyncOperation, tableAlias: null);
        expression.AcceptVisitor(generator, context);
        if (builder.Length == 0)
        {
            throw new NotSupportedException(expression.GetType().Name);
        }

        return $"({builder})";
    }
}
