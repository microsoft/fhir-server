// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.ValueSets;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Lowering;

internal static class SameRowDateCombiner
{
    internal static void Combine(List<Expression> terms)
    {
        int count = 0;
        foreach (var term in terms)
        {
            count += term is SearchParameterExpression { Parameter.Type: SearchParamType.Date } ? 1 : 0;
        }

        if (count < 2)
        {
            return;
        }

        // A period can span both bounds even when its end lower bound exceeds its start upper bound.
        var dates = terms.OfType<SearchParameterExpression>().Where(x => x.Parameter.Type == SearchParamType.Date);
        foreach (var group in dates.GroupBy(x => x.Parameter))
        {
            if (group.Count() != 2)
            {
                continue;
            }

            var lower = group.FirstOrDefault(x => x.Expression is BinaryExpression
            {
                FieldName: FieldName.DateTimeEnd,
                BinaryOperator: BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual,
            });
            var upper = group.FirstOrDefault(x => x.Expression is BinaryExpression
            {
                FieldName: FieldName.DateTimeStart,
                BinaryOperator: BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual,
            });
            if (lower?.Expression is BinaryExpression left && upper?.Expression is BinaryExpression right && left.ComponentIndex == right.ComponentIndex)
            {
                terms.Remove(lower);
                terms.Remove(upper);
                terms.Add(new SearchParameterExpression(group.Key, Expression.And(left, right)));
            }
        }
    }
}
