// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using static Microsoft.Health.Fhir.SqlServer.Features.Search.Planning.MatchFilterFactory;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Lowering;

internal sealed class MatchFilterLowering(
    ISqlServerFhirModel model,
    SearchParamTableExpressionQueryGeneratorFactory generators,
    SearchCompilationInput input,
    SmartCompartmentMembershipContext membership)
{
    internal MatchFilter Lower(Expression expression, bool negated = false, int depth = 0)
    {
        if (depth > 100)
        {
            throw new SearchParameterTooComplexException();
        }

        switch (expression)
        {
            case NotExpression not:
                return Lower(not.Expression, !negated, depth + 1);
            case MultiaryExpression { MultiaryOperation: MultiaryOperator.And } group when !negated && HasField(group):
                return CompartmentReferences(group);
            case MultiaryExpression multi:
                var operands = multi.Expressions.Select(x => Lower(x, negated, depth + 1));
                return (multi.MultiaryOperation == MultiaryOperator.And) != negated ? And(operands) : Or(operands);
            case UnionExpression union:
                var branches = union.Expressions.Select(x => Lower(x, negated, depth + 1));
                return negated ? And(branches) : Or(branches);
            case ChainedExpression chain when !negated:
                var link = new ChainLink(
                    model.GetSearchParamId(chain.ReferenceSearchParameter.Url),
                    TypeIds(chain.ResourceTypes),
                    TypeIds(chain.TargetResourceTypes),
                    chain.Reversed,
                    TraversalAuth.Create(input.CompartmentResourceType, membership, All, ResourceTypeSet.All));
                return Chain(link, Lower(chain.Expression, false, depth + 1));
            case NotReferencedExpression absent when !negated:
                return new MatchFilter.NotReferenced(absent);
            case NotReferencingExpression unassigned when !negated:
                return new MatchFilter.NotReferencing(unassigned);
            case SmartCompartmentSearchExpression smart when !negated:
                return new MatchFilter.Compartment(Expression.CompartmentSearch(smart.CompartmentType, smart.CompartmentId, [.. smart.FilteredResourceTypes]));
            case CompartmentSearchExpression compartment when !negated:
                return new MatchFilter.Compartment(compartment);
            case SearchParameterExpressionBase parameter:
                return LowerParameter(parameter, negated);
            default:
                throw new NotSupportedException(expression.GetType().Name);
        }
    }

    private static bool HasField(MultiaryExpression group)
    {
        for (int i = 0; i < group.Expressions.Count; i++)
        {
            if (group.Expressions[i] is IFieldExpression)
            {
                return true;
            }
        }

        return false;
    }

    private EquatableArray<short> TypeIds(string[] types)
    {
        var ids = new short[types.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = model.GetResourceTypeId(types[i]);
        }

        return new(ImmutableCollectionsMarshal.AsImmutableArray(ids));
    }

    private MatchFilter CompartmentReferences(MultiaryExpression group)
    {
        // Core shares the local-reference fields across typed parameter alternatives. Bind them to each row before expanding untyped references.
        var selector = group.Expressions.Single(x => x is not IFieldExpression);
        IEnumerable<Expression> choices = selector is MultiaryExpression { MultiaryOperation: MultiaryOperator.Or } alternatives
            ? alternatives.Expressions
            : [selector];
        var fields = Expression.And(group.Expressions.Where(x => x is IFieldExpression).ToArray());
        return Or(choices.Select(choice =>
        {
            if (choice is not SearchParameterExpression { Expression: SearchParameterExpression { Parameter.Code: SearchParameterNames.ResourceType } type } parameter)
            {
                throw new NotSupportedException(choice.GetType().Name);
            }

            return And(Resource(type), LowerParameter(new SearchParameterExpression(parameter.Parameter, fields), false));
        }));
    }

    private MatchFilter LowerParameter(SearchParameterExpressionBase parameter, bool negated)
    {
        if (parameter is SearchParameterExpression { Expression: NotExpression not })
        {
            return LowerParameter(new SearchParameterExpression(parameter.Parameter, not.Expression), !negated);
        }

        if (parameter.Parameter.ColumnLocation().HasFlag(SearchParameterColumnLocation.ResourceTable))
        {
            if (parameter is SearchParameterExpression { Parameter.Code: SearchParameterNames.Id or SearchParameterNames.ResourceType } resource)
            {
                parameter = LeafNormalizer.ExpandIn(resource);
            }

            return Resource(parameter, negated);
        }

        short id = model.GetSearchParamId(parameter.Parameter.Url);
        if (parameter is MissingSearchParameterExpression missing)
        {
            return Probe(new(generators.GetGenerator(parameter.Parameter), id, []), missing.IsMissing != negated);
        }

        var expanded = LeafNormalizer.ExpandIn((SearchParameterExpression)parameter);
        var scalar = (SearchParameterExpression)expanded.AcceptVisitor(UntypedReferenceRewriter.Instance, null);
        var generator = generators.VisitSearchParameter(scalar, null);
        return Probe(new(generator, id, LeafNormalizer.Arms(scalar, input.EnableInstantDateTime)), negated);
    }
}
