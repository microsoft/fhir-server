// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Features.Search.SemanticSearch;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Search.SemanticSearch;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators
{
    internal static class SemanticSearchSqlWriter
    {
        internal const string DistanceColumnName = "SemanticDistance";
        private const string ApproximateQueryVariable = "@SemanticQuery";

        internal static void AppendQueryDeclaration(SearchParameterQueryGeneratorContext sql, PreparedVectorSearchQuery preparedQuery)
        {
            // VECTOR_SEARCH accepts only a variable as the query vector, so it cannot be cast inline.
            object queryEmbeddingParameter = sql.Parameters.AddParameter(SqlVectorFormatter.Format(preparedQuery.Embedding), includeInHash: false);
            sql.StringBuilder.Append("DECLARE ").Append(ApproximateQueryVariable).Append(" VECTOR(").Append(VectorSearchConfiguration.SupportedDimensions).Append(") = CAST(")
                .Append(queryEmbeddingParameter).Append(" AS VECTOR(").Append(VectorSearchConfiguration.SupportedDimensions).AppendLine("));");
        }

        // Attaches each candidate's best-chunk distance as "semantic". On the approximate path, filterCte holds the structured candidates when SearchParamTableExpressions is non-empty.
        internal static void AppendSearch(
            SearchParameterQueryGeneratorContext sql,
            SqlSearchOptions options,
            int? candidateMultiplier,
            SqlRootExpression expression,
            string filterCte,
            HashSet<short> searchParamIds)
        {
            short searchParamId = sql.Model.GetSearchParamId(options.PreparedVectorQuery.SearchParameter.Url);
            searchParamIds.Add(searchParamId);
            if (candidateMultiplier is { } multiplier)
            {
                AppendApproximateVectorSearchJoin(sql, options, multiplier, expression, filterCte, searchParamId);
            }
            else
            {
                AppendVectorSearchApply(sql, options.PreparedVectorQuery, searchParamId);
            }
        }

        // Resumes after the last (distance, resource) returned by the previous page.
        internal static void AppendContinuation(SearchParameterQueryGeneratorContext sql, in IndentedStringBuilder.DelimitedScope delimitedClause, SqlSearchOptions options, bool isApproximate)
        {
            if (options.SemanticContinuationToken is not { } continuationToken)
            {
                return;
            }

            object distanceParameter = sql.Parameters.AddParameter(continuationToken.Distance, includeInHash: false);
            object resourceTypeParameter = sql.Parameters.AddParameter(continuationToken.ResourceTypeId, includeInHash: false);
            object surrogateIdParameter = sql.Parameters.AddParameter(continuationToken.ResourceSurrogateId, includeInHash: false);

            delimitedClause.BeginDelimitedElement()
                .Append("(semantic.SemanticDistance > ").Append(distanceParameter)
                .Append(" OR (semantic.SemanticDistance = ").Append(distanceParameter).Append(" AND (")
                .Append(VLatest.Resource.ResourceTypeId, sql.TableAlias).Append(" > ").Append(resourceTypeParameter)
                .Append(" OR (").Append(VLatest.Resource.ResourceTypeId, sql.TableAlias).Append(" = ").Append(resourceTypeParameter)
                .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, sql.TableAlias).Append(" > ").Append(surrogateIdParameter)
                .Append("))))");

            if (isApproximate)
            {
                delimitedClause.BeginDelimitedElement();
                AppendApproximateContinuationDuplicateGuard(sql, options.PreparedVectorQuery, distanceParameter);
            }
        }

        private static void AppendVectorSearchApply(SearchParameterQueryGeneratorContext sql, PreparedVectorSearchQuery preparedQuery, short searchParamId)
        {
            const string vectorTableAlias = "v";

            object distanceMetricParameter = sql.Parameters.AddParameter(VectorSearchConfiguration.SupportedDistanceMetric, includeInHash: false);
            object queryEmbeddingParameter = sql.Parameters.AddParameter(SqlVectorFormatter.Format(preparedQuery.Embedding), includeInHash: false);
            object maximumDistanceParameter = sql.Parameters.AddParameter(2 * (1 - preparedQuery.MinimumScore), includeInHash: false);

            sql.StringBuilder.AppendLine("     CROSS APPLY")
                .AppendLine("     (")
                .Append("         SELECT TOP (1) VECTOR_DISTANCE(").Append(distanceMetricParameter).Append(", ")
                .Append(VLatest.VectorSearchParam.Embedding, vectorTableAlias).Append(", CAST(")
                .Append(queryEmbeddingParameter).Append(" AS VECTOR(").Append(VectorSearchConfiguration.SupportedDimensions).AppendLine("))) AS SemanticDistance")
                .Append("         FROM ").Append(VLatest.VectorSearchParam).Append(" AS ").AppendLine(vectorTableAlias)
                .Append("         WHERE ").Append(VLatest.VectorSearchParam.ResourceTypeId, vectorTableAlias).Append(" = ").Append(VLatest.Resource.ResourceTypeId, sql.TableAlias).AppendLine()
                .Append("           AND ").Append(VLatest.VectorSearchParam.ResourceSurrogateId, vectorTableAlias).Append(" = ").Append(VLatest.Resource.ResourceSurrogateId, sql.TableAlias).AppendLine()
                .Append("           AND ").Append(VLatest.VectorSearchParam.SearchParamId, vectorTableAlias).Append(" = ").Append(sql.Parameters.AddParameter(VLatest.VectorSearchParam.SearchParamId, searchParamId, includeInHash: true)).AppendLine()
                .Append("           AND ").Append(VLatest.VectorSearchParam.EmbeddingModelId, vectorTableAlias).Append(" = ").Append(sql.Parameters.AddParameter(VLatest.VectorSearchParam.EmbeddingModelId, preparedQuery.EmbeddingModelId, includeInHash: false)).AppendLine()
                .Append("           AND VECTOR_DISTANCE(").Append(distanceMetricParameter).Append(", ")
                .Append(VLatest.VectorSearchParam.Embedding, vectorTableAlias).Append(", CAST(")
                .Append(queryEmbeddingParameter).Append(" AS VECTOR(").Append(VectorSearchConfiguration.SupportedDimensions).Append("))) <= ").Append(maximumDistanceParameter).AppendLine()
                .Append("         ORDER BY VECTOR_DISTANCE(").Append(distanceMetricParameter).Append(", ")
                .Append(VLatest.VectorSearchParam.Embedding, vectorTableAlias).Append(", CAST(")
                .Append(queryEmbeddingParameter).Append(" AS VECTOR(").Append(VectorSearchConfiguration.SupportedDimensions).Append("))), ")
                .Append(VLatest.VectorSearchParam.ChunkOrdinal, vectorTableAlias).AppendLine(" ASC")
                .AppendLine("     ) semantic");
        }

        // Approximate retrieval ranks only the nearest candidate chunks, so it is used only when a candidate multiplier is
        // configured and results page in relevance order (no sort, or _score first). Counts and other sorts rank exactly.
        internal static int? GetCandidateMultiplier(SqlSearchOptions options)
        {
            if (options.ApproximateVectorCandidateMultiplier is { } configuredMultiplier
                && !options.CountOnly
                && (options.Sort.Count == 0 || IsScoreSort(options)))
            {
                return configuredMultiplier;
            }

            return null;
        }

        // Replaces the per-resource exact scan with a DiskANN candidate search. Structured filters sit inside the
        // approximate block so that they are applied while the index is searched (iterative filtering) rather than
        // after a fixed number of nearest neighbors was returned. Chunks are then reduced to the best one per resource.
        // The outer query keeps every predicate, so this only narrows which candidates the index examines.
        private static void AppendApproximateVectorSearchJoin(SearchParameterQueryGeneratorContext sql, SqlSearchOptions options, int candidateMultiplier, SqlRootExpression expression, string filterCte, short searchParamId)
        {
            const string candidateAlias = "c";
            const string vectorTableAlias = "v";
            const string distanceAlias = "s";
            const string resourceFilterAlias = "rr";
            const string cteFilterAlias = "f";

            PreparedVectorSearchQuery preparedQuery = options.PreparedVectorQuery;

            long candidateLimit = Math.Min(((long)options.MaxItemCount + 1) * candidateMultiplier, int.MaxValue);
            object candidateLimitParameter = sql.Parameters.AddParameter((int)candidateLimit, includeInHash: false);
            object maximumDistanceParameter = sql.Parameters.AddParameter(2 * (1 - preparedQuery.MinimumScore), includeInHash: false);

            sql.StringBuilder.AppendLine("     JOIN")
                .AppendLine("     (")
                .Append("         SELECT ").Append(VLatest.VectorSearchParam.ResourceTypeId, candidateAlias).Append(", ")
                .Append(VLatest.VectorSearchParam.ResourceSurrogateId, candidateAlias).Append(", MIN(").Append(candidateAlias).AppendLine(".distance) AS SemanticDistance")
                .AppendLine("         FROM")
                .AppendLine("         (")
                .Append("             SELECT TOP (").Append(candidateLimitParameter).Append(") WITH APPROXIMATE ")
                .Append(VLatest.VectorSearchParam.ResourceTypeId, vectorTableAlias).Append(", ")
                .Append(VLatest.VectorSearchParam.ResourceSurrogateId, vectorTableAlias).Append(", ").Append(distanceAlias).AppendLine(".distance")
                .Append("             FROM VECTOR_SEARCH(TABLE = ").Append(VLatest.VectorSearchParam).Append(" AS ").Append(vectorTableAlias)
                .Append(", COLUMN = ").Append(VLatest.VectorSearchParam.Embedding.ToString()).Append(", SIMILAR_TO = ").Append(ApproximateQueryVariable)
                .Append(", METRIC = '").Append(VectorSearchConfiguration.SupportedDistanceMetric).Append("') AS ").AppendLine(distanceAlias);

            bool filtersOnResourceTable = expression.SearchParamTableExpressions.Count == 0 && expression.ResourceTableExpressions.Count > 0;
            if (filtersOnResourceTable)
            {
                sql.StringBuilder.Append("             INNER JOIN ").Append(VLatest.Resource).Append(" AS ").Append(resourceFilterAlias).Append(" ON ")
                    .Append(VLatest.Resource.ResourceTypeId, resourceFilterAlias).Append(" = ").Append(VLatest.VectorSearchParam.ResourceTypeId, vectorTableAlias).Append(" AND ")
                    .Append(VLatest.Resource.ResourceSurrogateId, resourceFilterAlias).Append(" = ").Append(VLatest.VectorSearchParam.ResourceSurrogateId, vectorTableAlias).AppendLine();
            }

            sql.StringBuilder.Append("             WHERE ").Append(VLatest.VectorSearchParam.SearchParamId, vectorTableAlias).Append(" = ").Append(sql.Parameters.AddParameter(VLatest.VectorSearchParam.SearchParamId, searchParamId, includeInHash: true)).AppendLine()
                .Append("               AND ").Append(VLatest.VectorSearchParam.EmbeddingModelId, vectorTableAlias).Append(" = ").Append(sql.Parameters.AddParameter(VLatest.VectorSearchParam.EmbeddingModelId, preparedQuery.EmbeddingModelId, includeInHash: false)).AppendLine()
                .Append("               AND ").Append(distanceAlias).Append(".distance <= ").Append(maximumDistanceParameter).AppendLine();

            if (options.SemanticContinuationToken is { } continuationToken)
            {
                // The outer query applies the exact (distance, resource) boundary; this lets the index skip earlier pages.
                sql.StringBuilder.Append("               AND ").Append(distanceAlias).Append(".distance >= ").Append(sql.Parameters.AddParameter(continuationToken.Distance, includeInHash: false)).AppendLine();
            }

            if (expression.SearchParamTableExpressions.Count > 0)
            {
                sql.StringBuilder.Append("               AND EXISTS (SELECT 1 FROM ").Append(filterCte).Append(" AS ").Append(cteFilterAlias)
                    .Append(" WHERE ").Append(cteFilterAlias).Append(".T1 = ").Append(VLatest.VectorSearchParam.ResourceTypeId, vectorTableAlias)
                    .Append(" AND ").Append(cteFilterAlias).Append(".Sid1 = ").Append(VLatest.VectorSearchParam.ResourceSurrogateId, vectorTableAlias).AppendLine(")");
            }

            if (filtersOnResourceTable)
            {
                foreach (Expression resourceTablePredicate in expression.ResourceTableExpressions)
                {
                    sql.StringBuilder.Append("               AND ");
                    resourceTablePredicate.AcceptVisitor(ResourceTableSearchParameterQueryGenerator.Instance, sql.WithTableAlias(resourceFilterAlias));
                    sql.StringBuilder.AppendLine();
                }
            }

            sql.StringBuilder.Append("             ORDER BY ").Append(distanceAlias).AppendLine(".distance")
                .Append("         ) AS ").AppendLine(candidateAlias)
                .Append("         GROUP BY ").Append(VLatest.VectorSearchParam.ResourceTypeId, candidateAlias).Append(", ")
                .Append(VLatest.VectorSearchParam.ResourceSurrogateId, candidateAlias).AppendLine()
                .Append("     ) AS semantic ON semantic.").Append(VLatest.VectorSearchParam.ResourceTypeId.ToString()).Append(" = ")
                .Append(VLatest.Resource.ResourceTypeId, sql.TableAlias).Append(" AND semantic.").Append(VLatest.VectorSearchParam.ResourceSurrogateId.ToString()).Append(" = ")
                .Append(VLatest.Resource.ResourceSurrogateId, sql.TableAlias).AppendLine();
        }

        // The index lower bound (distance >= boundary) skips earlier pages, but it also hides the best chunk of a resource
        // that was already returned while leaving its worse chunks visible, which would return the resource again with a
        // worse distance. A resource whose true best chunk lies before the boundary belongs to an earlier page.
        private static void AppendApproximateContinuationDuplicateGuard(SearchParameterQueryGeneratorContext sql, PreparedVectorSearchQuery preparedQuery, object boundaryDistanceParameter)
        {
            const string guardAlias = "b";

            short searchParamId = sql.Model.GetSearchParamId(preparedQuery.SearchParameter.Url);

            sql.StringBuilder.Append("NOT EXISTS (SELECT 1 FROM ").Append(VLatest.VectorSearchParam).Append(" AS ").Append(guardAlias)
                .Append(" WHERE ").Append(VLatest.VectorSearchParam.ResourceTypeId, guardAlias).Append(" = ").Append(VLatest.Resource.ResourceTypeId, sql.TableAlias)
                .Append(" AND ").Append(VLatest.VectorSearchParam.ResourceSurrogateId, guardAlias).Append(" = ").Append(VLatest.Resource.ResourceSurrogateId, sql.TableAlias)
                .Append(" AND ").Append(VLatest.VectorSearchParam.SearchParamId, guardAlias).Append(" = ").Append(sql.Parameters.AddParameter(VLatest.VectorSearchParam.SearchParamId, searchParamId, includeInHash: true))
                .Append(" AND ").Append(VLatest.VectorSearchParam.EmbeddingModelId, guardAlias).Append(" = ").Append(sql.Parameters.AddParameter(VLatest.VectorSearchParam.EmbeddingModelId, preparedQuery.EmbeddingModelId, includeInHash: false))
                .Append(" AND VECTOR_DISTANCE('").Append(VectorSearchConfiguration.SupportedDistanceMetric).Append("', ")
                .Append(VLatest.VectorSearchParam.Embedding, guardAlias).Append(", ").Append(ApproximateQueryVariable).Append(") < ").Append(boundaryDistanceParameter).AppendLine(")");
        }

        internal static bool IsScoreSort(SearchOptions searchOptions)
        {
            return searchOptions.Sort.Count > 0 && searchOptions.Sort[0].searchParameterInfo.Name == SearchParameterNames.Score;
        }
    }
}
