// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Schema.Model;
using static Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.CteRegistry;
using Expression = Microsoft.Health.Fhir.Core.Features.Search.Expressions.Expression;
using SortOrder = Microsoft.Health.Fhir.Core.Features.Search.SortOrder;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators
{
    /// <summary>
    /// Writes the statement-level SQL around the CTE bodies that <see cref="SqlQueryGenerator"/> visits: the @FilteredData table that
    /// carries the matches into the include statement, the include result assembly, the final SELECT, the parameter hash and
    /// query-shape marks, the OPTION clauses, the joins and filters shared by CTE bodies, and every SMART authorization predicate.
    /// </summary>
    internal sealed class SearchStatementWriter
    {
        internal const string JoinShift = "     ";
        internal const string ReferenceSourceAlias = "refSource";
        internal const string ReferenceTargetAlias = "refTarget";
        private const string ResourceAlias = "r";
        private const string OrderAlias = "t";

        private static readonly (string Name, string Type)[] _filteredDataColumns =
            [("T1", "smallint"), ("Sid1", "bigint"), ("IsMatch", "bit"), ("IsPartial", "bit"), ("Row", "int")];

        private readonly IndentedStringBuilder _sb;
        private readonly HashingSqlQueryParameterManager _parameters;
        private readonly ISqlServerFhirModel _model;
        private readonly SchemaInformation _schemaInfo;
        private readonly CteRegistry _ctes;
        private readonly bool _reuseQueryPlans;
        private readonly bool _isAsyncOperation;
        private readonly bool _enableChainSourceDeduplication;
        private readonly List<(int position, bool insideHash)> _queryShapePositions = [];
        private bool _hasIdentifier;
        private int _searchParamCount;

        public SearchStatementWriter(
            IndentedStringBuilder sb,
            HashingSqlQueryParameterManager parameters,
            ISqlServerFhirModel model,
            SchemaInformation schemaInfo,
            CteRegistry ctes,
            bool reuseQueryPlans,
            bool isAsyncOperation,
            bool enableChainSourceDeduplication)
        {
            _sb = EnsureArg.IsNotNull(sb, nameof(sb));
            _parameters = EnsureArg.IsNotNull(parameters, nameof(parameters));
            _model = EnsureArg.IsNotNull(model, nameof(model));
            _schemaInfo = EnsureArg.IsNotNull(schemaInfo, nameof(schemaInfo));
            _ctes = EnsureArg.IsNotNull(ctes, nameof(ctes));
            _reuseQueryPlans = reuseQueryPlans;
            _isAsyncOperation = isAsyncOperation;
            _enableChainSourceDeduplication = enableChainSourceDeduplication;
        }

        public HashSet<short> SearchParamIds { get; } = new();

        /// <summary>
        /// A count over an $includes operation counts the distinct included resources of the whole original search.
        /// It ignores the includes continuation token (match page, include cursor, page sizes), the limits and the sort.
        /// </summary>
        public static bool IsIncludesCount(SearchOptions context) => context.CountOnly && context.IsIncludesOperation;

        public static bool IsPrimaryKeySort(SearchOptions searchOptions) =>
            searchOptions.Sort.All(s => s.searchParameterInfo.Name is SearchParameterNames.ResourceType or SearchParameterNames.LastUpdated);

        public SearchParameterQueryGeneratorContext PredicateContext(string tableAlias = null) =>
            new(_sb, _parameters, _model, _schemaInfo, isAsyncOperation: _isAsyncOperation, tableAlias);

        /// <summary>Counts a filter predicate towards the statistics that decide OPTIMIZE FOR UNKNOWN.</summary>
        public void RecordFilterPredicate(Expression predicate)
        {
            if (predicate is SearchParameterExpression searchParameterExpression)
            {
                _searchParamCount++;
                if (searchParameterExpression.Parameter.Name == KnownQueryParameterNames.Identifier)
                {
                    _hasIdentifier = true;
                }
            }
        }

        /// <summary>Declares the table that carries the search's matches into the include statement. <see cref="PersistMatches"/> fills the same columns.</summary>
        /// <param name="sortValue">The type of the SortValue column, or null when the search does not carry a sort value.</param>
        public void DeclareFilteredData(SqlMetaData sortValue)
        {
            _sb.Append("DECLARE @FilteredData AS TABLE (").Append(string.Join(", ", _filteredDataColumns.Select(column => column.Name + " " + column.Type)));
            if (sortValue != null)
            {
                _sb.Append($", SortValue {sortValue.SqlDbType.ToString().ToLowerInvariant()}");
                if (sortValue.SqlDbType != SqlDbType.DateTime2 && sortValue.SqlDbType != SqlDbType.DateTime) // we support only date time and short string
                {
                    _sb.Append($"({sortValue.MaxLength})");
                }
            }

            _sb.AppendLine(")");
        }

        /// <summary>
        /// Ends the search statement by persisting its matches into @FilteredData, then opens the include statement over them.
        /// The include statement cannot reference the search statement's CTEs, so a SMART scope union is replayed into it first.
        /// </summary>
        public void PersistMatches(bool withSortValue, Action replaySmartScope)
        {
            _ctes.EndBatch();
            AppendParametersHash(hasCtes: true); // hash is required in upper SQL
            _sb.AppendLine($"INSERT INTO @FilteredData SELECT {string.Join(", ", _filteredDataColumns.Select(column => column.Name))}{(withSortValue ? ", SortValue " : " ")}FROM {_ctes.Current.Name}");

            bool replaysSmartScope = _ctes.SmartScopeResult != null;
            AppendOptionClause(hasIncludes: true, recompile: replaysSmartScope);
            if (replaysSmartScope)
            {
                _ctes.ReplaySmartScope(replaySmartScope);
            }

            _ctes.AppendFilteredDataAlias(withSortValue ? CteColumnSet.MatchRowAndSortValue : CteColumnSet.MatchRow);
        }

        /// <summary>Marks the parameters added since <paramref name="parametersBefore"/> as SMART scope parameters, which alone hash the include statement.</summary>
        public void MarkSmartScopeParameters(IReadOnlyCollection<SqlParameter> parametersBefore)
        {
            foreach (var param in _parameters.ParametersToHash.Except(parametersBefore))
            {
                _parameters.MarkAsSmartScopeParameter(param);
            }
        }

        /// <summary>Writes the statement that returns the search results: a count, or the matched and included resources in page order.</summary>
        public void AppendFinalSelect(SqlRootExpression root, SearchOptions context, bool matchesPersisted, bool hasIncludes, bool isSortValueNeeded)
        {
            bool hasCtes = root.SearchParamTableExpressions.Count > 0;
            bool hasParametersHash = false;
            if (!matchesPersisted)
            {
                hasParametersHash = AppendParametersHash(hasCtes); // for include and rev-include we already added hash for all filtering conditions to the filter query
            }
            else if (_ctes.SmartScopeResult != null)
            {
                hasParametersHash = AppendParametersHash(hasCtes, smartScopeOnly: true); // for include and rev-include with smart v2 scopes with search parameters add the hash
            }
            else
            {
                _queryShapePositions.Add((_sb.Length, false));
            }

            _sb.Append("SELECT ");
            if (!hasParametersHash && !hasCtes)
            {
                _queryShapePositions.Add((_sb.Length, false));
            }

            if (context.CountOnly && hasCtes)
            {
                // The last CTE has all the surrogate IDs that match the results, so there is no need to join with the Resource table.
                // The $includes count is over distinct (ResourceTypeId, ResourceSurrogateId) pairs, which a single
                // count_big(DISTINCT ...) cannot express, so the distinct set is computed in a derived table.
                if (IsIncludesCount(context))
                {
                    _sb.AppendLine("count_big(*)");
                    _sb.Append("FROM (SELECT DISTINCT T1, Sid1 FROM ").Append(_ctes.Current.Name).AppendLine(") AS IncludedResources");
                }
                else
                {
                    _sb.AppendLine("count_big(DISTINCT Sid1)");
                    _sb.Append("FROM ").AppendLine(_ctes.Current.Name);
                }

                return;
            }

            if (context.CountOnly)
            {
                _sb.AppendLine("count_big(*)");
            }
            else
            {
                AppendResourceColumns(context, hasCtes, withSortValue: isSortValueNeeded && !context.IsIncludesOperation);
            }

            AppendFromResource(root, context, hasCtes);

            if (!context.CountOnly)
            {
                AppendResultOrder(context, hasIncludes, bySortValue: isSortValueNeeded && !context.IsIncludesOperation);
            }
        }

        public string AnnotateQueryShape(string queryText, string normalizedQueryShape)
        {
            if (string.IsNullOrEmpty(normalizedQueryShape))
            {
                return queryText;
            }

            // SqlCommandSimplifier skips CTE queries; its plain-query edits follow these SELECT/hash positions.
            var annotated = new StringBuilder(queryText);
            for (int i = _queryShapePositions.Count - 1; i >= 0; i--)
            {
                var (position, insideHash) = _queryShapePositions[i];
                annotated.Insert(position, insideHash ? $" fhir={normalizedQueryShape}" : $"/* fhir={normalizedQueryShape} */ ");
            }

            return annotated.ToString();
        }

        /// <summary>Caps an include at the include count and flags a truncated include as partial.</summary>
        public void AppendIncludeLimit(SearchOptions context)
        {
            if (IsIncludesCount(context))
            {
                // A count must not be limited; pass the included resources through unchanged.
                _sb.Append("SELECT T1, Sid1, IsMatch, IsPartial FROM ").AppendLine(_ctes.Current.Id.Previous.Name);
                return;
            }

            _sb.Append("SELECT DISTINCT TOP (")
                .Append(_parameters.AddParameter(context.IncludeCount + 1, includeInHash: false))
                .Append(") T1, Sid1, IsMatch, ");

            _sb.Append("CASE WHEN count_big(*) over() > ")
                .Append(_parameters.AddParameter(context.IncludeCount, true))
                .AppendLine(" THEN 1 ELSE 0 END AS IsPartial ");

            _sb.Append("FROM ").AppendLine(_ctes.Current.Id.Previous.Name);
            if (!context.IsIncludesOperation)
            {
                // the 'original' include cte is not in the union, but this new layer is instead
                _ctes.AddIncludeResult();
            }
            else
            {
                _sb.AppendLine("ORDER BY T1 ASC, Sid1 ASC");
            }
        }

        /// <summary>Combines the matches and the included resources, which exclude the matches, into one result.</summary>
        public void AppendIncludeUnion(SearchOptions context, bool isSortValueNeeded)
        {
            if (IsIncludesCount(context))
            {
                // Each union branch excludes matched resources; the include CTEs themselves do not, so :iterate
                // can read them before this exclusion. The final count removes duplicates across branches with DISTINCT.
                for (var index = 0; index < _ctes.IncludeResults.Count; index++)
                {
                    var includeCte = _ctes.IncludeResults[index].Name;
                    if (index > 0)
                    {
                        _sb.AppendLine("UNION ALL");
                    }

                    _sb.Append("SELECT T1, Sid1, IsMatch, IsPartial ");
                    AppendFromIncludeCteExcludingMatches(includeCte);
                }

                return;
            }

            // The includes operation does not contain matched resources, so no sort value is needed.
            bool withSortValue = isSortValueNeeded && !context.IsIncludesOperation;

            _sb.Append("SELECT T1, Sid1, IsMatch, IsPartial ");
            if (withSortValue)
            {
                _sb.AppendLine(", SortValue");
            }
            else
            {
                _sb.AppendLine();
            }

            // Excluding a cte for matched resources for $includes operation.
            var rootCte = _ctes.MainSelect?.Name;
            var skip = 0;
            if (context.IsIncludesOperation)
            {
                rootCte = _ctes.IncludeResults.Count > 0 ? _ctes.IncludeResults[0].Name : null;
                skip = rootCte == null ? 0 : 1;
            }

            _sb.Append("FROM ").AppendLine(rootCte);

            foreach (var includeCte in _ctes.IncludeResults.Skip(skip).Select(id => id.Name))
            {
                _sb.AppendLine("UNION ALL");
                _sb.Append("SELECT T1, Sid1, IsMatch, IsPartial");
                if (withSortValue)
                {
                    _sb.AppendLine(", NULL as SortValue ");
                }
                else
                {
                    _sb.AppendLine();
                }

                AppendFromIncludeCteExcludingMatches(includeCte);
            }
        }

        /// <summary>Unions the legs of a UNION ALL expression into one aggregate CTE.</summary>
        public void AppendUnionAllAggregateCte(List<CteId> legs, CteRole role)
        {
            _ctes.Open(role, members: legs);
            for (var index = 0; index < legs.Count; index++)
            {
                using (_sb.Indent())
                {
                    _sb.Append("SELECT * FROM ").Append(legs[index].Name);

                    if (index < legs.Count - 1)
                    {
                        _sb.AppendLine();
                        _sb.Append("UNION ALL ");
                    }
                }
            }

            _sb.AppendLine();
            _ctes.Close();
        }

        /// <summary>Intersects the current union aggregate with <paramref name="previousUnion"/> in a new CTE.</summary>
        public void AppendJoinWithPreviousUnionAggregate(CteId previousUnion)
        {
            var prevUnionAggregateTableName = previousUnion.Name;
            var currentUnionAggregateTableName = _ctes.Current.Name;

            _ctes.Open(CteRole.UnionJoin);
            _ctes.Project(CteColumnSet.Sid);

            using (_sb.Indent())
            {
                _sb.Append("SELECT ").Append(prevUnionAggregateTableName + ".T1, ").Append(prevUnionAggregateTableName + ".Sid1")
                .AppendLine()
                .Append("FROM ").Append(prevUnionAggregateTableName)
                .AppendLine()
                .Append(JoinShift).Append("JOIN ").Append(currentUnionAggregateTableName)
                .Append(" ON ").Append(prevUnionAggregateTableName + ".T1").Append(" = ").Append(currentUnionAggregateTableName + ".T1")
                .Append(" AND ").Append(prevUnionAggregateTableName + ".Sid1").Append(" = ").Append(currentUnionAggregateTableName + ".Sid1")
                .AppendLine();
            }

            _ctes.Close();
        }

        /// <summary>Selects the rows of <paramref name="table"/> as the chain target T2/Sid2 of the restricting predecessor's T1/Sid1.</summary>
        public void AppendSelectAsChainTargetJoinedTo(Table table, bool joinOnChainTarget)
        {
            _ctes.BindToPredecessor(joinOnChainTarget);
            _ctes.Project(CteColumnSet.SidAndChainTarget);
            _sb.Append("SELECT T1, Sid1, ")
                .Append(VLatest.Resource.ResourceTypeId, null).Append(" AS T2, ")
                .Append(VLatest.Resource.ResourceSurrogateId, null).AppendLine(" AS Sid2")
                .Append("FROM ").AppendLine(table)
                .Append(JoinShift).Append("JOIN ").Append(_ctes.RestrictingPredecessorOfCurrent.Name)
                .Append(" ON ").Append(VLatest.Resource.ResourceTypeId, null).Append(" = ").Append(joinOnChainTarget ? "T2" : "T1")
                .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, null).Append(" = ").AppendLine(joinOnChainTarget ? "Sid2" : "Sid1");
        }

        public void AppendJoinOnSource(CteId cte, string tableAlias = null)
        {
            _sb.Append(JoinShift).Append("JOIN ").Append(cte.Name)
                .Append(" ON ").Append(VLatest.Resource.ResourceTypeId, tableAlias).Append(" = ").Append(cte.Name).Append(".T1")
                .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, tableAlias).Append(" = ").Append(cte.Name).AppendLine(".Sid1");
        }

        public void AppendIntersectionWithPredecessor(IndentedStringBuilder.DelimitedScope delimited, SearchParamTableExpression searchParamTableExpression, string tableAlias = null)
        {
            if (_ctes.Current.RestrictingPredecessor is CteId predecessor)
            {
                delimited.BeginDelimitedElement();

                bool intersectWithFirst = IntersectsWithSource(searchParamTableExpression);

                _sb.Append("EXISTS (SELECT * FROM ").Append(predecessor.Name)
                    .Append(" WHERE ").Append(VLatest.Resource.ResourceTypeId, tableAlias).Append(" = ").Append(intersectWithFirst ? "T1" : "T2")
                    .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, tableAlias).Append(" = ").Append(intersectWithFirst ? "Sid1" : "Sid2")
                    .Append(')');
            }
        }

        public void AppendIntersectionWithPredecessorUsingInnerJoin(SearchParamTableExpression searchParamTableExpression, string tableAlias = null)
        {
            if (_ctes.Current.RestrictingPredecessor is CteId predecessor)
            {
                bool intersectWithFirst = IntersectsWithSource(searchParamTableExpression);

                // To simplify query plan generation, if we are intersecting with the Reference search param table, we will use an inner join
                // rather than an EXISTS clause.  We have see that this significanlty reduces the query plan generation time for
                // complex queries
                _sb.Append(JoinShift).Append("JOIN ");
                bool restartsChain = searchParamTableExpression.Kind == SearchParamTableExpressionKind.Chain && searchParamTableExpression.ChainLevel == 1;
                bool filtersChainSources = searchParamTableExpression.ChainLevel == 0 && _ctes[predecessor].ExposesChainTarget;
                if (_enableChainSourceDeduplication && (restartsChain || filtersChainSources))
                {
                    // Independent chains and root-level filters intersect on source existence, not on a chain's target.
                    // Project unique source keys so the predecessor's matching references cannot multiply this table.
                    _sb.Append("(SELECT DISTINCT T1, Sid1 FROM ").Append(predecessor.Name).Append(") predecessor");
                }
                else
                {
                    _sb.Append(predecessor.Name);
                }

                _sb.Append(" ON ").Append(VLatest.Resource.ResourceTypeId, tableAlias).Append(" = ").Append(intersectWithFirst ? "T1" : "T2")
                    .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, tableAlias).Append(" = ").Append(intersectWithFirst ? "Sid1" : "Sid2")
                    .AppendLine();
            }
        }

        public void AppendDeletedClause(in IndentedStringBuilder.DelimitedScope delimited, ResourceVersionType resourceVersionType, string tableAlias = null)
        {
            if (resourceVersionType.HasFlag(ResourceVersionType.Latest) && !resourceVersionType.HasFlag(ResourceVersionType.SoftDeleted))
            {
                delimited.BeginDelimitedElement();
                _sb.Append(VLatest.Resource.IsDeleted, tableAlias).Append(" = 0 ");
            }
            else if (resourceVersionType.HasFlag(ResourceVersionType.SoftDeleted) && !resourceVersionType.HasFlag(ResourceVersionType.Latest))
            {
                delimited.BeginDelimitedElement();
                _sb.Append(VLatest.Resource.IsDeleted, tableAlias).Append(" = 1 ");
            }
        }

        public void AppendHistoryClause(in IndentedStringBuilder.DelimitedScope delimited, ResourceVersionType resourceVersionType, SearchParamTableExpression expression = null, string tableAlias = null, string specialCaseTableName = null)
        {
            if (expression != null &&
                expression.QueryGenerator.Table.TableName.EndsWith("SearchParam", StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(specialCaseTableName) ||
                 expression.QueryGenerator.Table.TableName.Equals(specialCaseTableName, StringComparison.OrdinalIgnoreCase)))
            {
                // History clause is not applicable for search param tables except for the special case table like Resource in case of Compartment search
                return;
            }

            if (resourceVersionType.HasFlag(ResourceVersionType.Latest) && !resourceVersionType.HasFlag(ResourceVersionType.History))
            {
                delimited.BeginDelimitedElement();
                _sb.Append(VLatest.Resource.IsHistory, tableAlias).Append(" = 0 ");
            }
            else if (resourceVersionType.HasFlag(ResourceVersionType.History) && !resourceVersionType.HasFlag(ResourceVersionType.Latest))
            {
                delimited.BeginDelimitedElement();
                _sb.Append(VLatest.Resource.IsHistory, tableAlias).Append(" = 1 ");
            }
        }

        public void AppendMinOrMax(in IndentedStringBuilder.DelimitedScope delimited, SearchOptions context)
        {
            if (_schemaInfo.Current < SchemaVersionConstants.AddMinMaxForDateAndStringSearchParamVersion)
            {
                return;
            }

            delimited.BeginDelimitedElement();
            if (context.Sort[0].sortOrder == SortOrder.Ascending)
            {
                _sb.Append(VLatest.StringSearchParam.IsMin, tableAlias: null).Append(" = 1");
            }
            else if (context.Sort[0].sortOrder == SortOrder.Descending)
            {
                _sb.Append(VLatest.StringSearchParam.IsMax, tableAlias: null).Append(" = 1");
            }
        }

        /// <summary>Restricts the resource types an include returns to the types the request's SMART scopes allow.</summary>
        public void AppendAllowedResourceTypesByScopeFilter(in IndentedStringBuilder.DelimitedScope delimited, IncludeExpression includeExpression)
        {
            // If the list contains "All", then we don't add a filter
            // Smart V2 with SP has a special handling for references resources
            if (_ctes.SmartScopeResult != null ||
                includeExpression.AllowedResourceTypesByScope == null ||
                includeExpression.AllowedResourceTypesByScope.Contains(KnownResourceTypes.All))
            {
                return;
            }

            // Restrict the reference resource types that are returned to the allowed types by scope
            // For revinclude that would be ReferenceSearchParam.ResourceTypeId (Resource type that referes the target)
            // For include that would be ReferenceSearchParam.ReferenceResourceTypeId (Resource type that is refered by the source)
            // Example: /Patient?_revinclude=*:* and scope Patient/Patient and Patient/Encounter
            // In this case, we need to filter the resources referring Patient by the allowed types by scope
            Column column = includeExpression.Reversed ? VLatest.ReferenceSearchParam.ResourceTypeId : VLatest.ReferenceSearchParam.ReferenceResourceTypeId;
            delimited.BeginDelimitedElement().Append(column, ReferenceSourceAlias)
                .Append(" IN (")
                .Append(string.Join(", ", includeExpression.AllowedResourceTypesByScope.Select(x => _parameters.AddParameter(column, _model.GetResourceTypeId(x), true))))
                .Append(")");
        }

        /// <summary>Restricts an included resource to the resources that the SMART v2 scope union with search parameters admits.</summary>
        public void AppendSmartScopeFilter(in IndentedStringBuilder.DelimitedScope delimited, IncludeExpression includeExpression)
        {
            if (includeExpression.AllowedResourceTypesByScope == null || _ctes.SmartScopeResult is not CteId smartScope)
            {
                return;
            }

            var scopeForSmartV2 = delimited.BeginDelimitedElement()
                .Append("EXISTS (SELECT * FROM ").Append(smartScope.Name).Append(" WHERE ");
            if (!includeExpression.Reversed)
            {
                scopeForSmartV2.Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, ReferenceSourceAlias).Append(" = T1 AND ")
                    .Append(VLatest.Resource.ResourceSurrogateId, ReferenceTargetAlias).Append(" = Sid1)");
            }
            else
            {
                scopeForSmartV2.Append(VLatest.ReferenceSearchParam.ResourceTypeId, ReferenceSourceAlias).Append(" = T1 AND ")
                    .Append(VLatest.ReferenceSearchParam.ResourceSurrogateId, ReferenceSourceAlias).Append(" = Sid1)");
            }
        }

        /// <summary>
        /// Authorizes the resource a traversal introduces: the reference source of a reversed traversal (_revinclude, _has),
        /// otherwise the reference target (_include, a forward chain). The root compartment filter only restricts the returned
        /// resources, so without this predicate the traversed resource would be read across every compartment.
        /// </summary>
        public void AppendSmartAuthFilter(in IndentedStringBuilder.DelimitedScope delimited, SmartAuthRequirement requirement, bool reversed)
        {
            if (requirement.Membership == null)
            {
                return;
            }

            AppendSmartCompartmentCandidatePredicate(
                delimited.BeginDelimitedElement(),
                requirement.Membership,
                reversed ? ReferenceSourceAlias : ReferenceTargetAlias,
                candidateIsResourceTable: !reversed);
        }

        private static bool IntersectsWithSource(SearchParamTableExpression searchParamTableExpression) =>
            (searchParamTableExpression.Kind == SearchParamTableExpressionKind.Chain ? searchParamTableExpression.ChainLevel - 1 : searchParamTableExpression.ChainLevel) == 0;

        private bool AppendParametersHash(bool hasCtes, bool smartScopeOnly = false)
        {
            foreach (var searchParamId in _parameters.SearchParamIds)
            {
                SearchParamIds.Add(searchParamId);
            }

            bool hasParametersHash = _parameters.HasParametersToHash && !_reuseQueryPlans;
            if (hasParametersHash) // hash cannot be last comment as it will not be stored in query store
            {
                // Add a hash of (most of the) parameter values as a comment.
                // We do this to avoid re-using query plans unless two queries have
                // the same parameter values. We currently exclude from the hash parameters
                // that are related to TOP clauses or continuation tokens.
                // We can exclude more in the future.

                _sb.Append(SqlQueryGenerator.ParametersHashStart);
                if (smartScopeOnly)
                {
                    _parameters.AppendSmartScopeHash(_sb);
                    _parameters.AppendSmartScopeParameterNames(_sb);
                }
                else
                {
                    _parameters.AppendHash(_sb);
                    _parameters.AppendHashedParameterNames(_sb);
                }

                _queryShapePositions.Add((_sb.Length, true));
                _sb.Append(SqlQueryGenerator.ParametersHashEnd);
            }
            else if (hasCtes)
            {
                _queryShapePositions.Add((_sb.Length, false));
            }

            _sb.AppendLine(); // do not include EOL into parameters hash line to get same behavior on Windows and Linux
            return hasParametersHash;
        }

        // TODO: Remove OPTIMIZE FOR UNKNOWN when code starts using TokenSearchParamHighCard table
        private void AppendOptionClause(bool hasIncludes, bool recompile = false)
        {
            // if we have a complex query more than one SearchParemter, one of the parameters is "identifier", and we have an include
            // then we will tell SQL to ignore the parameter values and base the query plan one the
            // statistics only.  We have seen SQL make poor choices in this instance, so we are making a special case here
            if (hasIncludes && _hasIdentifier && _searchParamCount >= 2)
            {
                _sb.AppendLine("OPTION (OPTIMIZE FOR UNKNOWN)");
            }

            if (recompile)
            {
                _sb.AppendLine("OPTION (RECOMPILE)");
            }
        }

        private void AppendResourceColumns(SearchOptions context, bool hasCtes, bool withSortValue)
        {
            // When there are no SearchParamTableExpressions, we need TOP on the outer SELECT (after ORDER BY)
            // to ensure pagination works correctly. Previously TOP was in the inner subquery without ORDER BY,
            // causing SQL Server to return arbitrary rows before the outer ORDER BY reordered them.
            // Fix for pagination bug introduced in commit 6dd540c7d.
            if (!hasCtes)
            {
                _sb.Append("TOP (").Append(_parameters.AddParameter(context.MaxItemCount + 1, includeInHash: false)).Append(") * FROM (");
            }
            else
            {
                _sb.Append("* FROM (");
            }

            // DISTINCT is used since different ctes may return the same resources due to _include and _include:iterate search parameters
            _sb.Append("SELECT DISTINCT ");

            _sb.Append(VLatest.Resource.ResourceTypeId, ResourceAlias).Append(", ")
                .Append(VLatest.Resource.ResourceId, ResourceAlias).Append(", ")
                .Append(VLatest.Resource.Version, ResourceAlias).Append(", ")
                .Append(VLatest.Resource.IsDeleted, ResourceAlias).Append(", ")
                .Append(VLatest.Resource.ResourceSurrogateId, ResourceAlias).Append(", ")
                .Append(VLatest.Resource.RequestMethod, ResourceAlias).Append(", ");

            // If there's a table expression, use the previously selected bit, otherwise everything in the select is considered a match
            _sb.Append(hasCtes ? "CAST(IsMatch AS bit) AS IsMatch, " : "CAST(1 AS bit) AS IsMatch, ");
            _sb.Append(hasCtes ? "CAST(IsPartial AS bit) AS IsPartial, " : "CAST(0 AS bit) AS IsPartial, ");

            _sb.Append(VLatest.Resource.IsRawResourceMetaSet, ResourceAlias).Append(", ");

            if (_schemaInfo.Current >= SchemaVersionConstants.SearchParameterHashSchemaVersion)
            {
                _sb.Append(VLatest.Resource.SearchParamHash, ResourceAlias).Append(", ");
            }

            _sb.Append(VLatest.Resource.RawResource, ResourceAlias);

            if (withSortValue)
            {
                _sb.Append(", ").Append(_ctes.Current.Name).Append(".SortValue");
            }

            _sb.AppendLine();
        }

        private void AppendFromResource(SqlRootExpression root, SearchOptions context, bool hasCtes)
        {
            if (!hasCtes &&
                !context.ResourceVersionTypes.HasFlag(ResourceVersionType.History) &&
                !context.ResourceVersionTypes.HasFlag(ResourceVersionType.SoftDeleted) &&
                root.ResourceTableExpressions.Any(e => e.AcceptVisitor(ExpressionContainsParameterVisitor.Instance, SearchParameterNames.ResourceType)) &&
                !root.ResourceTableExpressions.Any(e => e.AcceptVisitor(ExpressionContainsParameterVisitor.Instance, SearchParameterNames.Id)))
            {
                _sb.Append("FROM ").Append(VLatest.Resource).Append(" ").Append(ResourceAlias);

                // If this is a simple search over a resource type (like GET /Observation)
                // make sure the optimizer does not decide to do a scan on the clustered index, since we have an index specifically for this common case
                _sb.Append(" WITH (INDEX(").Append(VLatest.Resource.IX_Resource_ResourceTypeId_ResourceSurrgateId).AppendLine("))");
            }
            else
            {
                _sb.Append("FROM ").Append(VLatest.Resource).Append(" ").AppendLine(ResourceAlias);
            }

            if (hasCtes)
            {
                AppendJoinOnSource(_ctes.Current.Id, ResourceAlias);
            }

            using (var delimitedClause = _sb.BeginDelimitedWhereClause())
            {
                foreach (var denormalizedPredicate in root.ResourceTableExpressions)
                {
                    delimitedClause.BeginDelimitedElement();
                    denormalizedPredicate.AcceptVisitor(ResourceTableSearchParameterQueryGenerator.Instance, PredicateContext());
                }

                AppendHistoryClause(delimitedClause, context.ResourceVersionTypes);

                AppendDeletedClause(delimitedClause, context.ResourceVersionTypes);
            }
        }

        private void AppendResultOrder(SearchOptions context, bool hasIncludes, bool bySortValue)
        {
            _sb.Append(") AS ").Append(OrderAlias).Append(" ORDER BY ");

            if (hasIncludes)
            {
                // ensure the matches appear before includes
                _sb.Append("IsMatch DESC, ");
            }

            if (IsPrimaryKeySort(context))
            {
                _sb.AppendDelimited(", ", context.Sort, (sb, sort) =>
                {
                    Column column = sort.searchParameterInfo.Name switch
                    {
                        SearchParameterNames.ResourceType => VLatest.Resource.ResourceTypeId,
                        SearchParameterNames.LastUpdated => VLatest.Resource.ResourceSurrogateId,
                        _ => throw new InvalidOperationException($"Unexpected sort parameter {sort.searchParameterInfo.Name}"),
                    };

                    if (hasIncludes)
                    {
                        // when includes are present, we want to ensure that only matches sorted by the sort field
                        sb.Append("(CASE WHEN IsMatch = 1 THEN ");
                        sb.Append(column, OrderAlias);
                        sb.Append(" ELSE NULL END) ");
                    }
                    else
                    {
                        sb.Append(column, OrderAlias).Append(" ");
                    }

                    sb.Append(sort.sortOrder == SortOrder.Ascending ? "ASC" : "DESC");
                });

                if (hasIncludes)
                {
                    _sb.Append(", (CASE WHEN IsMatch = 0 THEN ").Append(VLatest.Resource.ResourceTypeId, OrderAlias).Append(" ELSE NULL END) ASC, ");
                    _sb.Append("(CASE WHEN IsMatch = 0 THEN ").Append(VLatest.Resource.ResourceSurrogateId, OrderAlias).Append(" ELSE NULL END) ASC ");
                }

                _sb.AppendLine();
            }
            else if (bySortValue)
            {
                if (hasIncludes)
                {
                    _sb.Append("(CASE WHEN IsMatch = 1 THEN ").Append(OrderAlias).Append(".SortValue ELSE NULL END) ");
                }
                else
                {
                    _sb.Append(OrderAlias).Append(".SortValue ");
                }

                _sb.Append(context.Sort[0].sortOrder == SortOrder.Ascending ? "ASC" : "DESC").Append(", ")
                    .Append(VLatest.Resource.ResourceTypeId, OrderAlias).Append(" ASC, ")
                    .Append(VLatest.Resource.ResourceSurrogateId, OrderAlias).AppendLine(" ASC ");
            }
            else
            {
                _sb.Append(VLatest.Resource.ResourceTypeId, OrderAlias).Append(" ASC, ")
                    .Append(VLatest.Resource.ResourceSurrogateId, OrderAlias).AppendLine(" ASC ");
            }

            AppendOptionClause(hasIncludes);
        }

        // Matched results should be excluded from included CTEs
        private void AppendFromIncludeCteExcludingMatches(string includeCte)
        {
            var mainSelect = _ctes.MainSelect?.Name;
            _sb.Append("FROM ").Append(includeCte)
                .Append(" WHERE NOT EXISTS (SELECT * FROM ").Append(mainSelect)
                .Append(" WHERE ").Append(mainSelect).Append(".Sid1 = ").Append(includeCte).Append(".Sid1")
                .Append(" AND ").Append(mainSelect).Append(".T1 = ").Append(includeCte).AppendLine(".T1)");
        }

        private void AppendSmartCompartmentCandidatePredicate(
            IndentedStringBuilder scope,
            SmartCompartmentMembershipContext membership,
            string candidateTableAlias,
            bool candidateIsResourceTable)
        {
            const string membershipAlias = "smartCompartmentMembership";
            const string rootAlias = "smartCompartmentRoot";

            var candidateResourceTypeId = candidateIsResourceTable
                ? VLatest.Resource.ResourceTypeId
                : VLatest.ReferenceSearchParam.ResourceTypeId;
            var candidateResourceSurrogateId = candidateIsResourceTable
                ? VLatest.Resource.ResourceSurrogateId
                : VLatest.ReferenceSearchParam.ResourceSurrogateId;

            object compartmentResourceTypeId = _parameters.AddParameter(
                VLatest.Resource.ResourceTypeId,
                _model.GetResourceTypeId(membership.CompartmentResourceType),
                true);
            object compartmentResourceId = _parameters.AddParameter(
                VLatest.Resource.ResourceId,
                membership.CompartmentResourceId,
                true);

            scope.Append("(")
                .Append("(")
                .Append(candidateResourceTypeId, candidateTableAlias)
                .Append(" = ")
                .Append(compartmentResourceTypeId)
                .Append(" AND ");

            if (candidateIsResourceTable)
            {
                scope.Append(VLatest.Resource.ResourceId, candidateTableAlias)
                    .Append(" = ")
                    .Append(compartmentResourceId);
            }
            else
            {
                scope.Append("EXISTS (SELECT 1 FROM ")
                    .Append(VLatest.Resource)
                    .Append(' ')
                    .Append(rootAlias)
                    .Append(" WHERE ")
                    .Append(VLatest.Resource.ResourceTypeId, rootAlias)
                    .Append(" = ")
                    .Append(candidateResourceTypeId, candidateTableAlias)
                    .Append(" AND ")
                    .Append(VLatest.Resource.ResourceSurrogateId, rootAlias)
                    .Append(" = ")
                    .Append(candidateResourceSurrogateId, candidateTableAlias)
                    .Append(" AND ")
                    .Append(VLatest.Resource.ResourceId, rootAlias)
                    .Append(" = ")
                    .Append(compartmentResourceId)
                    .Append(")");
            }

            scope.Append(")");

            if (!membership.SharedResourceTypes.IsDefaultOrEmpty)
            {
                scope.Append(" OR ")
                    .Append(candidateResourceTypeId, candidateTableAlias)
                    .Append(" IN (")
                    .Append(string.Join(
                        ", ",
                        membership.SharedResourceTypes.Select(resourceType => _parameters.AddParameter(
                            VLatest.Resource.ResourceTypeId,
                            _model.GetResourceTypeId(resourceType),
                            true))))
                    .Append(")");
            }

            if (!membership.MembershipRules.IsDefaultOrEmpty)
            {
                scope.Append(" OR EXISTS (SELECT 1 FROM ")
                    .Append(VLatest.ReferenceSearchParam)
                    .Append(' ')
                    .Append(membershipAlias)
                    .Append(" WHERE ")
                    .Append(VLatest.ReferenceSearchParam.ResourceTypeId, membershipAlias)
                    .Append(" = ")
                    .Append(candidateResourceTypeId, candidateTableAlias)
                    .Append(" AND ")
                    .Append(VLatest.ReferenceSearchParam.ResourceSurrogateId, membershipAlias)
                    .Append(" = ")
                    .Append(candidateResourceSurrogateId, candidateTableAlias)
                    .Append(" AND ")
                    .Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, membershipAlias)
                    .Append(" = ")
                    .Append(compartmentResourceTypeId)
                    .Append(" AND ")
                    .Append(VLatest.ReferenceSearchParam.ReferenceResourceId, membershipAlias)
                    .Append(" = ")
                    .Append(compartmentResourceId)
                    .Append(" AND ")
                    .Append(VLatest.ReferenceSearchParam.BaseUri, membershipAlias)
                    .Append(" IS NULL AND (");

                for (int ruleIndex = 0; ruleIndex < membership.MembershipRules.Length; ruleIndex++)
                {
                    SmartCompartmentMembershipRule rule = membership.MembershipRules[ruleIndex];
                    if (ruleIndex > 0)
                    {
                        scope.Append(" OR ");
                    }

                    scope.Append("(")
                        .Append(VLatest.ReferenceSearchParam.ResourceTypeId, membershipAlias)
                        .Append(" = ")
                        .Append(_parameters.AddParameter(
                            VLatest.ReferenceSearchParam.ResourceTypeId,
                            _model.GetResourceTypeId(rule.ResourceType),
                            true))
                        .Append(" AND ")
                        .Append(VLatest.ReferenceSearchParam.SearchParamId, membershipAlias)
                        .Append(" IN (")
                        .Append(string.Join(
                            ", ",
                            rule.SearchParameterUrls.Select(url => _parameters.AddParameter(
                                VLatest.ReferenceSearchParam.SearchParamId,
                                _model.GetSearchParamId(url),
                                true))))
                        .Append("))");
                }

                scope.Append("))");
            }

            if (!membership.ConditionalRules.IsDefaultOrEmpty)
            {
                // Conditional-visibility legs (for example the SMART Device limits). Each rule authorizes a candidate
                // of a given resource type that either references the compartment root (own device) or has no
                // reference at all (unassigned device). Candidates that satisfy neither (for example a device
                // assigned to a different patient) are excluded, closing the _include/_revinclude and chained/_has leaks. This loop is
                // generic: the rules are data supplied by SmartCompartmentSearchRewriter.GetConditionalCompartmentRules,
                // so no resource-type-specific logic lives here.
                for (int conditionalIndex = 0; conditionalIndex < membership.ConditionalRules.Length; conditionalIndex++)
                {
                    SmartCompartmentConditionalMembershipRule rule = membership.ConditionalRules[conditionalIndex];

                    // Defense in depth. Only the two visibilities below authorize anything; anything else (today,
                    // a Never rule used to fail closed when the restriction cannot be enforced) must not widen the
                    // predicate. SmartCompartmentMembershipContextFactory already drops those rules, and this guard
                    // keeps a future visibility value from silently falling into the "EXISTS" branch below.
                    if (rule.Visibility != SmartCompartmentConditionalVisibility.HasNoReference &&
                        rule.Visibility != SmartCompartmentConditionalVisibility.ReferencesCompartmentRoot)
                    {
                        continue;
                    }

                    string conditionalAlias = "smartCompartmentConditional" + conditionalIndex.ToString(CultureInfo.InvariantCulture);

                    object ruleResourceTypeId = _parameters.AddParameter(
                        VLatest.Resource.ResourceTypeId,
                        _model.GetResourceTypeId(rule.ResourceType),
                        true);
                    object ruleSearchParamId = _parameters.AddParameter(
                        VLatest.ReferenceSearchParam.SearchParamId,
                        _model.GetSearchParamId(new Uri(rule.ReferenceSearchParameterUrl)),
                        true);

                    scope.Append(" OR (")
                        .Append(candidateResourceTypeId, candidateTableAlias)
                        .Append(" = ")
                        .Append(ruleResourceTypeId)
                        .Append(" AND ");

                    scope.Append(rule.Visibility == SmartCompartmentConditionalVisibility.HasNoReference ? "NOT EXISTS" : "EXISTS")
                        .Append(" (SELECT 1 FROM ")
                        .Append(VLatest.ReferenceSearchParam)
                        .Append(' ')
                        .Append(conditionalAlias)
                        .Append(" WHERE ")
                        .Append(VLatest.ReferenceSearchParam.ResourceTypeId, conditionalAlias)
                        .Append(" = ")
                        .Append(candidateResourceTypeId, candidateTableAlias)
                        .Append(" AND ")
                        .Append(VLatest.ReferenceSearchParam.ResourceSurrogateId, conditionalAlias)
                        .Append(" = ")
                        .Append(candidateResourceSurrogateId, candidateTableAlias)
                        .Append(" AND ")
                        .Append(VLatest.ReferenceSearchParam.SearchParamId, conditionalAlias)
                        .Append(" = ")
                        .Append(ruleSearchParamId);

                    if (rule.Visibility == SmartCompartmentConditionalVisibility.ReferencesCompartmentRoot)
                    {
                        scope.Append(" AND ")
                            .Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, conditionalAlias)
                            .Append(" = ")
                            .Append(compartmentResourceTypeId)
                            .Append(" AND ")
                            .Append(VLatest.ReferenceSearchParam.ReferenceResourceId, conditionalAlias)
                            .Append(" = ")
                            .Append(compartmentResourceId)
                            .Append(" AND ")
                            .Append(VLatest.ReferenceSearchParam.BaseUri, conditionalAlias)
                            .Append(" IS NULL");
                    }

                    scope.Append("))");
                }
            }

            scope.Append(")");
        }

        /// <summary>
        /// The SMART compartment authorization that every traversal (chain, _has, _include, _revinclude) must apply to the resource it introduces.
        /// It is only obtained through <see cref="For"/>, which refuses a search whose membership context went missing.
        /// </summary>
        internal sealed class SmartAuthRequirement
        {
            private static readonly SmartAuthRequirement _unrestricted = new(null);

            private SmartAuthRequirement(SmartCompartmentMembershipContext membership)
            {
                Membership = membership;
            }

            /// <summary>The compartment a traversed resource must belong to, or null when traversals are unrestricted.</summary>
            public SmartCompartmentMembershipContext Membership { get; }

            public static SmartAuthRequirement For(SqlRootExpression root, SearchOptions context, ILogger logger)
            {
                if (root.SmartCompartmentMembership != null)
                {
                    return new SmartAuthRequirement(root.SmartCompartmentMembership);
                }

                // Fail-closed invariant: when a SMART compartment membership context was attached for this search
                // (see SqlServerSearchService.AttachSmartCompartmentMembership), it must still be present on the
                // root expression that reaches SQL generation. SmartCompartmentMembership is carried outside the
                // visitable expression tree, so a rewrite step that reconstructs SqlRootExpression after the attach
                // would silently drop it — and the include and chain CTEs would be generated without compartment
                // authorization. Refuse to generate that SQL. This cannot affect non-SMART or system-scope
                // searches: IsSmartCompartmentSearch is only set when a membership context was actually attached.
                if (context is SqlSearchOptions { IsSmartCompartmentSearch: true } && root.RequiresSmartCompartmentMembership)
                {
                    logger.LogError("SMART compartment membership context was dropped between AttachSmartCompartmentMembership and SQL generation; refusing to generate _include/_revinclude or chained/_has SQL.");

                    throw new InvalidOperationException(
                        "SMART compartment membership context was dropped before SQL generation; refusing to generate _include/_revinclude or chained/_has SQL without compartment authorization.");
                }

                return _unrestricted;
            }
        }

        /// <summary>
        /// A visitor to determine if there are any references to a search parameter in an expression.
        /// </summary>
        internal sealed class ExpressionContainsParameterVisitor : DefaultExpressionVisitor<string, bool>
        {
            public static readonly ExpressionContainsParameterVisitor Instance = new ExpressionContainsParameterVisitor();

            private ExpressionContainsParameterVisitor()
                : base((acc, curr) => acc || curr)
            {
            }

            public override bool VisitSearchParameter(SearchParameterExpression expression, string context) => string.Equals(expression.Parameter.Code, context, StringComparison.Ordinal);
        }
    }
}
