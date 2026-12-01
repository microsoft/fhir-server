// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators
{
    /// <summary>
    /// Generates predicates for <see cref="SqlSearchParameters.ResourceKeyParameter"/>.
    /// These take the form of
    /// (ResourceTypeId = type1 AND ResourceId IN (ids1)) OR (ResourceTypeId = type2 AND ResourceId IN (ids2))
    /// </summary>
    internal class ResourceKeyParameterQueryGenerator : ResourceTableSearchParameterQueryGenerator
    {
        public static new readonly ResourceKeyParameterQueryGenerator Instance = new();

        public override SearchParameterQueryGeneratorContext VisitBinary(BinaryExpression expression, SearchParameterQueryGeneratorContext context)
        {
            var keys = (ResourceIdsByType)expression.Value;

            context.StringBuilder.AppendLine("(");
            using (context.StringBuilder.Indent())
            {
                bool first = true;
                foreach ((string resourceType, var resourceIds) in keys.IdsByType)
                {
                    if (resourceIds.Count == 0 || !context.Model.TryGetResourceTypeId(resourceType, out short resourceTypeId))
                    {
                        continue;
                    }

                    if (!first)
                    {
                        context.StringBuilder.AppendLine();
                        context.StringBuilder.Append("OR ");
                    }

                    first = false;
                    context.StringBuilder.Append("(");
                    VisitSimpleBinary(BinaryOperator.Equal, context, VLatest.Resource.ResourceTypeId, null, resourceTypeId, includeInParameterHash: false);
                    context.StringBuilder.Append(" AND ");
                    VisitJsonStringIn(context, VLatest.Resource.ResourceId, resourceIds);
                    context.StringBuilder.Append(")");
                }

                if (first)
                {
                    context.StringBuilder.Append("1 = 0");
                }
            }

            context.StringBuilder.AppendLine(")");

            return context;
        }
    }
}
