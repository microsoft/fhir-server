// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Schema.Model;
using Microsoft.Health.SqlServer.Features.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators
{
    internal sealed class IncludeSqlWriter(IndentedStringBuilder sql, HashingSqlQueryParameterManager parameters, ISqlServerFhirModel model)
    {
        private const string ReferenceSourceAlias = "refSource";
        private const string ReferenceTargetAlias = "refTarget";
        private readonly List<string> _includeCteIds = [];
        private readonly Dictionary<string, List<string>> _includeLimitCtesByResourceType = [];

        // Kept as a field to preserve baseline behavior: an :iterate source list can alias a dictionary entry,
        // and later implicit-target reverse iterations append to that list before deduplicating.
        private List<string> _includeFromCteIds;

        /// <summary>
        /// A count over an $includes operation counts the distinct included resources of the whole original search.
        /// It ignores the includes continuation token (match page, include cursor, page sizes), the limits and the sort.
        /// </summary>
        internal static bool IsIncludesCount(SearchOptions context) => context.CountOnly && context.IsIncludesOperation;

        // Caller passes null for smartScopeCte / membership only when already checked and not applicable to this query.
        internal void AppendInclude(
            IncludeExpression includeExpression,
            SearchOptions context,
            string mainSelectCte,
            string includeCte,
            string nextCte,
            string smartScopeCte,
            SmartCompartmentMembershipContext membership)
        {
            sql.Append("SELECT DISTINCT ");

            // Adding 1 to the include count for detecting a case of truncated "include" resources.
            // A count must see every included resource, so it is not truncated.
            if (!IsIncludesCount(context))
            {
                sql.Append("TOP (").Append(parameters.AddParameter(context.IncludeCount + 1, includeInHash: false)).Append(") ");
            }

            var table = !includeExpression.Reversed ? ReferenceTargetAlias : ReferenceSourceAlias;

            sql.Append(VLatest.Resource.ResourceTypeId, table).Append(" AS T1, ")
                .Append(VLatest.Resource.ResourceSurrogateId, table);

            // Always project IsPartial to maintain consistent column count across UNION branches
            sql.AppendLine(" AS Sid1, 0 AS IsMatch, 0 AS IsPartial ");

            sql.Append("FROM ").Append(VLatest.ReferenceSearchParam).Append(' ').AppendLine(ReferenceSourceAlias)
                .Append("     JOIN ").Append(VLatest.Resource).Append(' ').Append(ReferenceTargetAlias)
                .Append(" ON ").Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, ReferenceSourceAlias).Append(" = ").Append(VLatest.Resource.ResourceTypeId, ReferenceTargetAlias)
                .Append(" AND ").Append(VLatest.ReferenceSearchParam.ReferenceResourceId, ReferenceSourceAlias).Append(" = ").AppendLine(VLatest.Resource.ResourceId, ReferenceTargetAlias);

            using (var delimited = sql.BeginDelimitedWhereClause())
            {
                if (!includeExpression.WildCard)
                {
                    delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.SearchParamId, ReferenceSourceAlias)
                        .Append(" = ").Append(parameters.AddParameter(VLatest.ReferenceSearchParam.SearchParamId, model.GetSearchParamId(includeExpression.ReferenceSearchParameter.Url), true));
                }

                if (!includeExpression.WildCard && includeExpression.TargetResourceType != null)
                {
                    delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, ReferenceSourceAlias)
                        .Append(" = ").Append(parameters.AddParameter(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, model.GetResourceTypeId(includeExpression.TargetResourceType), true));
                }
                else if (smartScopeCte == null && includeExpression.AllowedResourceTypesByScope != null &&
                    !includeExpression.AllowedResourceTypesByScope.Contains(KnownResourceTypes.All))
                {
                    // Filter the candidate's type: the referencing resource for _revinclude, the target for _include.
                    Column candidateType = includeExpression.Reversed ? VLatest.ReferenceSearchParam.ResourceTypeId : VLatest.ReferenceSearchParam.ReferenceResourceTypeId;
                    delimited.BeginDelimitedElement().Append(candidateType, ReferenceSourceAlias)
                        .Append(" IN (")
                        .Append(string.Join(", ", includeExpression.AllowedResourceTypesByScope.Select(x => parameters.AddParameter(candidateType, model.GetResourceTypeId(x), true))))
                        .Append(")");
                }

                // We should remove IsHistory from ReferenceSearchParam (Source) only but keep on Resource (Target)
                ResourceVersionSqlWriter.AppendHistoryClause(delimited, context.ResourceVersionTypes, tableAlias: ReferenceTargetAlias);

                ResourceVersionSqlWriter.AppendDeletedClause(delimited, context.ResourceVersionTypes, ReferenceTargetAlias);

                table = !includeExpression.Reversed ? ReferenceSourceAlias : ReferenceTargetAlias;

                // For RevIncludeIterate we expect to have a TargetType specified if the target reference can be of multiple types
                var resourceTypeIds = includeExpression.ResourceTypes.Select(x => model.GetResourceTypeId(x)).ToArray();
                if (includeExpression.Reversed && includeExpression.Iterate)
                {
                    if (includeExpression.TargetResourceType != null)
                    {
                        resourceTypeIds = new[] { model.GetResourceTypeId(includeExpression.TargetResourceType) };
                    }
                    else if (includeExpression.ReferenceSearchParameter?.TargetResourceTypes?.Count > 0)
                    {
                        resourceTypeIds = new[] { model.GetResourceTypeId(includeExpression.ReferenceSearchParameter.TargetResourceTypes.ToList().First()) };
                    }
                }

                delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.ResourceTypeId, table)
                    .Append(" IN (")
                    .Append(string.Join(", ", resourceTypeIds))
                    .Append(")");

                var fromCte = GetSourceCtes(includeExpression, mainSelectCte);

                if (includeExpression.Reversed && includeExpression.SourceResourceType != "*")
                {
                    delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.ResourceTypeId, ReferenceSourceAlias)
                        .Append(" = ").Append(parameters.AddParameter(VLatest.ReferenceSearchParam.ResourceTypeId, model.GetResourceTypeId(includeExpression.SourceResourceType), true));
                }

                var includesContinuationToken = IncludesContinuationToken.FromString(context.IncludesContinuationToken);
                if (context.IsIncludesOperation
                    && !IsIncludesCount(context)
                    && includesContinuationToken is { IncludeResourceTypeId: not null, IncludeResourceSurrogateId: not null })
                {
                    var tableAlias = includeExpression.Reversed ? ReferenceSourceAlias : ReferenceTargetAlias;
                    delimited.BeginDelimitedElement()
                        .Append("(")
                        .Append(VLatest.Resource.ResourceTypeId, tableAlias)
                        .Append(" > ")
                        .Append(includesContinuationToken.IncludeResourceTypeId)
                        .Append(" OR (")
                        .Append(VLatest.Resource.ResourceTypeId, tableAlias)
                        .Append(" = ")
                        .Append(includesContinuationToken.IncludeResourceTypeId)
                        .Append(" AND ")
                        .Append(VLatest.ReferenceSearchParam.ResourceSurrogateId, tableAlias)
                        .Append(" > ")
                        .Append(includesContinuationToken.IncludeResourceSurrogateId)
                        .Append("))");
                }

                var scope = delimited.BeginDelimitedElement();
                scope.Append("EXISTS (");
                for (var index = 0; index < fromCte.Count; index++)
                {
                    var cte = fromCte[index];
                    scope.Append("SELECT * FROM ").Append(cte)
                        .Append(" WHERE ").Append(VLatest.Resource.ResourceTypeId, table).Append(" = T1 AND ")
                        .Append(VLatest.Resource.ResourceSurrogateId, table).Append(" = Sid1");

                    if (!includeExpression.Iterate && !context.IsIncludesOperation)
                    {
                        // Limit the join to the main select CTE.
                        // The main select will have max+1 items in the result set to account for paging, so we only want to join using the max amount.

                        scope.Append(" AND Row < ").Append(parameters.AddParameter(context.MaxItemCount + 1, true));
                    }

                    if (index < fromCte.Count - 1)
                    {
                        scope.AppendLine(" UNION ALL ");
                    }
                }

                scope.Append(")");

                if (includeExpression.AllowedResourceTypesByScope != null && smartScopeCte != null)
                {
                    if (!includeExpression.Reversed)
                    {
                        var scopeForSmartV2 = delimited.BeginDelimitedElement();
                        scopeForSmartV2.Append("EXISTS (");
                        scopeForSmartV2.Append("SELECT * FROM ");
                        scopeForSmartV2.Append(smartScopeCte)
                            .Append(" WHERE ").Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, ReferenceSourceAlias).Append(" = T1 AND ")
                            .Append(VLatest.Resource.ResourceSurrogateId, ReferenceTargetAlias).Append(" = Sid1)");
                    }
                    else
                    {
                        var scopeForSmartV2 = delimited.BeginDelimitedElement();
                        scopeForSmartV2.Append("EXISTS (");
                        scopeForSmartV2.Append("SELECT * FROM ");
                        scopeForSmartV2.Append(smartScopeCte)
                            .Append(" WHERE ").Append(VLatest.ReferenceSearchParam.ResourceTypeId, ReferenceSourceAlias).Append(" = T1 AND ")
                            .Append(VLatest.ReferenceSearchParam.ResourceSurrogateId, ReferenceSourceAlias).Append(" = Sid1)");
                    }
                }

                if (membership != null)
                {
                    SmartCompartmentPredicateSqlWriter.Append(
                        delimited.BeginDelimitedElement(),
                        parameters,
                        model,
                        membership,
                        includeExpression.Reversed ? ReferenceSourceAlias : ReferenceTargetAlias,
                        candidateIsResourceTable: !includeExpression.Reversed);
                }
            }

            if (context.IsIncludesOperation)
            {
                if (!IsIncludesCount(context))
                {
                    sql.AppendLine("ORDER BY T1 ASC, Sid1 ASC");
                }

                _includeCteIds.Add(includeCte);
            }

            // Update target reference cte dictionary
            // An includes operation has no per-include limit cte, so for a count the include cte itself is what
            // :iterate expressions read from. Otherwise the cte that follows (the next include) would be referenced.
            var curLimitCte = IsIncludesCount(context) ? includeCte : nextCte;

            if (includeExpression.Reversed)
            {
                AddIncludeLimitCte(includeExpression.SourceResourceType, curLimitCte);
            }
            else
            {
                // Not reversed and a specific target type is provided as the 3rd part of include value
                if (includeExpression.TargetResourceType != null)
                {
                    AddIncludeLimitCte(includeExpression.TargetResourceType, curLimitCte);
                }
                else if (includeExpression.ReferenceSearchParameter != null)
                {
                    includeExpression.ReferenceSearchParameter.TargetResourceTypes?.ToList().ForEach(t => AddIncludeLimitCte(t, curLimitCte));
                }
            }

            if (includeExpression.WildCard)
            {
                includeExpression.ReferencedTypes?.ToList().ForEach(t => AddIncludeLimitCte(t, curLimitCte));
            }
        }

        private List<string> GetSourceCtes(IncludeExpression includeExpression, string mainSelectCte)
        {
            if (!includeExpression.Iterate)
            {
                return [mainSelectCte];
            }

            if (!includeExpression.Reversed || includeExpression.TargetResourceType != null)
            {
                string resourceType = includeExpression.Reversed ? includeExpression.TargetResourceType : includeExpression.SourceResourceType;
                return _includeLimitCtesByResourceType.TryGetValue(resourceType, out _includeFromCteIds) ? _includeFromCteIds : [mainSelectCte];
            }

            if (includeExpression.ReferenceSearchParameter?.TargetResourceTypes != null)
            {
                // A lookup miss above resets the shared list to null.
                _includeFromCteIds ??= [];

                // A reverse iteration without an explicit target has exactly one possible target type.
                var targetType = includeExpression.ReferenceSearchParameter.TargetResourceTypes[0];
                if (_includeLimitCtesByResourceType.TryGetValue(targetType, out var fromCtes))
                {
                    _includeFromCteIds.AddRange(fromCtes);
                }

                _includeFromCteIds = _includeFromCteIds.Distinct().ToList();
                if (_includeFromCteIds.Count > 0)
                {
                    return _includeFromCteIds;
                }
            }

            return [mainSelectCte];
        }

        internal void AppendLimit(SearchOptions context, string includeCte, string previousCte)
        {
            if (IsIncludesCount(context))
            {
                // A count must not be limited; pass the included resources through unchanged.
                sql.Append("SELECT T1, Sid1, IsMatch, IsPartial FROM ").AppendLine(previousCte);
                return;
            }

            sql.Append("SELECT DISTINCT TOP (")
                .Append(parameters.AddParameter(context.IncludeCount + 1, includeInHash: false))
                .Append(") T1, Sid1, IsMatch, ");

            sql.Append("CASE WHEN count_big(*) over() > ")
                .Append(parameters.AddParameter(context.IncludeCount, true))
                .AppendLine(" THEN 1 ELSE 0 END AS IsPartial ");

            sql.Append("FROM ").AppendLine(previousCte);
            if (!context.IsIncludesOperation)
            {
                // the 'original' include cte is not in the union, but this new layer is instead
                _includeCteIds.Add(includeCte);
            }
            else
            {
                sql.AppendLine("ORDER BY T1 ASC, Sid1 ASC");
            }
        }

        internal void AppendUnionAll(SearchOptions context, string mainSelectCte, bool includeSortValue, bool semanticMatchesRankedInTop)
        {
            if (IsIncludesCount(context))
            {
                // Each union branch excludes matched resources; the include CTEs themselves do not, so :iterate
                // can read them before this exclusion. The final count removes duplicates across branches with DISTINCT.
                for (var index = 0; index < _includeCteIds.Count; index++)
                {
                    var includeCte = _includeCteIds[index];
                    if (index > 0)
                    {
                        sql.AppendLine("UNION ALL");
                    }

                    sql.Append("SELECT T1, Sid1, IsMatch, IsPartial FROM ").Append(includeCte)
                        .Append(" WHERE NOT EXISTS (SELECT * FROM ").Append(mainSelectCte)
                        .Append(" WHERE ").Append(mainSelectCte).Append(".Sid1 = ").Append(includeCte).Append(".Sid1")
                        .Append(" AND ").Append(mainSelectCte).Append(".T1 = ").Append(includeCte).AppendLine(".T1)");
                }

                return;
            }

            sql.Append("SELECT T1, Sid1, IsMatch, IsPartial ");

            if (includeSortValue)
            {
                sql.Append(", SortValue");
            }

            if (semanticMatchesRankedInTop)
            {
                sql.Append(", ").Append(SemanticSearchSqlWriter.DistanceColumnName);
            }

            sql.AppendLine();

            // Excluding a cte for matched resources for $includes operation.
            var rootCte = mainSelectCte;
            var skip = 0;
            if (context.IsIncludesOperation)
            {
                rootCte = _includeCteIds.FirstOrDefault();
                skip = rootCte == null ? 0 : 1;
            }

            sql.Append("FROM ").AppendLine(rootCte);

            foreach (var includeCte in _includeCteIds.Skip(skip))
            {
                sql.AppendLine("UNION ALL");
                sql.Append("SELECT T1, Sid1, IsMatch, IsPartial");
                if (includeSortValue)
                {
                    sql.Append(", NULL as SortValue ");
                }

                if (semanticMatchesRankedInTop)
                {
                    // Included resources are not semantic matches and have no score.
                    sql.Append(", NULL AS ").Append(SemanticSearchSqlWriter.DistanceColumnName);
                }

                sql.AppendLine();

                // Matched results should be excluded from included CTEs
                sql.Append("FROM ").Append(includeCte)
                    .Append(" WHERE NOT EXISTS (SELECT * FROM ").Append(mainSelectCte)
                    .Append(" WHERE ").Append(mainSelectCte).Append(".Sid1 = ").Append(includeCte).Append(".Sid1")
                    .Append(" AND ").Append(mainSelectCte).Append(".T1 = ").Append(includeCte).AppendLine(".T1)");
            }
        }

        private void AddIncludeLimitCte(string resourceType, string cte)
        {
            if (!_includeLimitCtesByResourceType.TryGetValue(resourceType, out var ctes))
            {
                ctes = [];
                _includeLimitCtesByResourceType.Add(resourceType, ctes);
            }

            if (!ctes.Contains(cte))
            {
                ctes.Add(cte);
            }
        }
    }
}
