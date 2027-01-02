// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;

internal sealed class PlanShapeWriter : IMatchFilterVisitor<object>
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { MaxDepth = 512 };

    internal static string Fingerprint(SqlSearchPlan plan, string emitterVersion, IEnumerable<ParameterSignature> parameters)
    {
        var writer = new PlanShapeWriter();
        var page = plan.Page;
        var includes = plan.Includes;
        var shape = new
        {
            emitterVersion,
            Types = Types(plan.Scope.Types),
            plan.Scope.Versions,
            Min = plan.Scope.SurrogateIds.Min.HasValue,
            Max = plan.Scope.SurrogateIds.Max.HasValue,
            Filter = plan.Filter.Accept(writer),
            Order = page.Order.GetType().Name,
            page.Order.Direction,
            Parameter = (page.Order as OrderSpec.SearchValue)?.Parameter.Url,
            page.Phase,
            page.Lookahead,
            Cursor = page.Cursor == null ? null : new { Type = page.Cursor.ResourceTypeId.HasValue, Value = page.Cursor.SortValue.HasValue, Text = page.Cursor.TextValue != null },
            includes.Mode,
            IncludeCursor = includes.Cursor != null,
            Edges = includes.Edges.Select(edge => new
            {
                edge.Id,
                edge.Reversed,
                edge.ReferenceSearchParamId,
                edge.SeedTypes,
                edge.ProducedTypes,
                Producers = edge.Producers.Select(p => (p as ProducerRef.Edge)?.Id),
                Auth = writer.Auth(edge.Auth),
            }),
            plan.Projection,
            parameters,
        };

        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(shape, SerializerOptions)));
    }

    object IMatchFilterVisitor<object>.Visit(MatchFilter.All filter) => "all";

    object IMatchFilterVisitor<object>.Visit(MatchFilter.Empty filter) => "empty";

    object IMatchFilterVisitor<object>.Visit(MatchFilter.And filter) => new { And = filter.Operands.Select(child => child.Accept(this)) };

    object IMatchFilterVisitor<object>.Visit(MatchFilter.Or filter) => new { Or = filter.Operands.Select(child => child.Accept(this)) };

    object IMatchFilterVisitor<object>.Visit(MatchFilter.TableExists filter) => new { Exists = Probe(filter.Probe) };

    object IMatchFilterVisitor<object>.Visit(MatchFilter.TableNotExists filter) => new { NotExists = Probe(filter.Probe) };

    object IMatchFilterVisitor<object>.Visit(MatchFilter.ResourcePredicate filter) => new { Resource = Scalar(filter.Predicate) };

    object IMatchFilterVisitor<object>.Visit(MatchFilter.Chain filter) => new
    {
        filter.Link.ReferenceSearchParamId,
        filter.Link.SourceTypes,
        filter.Link.TargetTypes,
        filter.Link.Reversed,
        Authorization = Auth(filter.Link.Auth),
        Target = filter.Target.Accept(this),
    };

    object IMatchFilterVisitor<object>.Visit(MatchFilter.NotReferenced filter) =>
        new { NotReferenced = filter.Expression.ReferenceSearchParameter?.Url, filter.Expression.SourceResourceType, filter.Expression.WildCard };

    object IMatchFilterVisitor<object>.Visit(MatchFilter.NotReferencing filter) =>
        new { NotReferencing = filter.Expression.ReferenceSearchParameter.Url, filter.Expression.SourceResourceType };

    object IMatchFilterVisitor<object>.Visit(MatchFilter.Compartment filter) => new { filter.Expression.CompartmentType };

    private static object Types(ResourceTypeSet types) => new { types.IsRestricted, types.Ids };

    private static object Probe(TableProbe probe) => new
    {
        Generator = probe.Generator.GetType().Name,
        probe.SearchParamId,
        Arms = probe.Arms.Select(Scalar),
    };

    private static object Scalar(ScalarPredicate predicate) => new { predicate.Negated, Expression = Leaf(predicate.Expression) };

    private static object Leaf(Expression expression) => expression switch
    {
        SearchParameterExpression { Parameter.Code: SearchParameterNames.ResourceType } type when MatchFilterFactory.TryValues(type, out var types) =>
            new { ResourceTypes = types.Order(StringComparer.Ordinal) },
        SearchParameterExpression parameter => new { parameter.Parameter.Url, parameter.Parameter.Code, Value = Leaf(parameter.Expression) },
        MissingSearchParameterExpression missing => new { missing.Parameter.Url, missing.IsMissing },
        MultiaryExpression group => new { group.MultiaryOperation, Children = group.Expressions.Select(Leaf) },
        NotExpression not => new { Not = Leaf(not.Expression) },
        BinaryExpression { Value: PrimaryKeyRange range } primary => new
        {
            primary.BinaryOperator,
            range.CurrentValue.ResourceTypeId,
            Next = Enumerable.Range(0, range.NextResourceTypeIds.Length).Where(i => range.NextResourceTypeIds[i]),
        },
        BinaryExpression { FieldName: SqlFieldName.DateTimeIsLongerThanADay } length => new { length.FieldName, length.ComponentIndex, length.Value },
        BinaryExpression binary => new { binary.FieldName, binary.ComponentIndex, binary.BinaryOperator, Type = binary.Value.GetType().Name },
        StringExpression text => new
        {
            text.FieldName,
            text.ComponentIndex,
            text.StringOperator,
            text.IgnoreCase,
            text.RequiresBinaryMatch,
            ReferenceType = text.FieldName == FieldName.ReferenceResourceType ? text.Value : null,
            AtOverflowBoundary = text.FieldName == FieldName.TokenCode && text.Value.Length == VLatest.TokenSearchParam.Code.Metadata.MaxLength,
        },
        MissingFieldExpression missing => new { Missing = missing.FieldName, missing.ComponentIndex },
        InExpression<string> list => new { In = list.FieldName, list.ComponentIndex, list.Values.Count },
        InExpression<short> ids => new { In = ids.FieldName, ids.ComponentIndex, ids.Values.Count },
        _ => throw new NotSupportedException(expression.GetType().Name),
    };

    private object Auth(TraversalAuth auth)
    {
        var membership = auth.Compartment;
        return new
        {
            Allowed = Types(auth.AllowedTypes),
            Granular = auth.GranularScope.Accept(this),
            Compartment = membership == null ? null : new
            {
                membership.CompartmentResourceType,
                Shared = membership.SharedResourceTypes.IsDefault ? [] : membership.SharedResourceTypes,
                Rules = membership.MembershipRules.IsDefault ? [] : membership.MembershipRules,
                Conditional = membership.ConditionalRules.IsDefault ? [] : membership.ConditionalRules,
            },
        };
    }
}
