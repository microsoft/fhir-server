// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Schema.Model;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Schema.Model;
using Microsoft.Health.SqlServer.Features.Storage;
using static Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.CteRegistry;
using static Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SearchStatementWriter;
using Expression = Microsoft.Health.Fhir.Core.Features.Search.Expressions.Expression;
using SortOrder = Microsoft.Health.Fhir.Core.Features.Search.SortOrder;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators
{
    internal class SqlQueryGenerator : DefaultSqlExpressionVisitor<SearchOptions, object>
    {
        // In the case of input search parameter being too complex, there is a possibility of a stack overflow.
        // Stack overflow exceptions cannot be caught in .NET and will abort the process. For that reason, we enforce this stack depth limit.
        private const int _stackOverflowLimiter = 100;
        private int _stackDepth;
        private const int _maxTableExpressionCountLimitForExists = 5;
        internal const string ParametersHashStart = "/* HASH ";
        internal const string ParametersHashEnd = " */";

        private readonly CteRegistry _ctes;
        private readonly SearchStatementWriter _writer;
        private SqlRootExpression _rootExpression;
        private SmartAuthRequirement _smartAuth;
        private readonly bool _previousSqlQueryGeneratorFailure;
        private readonly SearchParamTableExpressionQueryGeneratorFactory _queryGeneratorFactory;
        private readonly ILogger _logger;

        public SqlQueryGenerator(
            IndentedStringBuilder sb,
            HashingSqlQueryParameterManager parameters,
            ISqlServerFhirModel model,
            SchemaInformation schemaInfo,
            SearchParamTableExpressionQueryGeneratorFactory queryGeneratorFactory,
            bool reuseQueryPlans,
            bool isAsyncOperation,
            SqlException sqlException = null,
            bool enableChainSourceDeduplication = false,
            ILogger logger = null)
        {
            EnsureArg.IsNotNull(sb, nameof(sb));
            EnsureArg.IsNotNull(parameters, nameof(parameters));
            EnsureArg.IsNotNull(model, nameof(model));
            EnsureArg.IsNotNull(schemaInfo, nameof(schemaInfo));
            EnsureArg.IsNotNull(queryGeneratorFactory, nameof(queryGeneratorFactory));

            StringBuilder = sb;
            _ctes = new CteRegistry(sb);
            _writer = new SearchStatementWriter(sb, parameters, model, schemaInfo, _ctes, reuseQueryPlans, isAsyncOperation, enableChainSourceDeduplication);
            Parameters = parameters;
            Model = model;
            _queryGeneratorFactory = queryGeneratorFactory;
            _logger = logger ?? NullLogger.Instance;
            _previousSqlQueryGeneratorFailure = sqlException?.Number == SqlErrorCodes.QueryProcessorNoQueryPlan;
        }

        public HashSet<short> SearchParamIds => _writer.SearchParamIds;

        public IndentedStringBuilder StringBuilder { get; }

        public HashingSqlQueryParameterManager Parameters { get; }

        public ISqlServerFhirModel Model { get; }

        private bool HasIncludeExpressions => _rootExpression.SearchParamTableExpressions.Any(t => t.Kind == SearchParamTableExpressionKind.Include);

        public override object VisitSqlRoot(SqlRootExpression expression, SearchOptions context)
        {
            if (context is null)
            {
                throw new ArgumentException($"Argument should be of type {nameof(SearchOptions)}", nameof(context));
            }

            _rootExpression = expression;
            _smartAuth = SmartAuthRequirement.For(expression, context, _logger);

            var visitedInclude = false;
            if (expression.SearchParamTableExpressions.Count > 0)
            {
                if (expression.ResourceTableExpressions.Count > 0)
                {
                    throw new InvalidOperationException("Expected no predicates on the Resource table because of the presence of TableExpressions");
                }

                bool isIncludesCount = IsIncludesCount(context);
                var isSortValueNeeded = IsSortValueNeeded(context);

                // Union expressions must be executed first than all other expressions. The overral idea is that Union All expressions will
                // filter the highest group of records, and the following expressions will be executed on top of this group of records.
                // If include, split SQL into 2 parts: 1st filter and preserve data in filtered data table variable, and 2nd - use persisted data
                if (!isIncludesCount)
                {
                    _writer.DeclareFilteredData(isSortValueNeeded ? GetSortRelatedDetails(context).SortColumnName.Metadata : null);
                }

                bool hasSmartV2UnionExpressionInTheSet = expression.SearchParamTableExpressions.Any(t => t.HasSmartV2UnionExpression());

                // Find number of union expressions
                int numberOfUnionExpressions = expression.SearchParamTableExpressions.GetCountOfUnionAllExpressions();
                UnionExpression smartV2UnionExpression = null;
                foreach (SearchParamTableExpression tableExpression in expression.SearchParamTableExpressions.SortExpressionsByQueryLogic())
                {
                    if (tableExpression.SplitExpressions(out UnionExpression unionExpression, out SearchParamTableExpression allOtherRemainingExpressions))
                    {
                        numberOfUnionExpressions--;
                        if (tableExpression.HasSmartV2UnionExpression())
                        {
                            // Union expressions for smart v2 scopes with search parameters needs to be handled differently
                            _ctes.BeginSmartScope();
                            smartV2UnionExpression = unionExpression;

                            var parametersBeforeSmartScopesAreApplied = Parameters.ParametersToHash;
                            AppendSmartNewSetOfUnionAllTableExpressions(context, unionExpression, false);

                            if (HasIncludeExpressions)
                            {
                                // For include and revinclude searches we need to mark the parameters added during smart scope union as smart scope parameters
                                // As we are going to use these parameters to generate a hash for the include filtered data table
                                _writer.MarkSmartScopeParameters(parametersBeforeSmartScopesAreApplied);
                            }
                        }
                        else
                        {
                            AppendNewSetOfUnionAllTableExpressions(context, unionExpression);
                        }

                        // Keep building the sql the old way when there are other remaining expressions after the union all without smart v2 scopes with search parameters
                        if ((!hasSmartV2UnionExpressionInTheSet && allOtherRemainingExpressions != null) || (hasSmartV2UnionExpressionInTheSet && allOtherRemainingExpressions != null && numberOfUnionExpressions == 0))
                        {
                            AppendNewTableExpression(allOtherRemainingExpressions, context, CteRole.UnionRemainder);
                            _ctes.MarkUnionResult();
                        }
                    }
                    else
                    {
                        // Look for include kind. Before going to include itself, add filtered data persistence.
                        if (!isIncludesCount && !visitedInclude && tableExpression.Kind == SearchParamTableExpressionKind.Include)
                        {
                            _writer.PersistMatches(isSortValueNeeded, () => AppendSmartNewSetOfUnionAllTableExpressions(context, smartV2UnionExpression, true));
                            visitedInclude = true;
                        }

                        AppendNewTableExpression(tableExpression, context);
                    }
                }

                _ctes.EndBatch();
            }

            _writer.AppendFinalSelect(expression, context, matchesPersisted: visitedInclude, HasIncludeExpressions, IsSortValueNeeded(context));

            return null;
        }

        internal string CalculateHashThenAddNormalizedQueryShape(
            string queryText,
            string normalizedQueryShape,
            ISqlQueryHashCalculator queryHashCalculator,
            out string queryHash)
        {
            queryHash = queryHashCalculator.CalculateHash(queryText);
            return _writer.AnnotateQueryShape(queryText, normalizedQueryShape);
        }

        private bool IsInSortMode(SearchOptions context) => context.Sort != null && context.Sort.Count > 0 && _ctes.SortEmitted;

        private List<string> IncludeIterateSourceNames() => _ctes.IncludeIterateSources.Select(id => id.Name).ToList();

        public override object VisitTable(SearchParamTableExpression searchParamTableExpression, SearchOptions context)
        {
            try
            {
                _stackDepth++;
                if (_stackDepth > _stackOverflowLimiter)
                {
                    throw new SearchParameterTooComplexException();
                }

                switch (searchParamTableExpression.Kind)
                {
                    case SearchParamTableExpressionKind.Normal:
                        HandleTableKindNormal(searchParamTableExpression, context);
                        break;

                    case SearchParamTableExpressionKind.Concatenation:
                        StringBuilder.Append("SELECT * FROM ").AppendLine(_ctes.Current.Id.Previous.Name);
                        StringBuilder.AppendLine("UNION ALL");

                        goto case SearchParamTableExpressionKind.Normal;

                    case SearchParamTableExpressionKind.All:
                        HandleTableKindAll(searchParamTableExpression, context);
                        break;

                    case SearchParamTableExpressionKind.NotExists:
                        HandleTableKindNotExists(searchParamTableExpression, context);
                        break;

                    case SearchParamTableExpressionKind.Top:
                        HandleTableKindTop(context);
                        break;

                    case SearchParamTableExpressionKind.Chain:
                        HandleTableKindChain(searchParamTableExpression, context);
                        break;

                    case SearchParamTableExpressionKind.Include:
                        HandleTableKindInclude(searchParamTableExpression, context);
                        break;

                    case SearchParamTableExpressionKind.IncludeLimit:
                        _writer.AppendIncludeLimit(context);
                        break;

                    case SearchParamTableExpressionKind.IncludeUnionAll:
                        _writer.AppendIncludeUnion(context, IsSortValueNeeded(context));
                        break;

                    case SearchParamTableExpressionKind.Sort:
                    case SearchParamTableExpressionKind.SortWithFilter:
                        HandleTableKindSort(searchParamTableExpression, context);
                        break;

                    case SearchParamTableExpressionKind.Union:
                        HandleParamTableUnion(searchParamTableExpression, context);
                        break;

                    default:
                        throw new ArgumentOutOfRangeException(searchParamTableExpression.Kind.ToString());
                }
            }
            finally
            {
                _stackDepth--;
            }

            return null;
        }

        private void HandleParamTableUnion(SearchParamTableExpression searchParamTableExpression, SearchOptions context)
        {
            var specialCaseTableName = searchParamTableExpression.QueryGenerator.Table;
            _ctes.Open(CteRole.UnionMember);
            _ctes.Project(CteColumnSet.Sid);

            using (StringBuilder.Indent())
            {
                StringBuilder.Append("SELECT ")
                    .Append(VLatest.Resource.ResourceTypeId, null).Append(" AS T1, ")
                    .Append(VLatest.Resource.ResourceSurrogateId, null).AppendLine(" AS Sid1");

                var searchParameterExpressionPredicate = searchParamTableExpression.Predicate as SearchParameterExpression;

                // handle special case where we want to Union a specific resource to the results
                if (searchParameterExpressionPredicate != null &&
                    searchParameterExpressionPredicate.Parameter.ColumnLocation().HasFlag(SearchParameterColumnLocation.ResourceTable))
                {
                    specialCaseTableName = VLatest.Resource;
                    StringBuilder.Append("FROM ").AppendLine(specialCaseTableName);
                }
                else
                {
                    // For Smart union expression, searchParamTableExpression.Predicate could be a multiary expression and not SearchParameterExpression
                    // To retrieve the main compartment resource we are building the Multiary expression with ResourceTypeId AND ResourceId (SearchParameterExpression)
                    // Check if its a Multiary expression, if yes then check the internal expressions are SearchParameterExpression of parameter _type and _id
                    // If yes then we can set the specialCaseTableName to Resource table and not to searchParamTableExpression.QueryGenerator.Table which will mostly be a ReferenceSearchParamTable
                    if (searchParamTableExpression.Predicate is MultiaryExpression multiaryExpression)
                    {
                        bool allAreResourceTypeOrId = multiaryExpression.Expressions.All(e =>
                            e is SearchParameterExpression spe &&
                            (spe.Parameter.Name == SearchParameterNames.ResourceType || spe.Parameter.Name == SearchParameterNames.Id));

                        if (allAreResourceTypeOrId)
                        {
                            specialCaseTableName = VLatest.Resource;
                        }
                    }

                    StringBuilder.Append("FROM ").AppendLine(specialCaseTableName);
                }

                using (var delimited = StringBuilder.BeginDelimitedWhereClause())
                {
                    // Apply History and Delete clause when querying from Resource table in case of compartment unions
                    _writer.AppendHistoryClause(delimited, context.ResourceVersionTypes, searchParamTableExpression, null, specialCaseTableName);

                    if (specialCaseTableName.Equals(VLatest.Resource))
                    {
                        _writer.AppendDeletedClause(delimited, context.ResourceVersionTypes);
                    }

                    if (searchParamTableExpression.Predicate != null && !(searchParamTableExpression.Predicate is CompartmentSearchExpression))
                    {
                        delimited.BeginDelimitedElement();
                        searchParamTableExpression.Predicate.AcceptVisitor(searchParamTableExpression.QueryGenerator, _writer.PredicateContext());
                    }
                }
            }

            _ctes.Close();
        }

        private void HandleTableKindNormal(SearchParamTableExpression searchParamTableExpression, SearchOptions context)
        {
            var specialCaseTableName = searchParamTableExpression.QueryGenerator.Table;

            if (searchParamTableExpression.ChainLevel == 0)
            {
                if (IsInSortMode(context) && _ctes.Current.RestrictingPredecessor is CteId predecessor)
                {
                    // we are in sort mode and we need to join with previous cte to propagate the SortValue
                    _ctes.Project(CteColumnSet.SidAndSortValue);
                    StringBuilder.Append("SELECT ")
                        .Append(VLatest.Resource.ResourceTypeId, null).Append(" AS T1, ")
                        .Append(VLatest.Resource.ResourceSurrogateId, null).Append(" AS Sid1, ")
                        .Append(predecessor.Name).AppendLine(".SortValue")
                        .Append("FROM ").AppendLine(searchParamTableExpression.QueryGenerator.Table);
                    _writer.AppendJoinOnSource(predecessor);
                }
                else
                {
                    _ctes.Project(CteColumnSet.Sid);
                    StringBuilder.Append("SELECT ")
                        .Append(VLatest.Resource.ResourceTypeId, null).Append(" AS T1, ")
                        .Append(VLatest.Resource.ResourceSurrogateId, null).AppendLine(" AS Sid1")
                        .Append("FROM ").AppendLine(searchParamTableExpression.QueryGenerator.Table);
                }
            }
            else if (searchParamTableExpression.ChainLevel == 1 && _ctes.AnyUnion)
            {
                // handle special case where we want to Union a specific resource to the results
                var searchParameterExpressionPredicate = CheckExpressionOrFirstChildIsSearchParam(searchParamTableExpression.Predicate);
                if (searchParameterExpressionPredicate != null &&
                    searchParameterExpressionPredicate.Parameter.ColumnLocation().HasFlag(SearchParameterColumnLocation.ResourceTable))
                {
                    specialCaseTableName = new VLatest.ResourceTable();
                }

                // A CTE that exposes the chain target as T2/Sid2 makes the predicates following it bind there.
                // A concatenation is the second half of a split predicate, so it binds on the same columns as the first half.
                bool joinOnChainTarget = searchParamTableExpression.Kind == SearchParamTableExpressionKind.Concatenation
                    ? _ctes.Previous.RestrictsOnChainTarget
                    : _ctes.ChainTargetExposedSinceUnion || _ctes.Previous.ExposesChainTarget;

                _writer.AppendSelectAsChainTargetJoinedTo(specialCaseTableName, joinOnChainTarget);
                _ctes.MarkChainTargetExposedSinceUnion();
            }
            else
            {
                _writer.AppendSelectAsChainTargetJoinedTo(searchParamTableExpression.QueryGenerator.Table, joinOnChainTarget: true);
            }

            if (UseAppendWithJoin()
                && searchParamTableExpression.ChainLevel == 0 && !IsInSortMode(context) && !context.SkipAppendIntersectionWithPredecessor)
            {
                _writer.AppendIntersectionWithPredecessorUsingInnerJoin(searchParamTableExpression);
            }

            using (var delimited = StringBuilder.BeginDelimitedWhereClause())
            {
                _writer.AppendHistoryClause(delimited, context.ResourceVersionTypes, searchParamTableExpression, null, specialCaseTableName);

                if (specialCaseTableName.Equals(VLatest.Resource))
                {
                    _writer.AppendDeletedClause(delimited, context.ResourceVersionTypes);
                }

                // For smart request when we have union of all scopes ANDed with their respective search parameters
                // Like (ResourceType = x and searchParam1 = foo) Intersect (ResourceType = x and searchParam2 = doo) UNION (ResourceType = y and searchParam3 = goo) Intersect (ResourceType = y and searchParam4 = woo)
                // To get the intersection we need to AppendIntersectionWithPredecessor
                // if chainLevel > 0 or if in sort mode or if we need to simplify the query, the intersection is already handled in a JOIN
                if (searchParamTableExpression.ChainLevel == 0 && !IsInSortMode(context) && !UseAppendWithJoin() && !context.SkipAppendIntersectionWithPredecessor)
                {
                    _writer.AppendIntersectionWithPredecessor(delimited, searchParamTableExpression);
                }

                if (searchParamTableExpression.Predicate != null)
                {
                    delimited.BeginDelimitedElement();
                    _writer.RecordFilterPredicate(searchParamTableExpression.Predicate);
                    searchParamTableExpression.Predicate.AcceptVisitor(searchParamTableExpression.QueryGenerator, _writer.PredicateContext());
                }
            }
        }

        private void HandleTableKindAll(SearchParamTableExpression searchParamTableExpression, SearchOptions context)
        {
            _ctes.Project(CteColumnSet.Sid);
            StringBuilder.Append("SELECT ")
                .Append(VLatest.Resource.ResourceTypeId, null).Append(" AS T1, ")
                .Append(VLatest.Resource.ResourceSurrogateId, null).AppendLine(" AS Sid1")
                .Append("FROM ").AppendLine(VLatest.Resource);

            // In the case the query contains a UNION operator, the following CTE must join the latest Union CTE
            // where all data is aggregated.
            if (_ctes.AnyUnion && _ctes.Current.RestrictingPredecessor is CteId predecessor && searchParamTableExpression.ChainLevel == 0)
            {
                _writer.AppendJoinOnSource(predecessor);
            }

            using (var delimited = StringBuilder.BeginDelimitedWhereClause())
            {
                _writer.AppendHistoryClause(delimited, context.ResourceVersionTypes);
                _writer.AppendDeletedClause(delimited, context.ResourceVersionTypes);
                if (searchParamTableExpression.Predicate != null)
                {
                    delimited.BeginDelimitedElement();
                    searchParamTableExpression.Predicate.AcceptVisitor(ResourceTableSearchParameterQueryGenerator.Instance, _writer.PredicateContext());
                }
            }
        }

        private void HandleTableKindNotExists(SearchParamTableExpression searchParamTableExpression, SearchOptions context)
        {
            _ctes.Project(IsInSortMode(context) ? CteColumnSet.SidAndSortValue : CteColumnSet.Sid);
            StringBuilder.Append("SELECT T1, Sid1");
            StringBuilder.AppendLine(IsInSortMode(context) ? ", SortValue" : string.Empty);
            StringBuilder.Append("FROM ").AppendLine(_ctes.Current.Id.Previous.Name);
            StringBuilder.AppendLine("WHERE Sid1 NOT IN").AppendLine("(");

            using (StringBuilder.Indent())
            {
                StringBuilder.Append("SELECT ").AppendLine(VLatest.Resource.ResourceSurrogateId, null)
                    .Append("FROM ").AppendLine(searchParamTableExpression.QueryGenerator.Table);
                using (var delimited = StringBuilder.BeginDelimitedWhereClause())
                {
                    _writer.AppendHistoryClause(delimited, context.ResourceVersionTypes, searchParamTableExpression);

                    delimited.BeginDelimitedElement();
                    searchParamTableExpression.Predicate.AcceptVisitor(searchParamTableExpression.QueryGenerator, _writer.PredicateContext());
                }
            }

            StringBuilder.AppendLine(")");
        }

        private void HandleTableKindTop(SearchOptions context)
        {
            var tableExpressionName = _ctes.Current.Id.Previous.Name;

            if (IsIncludesCount(context))
            {
                // The $includes count covers the whole original search, so the matches must not be truncated, paged or
                // sorted. The Row column only exists to satisfy the shape of @FilteredData; it is never used for a count.
                StringBuilder.Append("SELECT DISTINCT T1, Sid1, 1 AS IsMatch, 0 AS IsPartial, 0 AS Row FROM ").AppendLine(tableExpressionName);
                _ctes.Project(CteColumnSet.MatchRow);
                _ctes.MarkMainSelect();
                return;
            }

            var sortExpression = IsSortValueNeeded(context) ? $"{tableExpressionName}.SortValue" : null;

            bool hasIncludeExpression = HasIncludeExpressions;

            IndentedStringBuilder.IndentedScope indentedScope = default;
            if (hasIncludeExpression)
            {
                // a subsequent _include will need to join with the top context.MaxItemCount of this resultset, so we include a Row column
                StringBuilder.Append("SELECT row_number() OVER (");
                AppendOrderBy();
                StringBuilder.AppendLine(") AS Row, *")
                    .AppendLine("FROM")
                    .AppendLine("(");

                indentedScope = StringBuilder.Indent();
            }

            // Everything in the top expression is considered a match
            // Normal searches fetch one extra match to detect the next page. When replaying a page for
            // $includes, select only the matches actually returned so references from that extra match are excluded.
            var matchPageSize = IncludesContinuationToken.FromString(context.IncludesContinuationToken)?.MatchPageSize;
            StringBuilder.Append("SELECT DISTINCT TOP (").Append(Parameters.AddParameter(matchPageSize ?? context.MaxItemCount + 1, includeInHash: false)).Append(") T1, Sid1, 1 AS IsMatch, 0 AS IsPartial ")
                .AppendLine(sortExpression == null ? string.Empty : $", {sortExpression}")
                .Append("FROM ").AppendLine(tableExpressionName);

            AppendOrderBy();
            StringBuilder.AppendLine();

            if (hasIncludeExpression)
            {
                indentedScope.Dispose();
                StringBuilder.AppendLine(") t");
            }

            _ctes.Project((hasIncludeExpression, sortExpression != null) switch
            {
                (true, true) => CteColumnSet.MatchRowAndSortValue,
                (true, false) => CteColumnSet.MatchRow,
                (false, true) => CteColumnSet.MatchAndSortValue,
                (false, false) => CteColumnSet.Match,
            });

            // For any includes, the source of the resource surrogate ids to join on is saved
            _ctes.MarkMainSelect();

            void AppendOrderBy()
            {
                StringBuilder.Append("ORDER BY ");
                if (IsPrimaryKeySort(context))
                {
                    StringBuilder.AppendDelimited(", ", context.Sort, (sb, sort) =>
                    {
                        string column = sort.searchParameterInfo.Name switch
                        {
                            SearchParameterNames.ResourceType => "T1",
                            SearchParameterNames.LastUpdated => "Sid1",
                            _ => throw new InvalidOperationException($"Unexpected sort parameter {sort.searchParameterInfo.Name}"),
                        };
                        sb.Append(column).Append(" ").Append(sort.sortOrder == SortOrder.Ascending ? "ASC" : "DESC");
                    });
                }
                else if (IsSortValueNeeded(context))
                {
                    StringBuilder.Append("SortValue ").Append(" ").Append(context.Sort[0].sortOrder == SortOrder.Ascending ? "ASC" : "DESC").Append(", Sid1 ASC");
                }
                else
                {
                    StringBuilder.Append("Sid1 ASC");
                }
            }
        }

        private void HandleTableKindChain(SearchParamTableExpression searchParamTableExpression, SearchOptions context)
        {
            var chainedExpression = (SqlChainLinkExpression)searchParamTableExpression.Predicate;
            _ctes.Project(CteColumnSet.SidAndChainTarget);
            StringBuilder.Append("SELECT ");
            if (searchParamTableExpression.ChainLevel == 1)
            {
                StringBuilder.Append(VLatest.ReferenceSearchParam.ResourceTypeId, ReferenceSourceAlias).Append(" AS ").Append(chainedExpression.Reversed ? "T2" : "T1").Append(", ");
                StringBuilder.Append(VLatest.ReferenceSearchParam.ResourceSurrogateId, ReferenceSourceAlias).Append(" AS ").Append(chainedExpression.Reversed ? "Sid2" : "Sid1").Append(", ");
            }
            else
            {
                StringBuilder.Append("T1, Sid1, ");
            }

            StringBuilder
                .Append(VLatest.Resource.ResourceTypeId, chainedExpression.Reversed && searchParamTableExpression.ChainLevel > 1 ? ReferenceSourceAlias : ReferenceTargetAlias).Append(" AS ").Append(chainedExpression.Reversed && searchParamTableExpression.ChainLevel == 1 ? "T1, " : "T2, ")
                .Append(VLatest.Resource.ResourceSurrogateId, chainedExpression.Reversed && searchParamTableExpression.ChainLevel > 1 ? ReferenceSourceAlias : ReferenceTargetAlias).Append(" AS ").AppendLine(chainedExpression.Reversed && searchParamTableExpression.ChainLevel == 1 ? "Sid1 " : "Sid2 ")
                .Append("FROM ").Append(VLatest.ReferenceSearchParam).Append(' ').AppendLine(ReferenceSourceAlias)
                .Append(JoinShift).Append("JOIN ").Append(VLatest.Resource).Append(' ').Append(ReferenceTargetAlias)
                .Append(" ON ").Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, ReferenceSourceAlias).Append(" = ").Append(VLatest.Resource.ResourceTypeId, ReferenceTargetAlias)
                .Append(" AND ").Append(VLatest.ReferenceSearchParam.ReferenceResourceId, ReferenceSourceAlias).Append(" = ").AppendLine(VLatest.Resource.ResourceId, ReferenceTargetAlias);

            // For reverse chaining, if there is a parameter on the _id search parameter, we need another join to get the resource ID of the reference source (all we have is the surrogate ID at this point)
            bool expressionOnTargetHandledBySecondJoin = chainedExpression.ExpressionOnTarget != null && chainedExpression.Reversed && chainedExpression.ExpressionOnTarget.AcceptVisitor(ExpressionContainsParameterVisitor.Instance, SearchParameterNames.Id);
            if (expressionOnTargetHandledBySecondJoin)
            {
                const string referenceSourceResourceTableAlias = "refSourceResource";
                StringBuilder.Append(JoinShift).Append("JOIN ").Append(VLatest.Resource).Append(' ').Append(referenceSourceResourceTableAlias)
                    .Append(" ON ").Append(VLatest.Resource.ResourceTypeId, ReferenceSourceAlias).Append(" = ").Append(VLatest.Resource.ResourceTypeId, referenceSourceResourceTableAlias)
                    .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, ReferenceSourceAlias).Append(" = ").Append(VLatest.Resource.ResourceSurrogateId, referenceSourceResourceTableAlias)
                    .Append(" AND ");
                chainedExpression.ExpressionOnTarget.AcceptVisitor(ResourceTableSearchParameterQueryGenerator.Instance, _writer.PredicateContext(referenceSourceResourceTableAlias));
                StringBuilder.AppendLine();
            }

            if (searchParamTableExpression.ChainLevel > 1)
            {
                StringBuilder.Append(JoinShift).Append("JOIN ").Append(_ctes.RestrictingPredecessorOfCurrent.Name)
                    .Append(" ON ").Append(VLatest.Resource.ResourceTypeId, chainedExpression.Reversed ? ReferenceTargetAlias : ReferenceSourceAlias).Append(" = ").Append("T2")
                    .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, chainedExpression.Reversed ? ReferenceTargetAlias : ReferenceSourceAlias).Append(" = ").AppendLine("Sid2");
            }

            // since we are in chain table expression, we know the Table is the ReferenceSearchParam table
            else if (UseAppendWithJoin())
            {
                _writer.AppendIntersectionWithPredecessorUsingInnerJoin(searchParamTableExpression, chainedExpression.Reversed ? ReferenceTargetAlias : ReferenceSourceAlias);
            }

            using (var delimited = StringBuilder.BeginDelimitedWhereClause())
            {
                delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.SearchParamId, ReferenceSourceAlias)
                    .Append(" = ").Append(Parameters.AddParameter(VLatest.ReferenceSearchParam.SearchParamId, Model.GetSearchParamId(chainedExpression.ReferenceSearchParameter.Url), true));

                // We should remove IsHistory from ReferenceSearchParam (Source) only but keep on Resource (Target)
                _writer.AppendHistoryClause(delimited, context.ResourceVersionTypes, null, ReferenceTargetAlias);
                _writer.AppendDeletedClause(delimited, context.ResourceVersionTypes, ReferenceTargetAlias);

                delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.ResourceTypeId, ReferenceSourceAlias)
                    .Append(" IN (")
                    .Append(string.Join(", ", chainedExpression.ResourceTypes.Select(x => Parameters.AddParameter(VLatest.ReferenceSearchParam.ResourceTypeId, Model.GetResourceTypeId(x), true))))
                    .Append(")");

                delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, ReferenceSourceAlias)
                    .Append(" IN (")
                    .Append(string.Join(", ", chainedExpression.TargetResourceTypes.Select(x => Parameters.AddParameter(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, Model.GetResourceTypeId(x), true))))
                    .Append(")");

                if (searchParamTableExpression.ChainLevel == 1 && !UseAppendWithJoin())
                {
                    // if > 1, the intersection is handled by the JOIN
                    _writer.AppendIntersectionWithPredecessor(delimited, searchParamTableExpression, chainedExpression.Reversed ? ReferenceTargetAlias : ReferenceSourceAlias);
                }

                if (chainedExpression.ExpressionOnTarget != null && !expressionOnTargetHandledBySecondJoin)
                {
                    delimited.BeginDelimitedElement();
                    chainedExpression.ExpressionOnTarget.AcceptVisitor(ResourceTableSearchParameterQueryGenerator.Instance, _writer.PredicateContext(chainedExpression.Reversed ? ReferenceSourceAlias : ReferenceTargetAlias));
                }

                if (chainedExpression.ExpressionOnSource != null)
                {
                    delimited.BeginDelimitedElement();
                    chainedExpression.ExpressionOnSource.AcceptVisitor(ResourceTableSearchParameterQueryGenerator.Instance, _writer.PredicateContext(chainedExpression.Reversed ? ReferenceTargetAlias : ReferenceSourceAlias));
                }

                _writer.AppendSmartAuthFilter(delimited, _smartAuth, chainedExpression.Reversed);
            }
        }

        private void HandleTableKindInclude(SearchParamTableExpression searchParamTableExpression, SearchOptions context)
        {
            var includeExpression = (IncludeExpression)searchParamTableExpression.Predicate;

            StringBuilder.Append("SELECT DISTINCT ");

            // Adding 1 to the include count for detecting a case of truncated "include" resources.
            // A count must see every included resource, so it is not truncated.
            if (!IsIncludesCount(context))
            {
                StringBuilder.Append("TOP (").Append(Parameters.AddParameter(context.IncludeCount + 1, includeInHash: false)).Append(") ");
            }

            var table = !includeExpression.Reversed ? ReferenceTargetAlias : ReferenceSourceAlias;

            StringBuilder.Append(VLatest.Resource.ResourceTypeId, table).Append(" AS T1, ")
                .Append(VLatest.Resource.ResourceSurrogateId, table);

            // Always project IsPartial to maintain consistent column count across UNION branches
            StringBuilder.AppendLine(" AS Sid1, 0 AS IsMatch, 0 AS IsPartial ");

            StringBuilder.Append("FROM ").Append(VLatest.ReferenceSearchParam).Append(' ').AppendLine(ReferenceSourceAlias)
                .Append(JoinShift).Append("JOIN ").Append(VLatest.Resource).Append(' ').Append(ReferenceTargetAlias)
                .Append(" ON ").Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, ReferenceSourceAlias).Append(" = ").Append(VLatest.Resource.ResourceTypeId, ReferenceTargetAlias)
                .Append(" AND ").Append(VLatest.ReferenceSearchParam.ReferenceResourceId, ReferenceSourceAlias).Append(" = ").AppendLine(VLatest.Resource.ResourceId, ReferenceTargetAlias);

            using (var delimited = StringBuilder.BeginDelimitedWhereClause())
            {
                if (!includeExpression.WildCard)
                {
                    delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.SearchParamId, ReferenceSourceAlias)
                        .Append(" = ").Append(Parameters.AddParameter(VLatest.ReferenceSearchParam.SearchParamId, Model.GetSearchParamId(includeExpression.ReferenceSearchParameter.Url), true));

                    if (includeExpression.TargetResourceType != null)
                    {
                        delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, ReferenceSourceAlias)
                            .Append(" = ").Append(Parameters.AddParameter(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, Model.GetResourceTypeId(includeExpression.TargetResourceType), true));
                    }
                    else
                    {
                        _writer.AppendAllowedResourceTypesByScopeFilter(delimited, includeExpression);
                    }
                }
                else
                {
                    _writer.AppendAllowedResourceTypesByScopeFilter(delimited, includeExpression);
                }

                // We should remove IsHistory from ReferenceSearchParam (Source) only but keep on Resource (Target)
                _writer.AppendHistoryClause(delimited, context.ResourceVersionTypes, null, ReferenceTargetAlias);

                _writer.AppendDeletedClause(delimited, context.ResourceVersionTypes, ReferenceTargetAlias);

                table = !includeExpression.Reversed ? ReferenceSourceAlias : ReferenceTargetAlias;

                // For RevIncludeIterate we expect to have a TargetType specified if the target reference can be of multiple types
                var resourceTypeIds = includeExpression.ResourceTypes.Select(x => Model.GetResourceTypeId(x)).ToArray();
                if (includeExpression.Reversed && includeExpression.Iterate)
                {
                    if (includeExpression.TargetResourceType != null)
                    {
                        resourceTypeIds = new[] { Model.GetResourceTypeId(includeExpression.TargetResourceType) };
                    }
                    else if (includeExpression.ReferenceSearchParameter?.TargetResourceTypes?.Count > 0)
                    {
                        resourceTypeIds = new[] { Model.GetResourceTypeId(includeExpression.ReferenceSearchParameter.TargetResourceTypes.ToList().First()) };
                    }
                }

                delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.ResourceTypeId, table)
                    .Append(" IN (")
                    .Append(string.Join(", ", resourceTypeIds))
                    .Append(")");

                // Get FROM ctes
                var fromCte = new List<string> { _ctes.MainSelect?.Name };

                if (includeExpression.Iterate)
                {
                    // Include Iterate
                    if (!includeExpression.Reversed)
                    {
                        // _include:iterate may appear without a preceding _include, in case of circular reference
                        // On that case, the fromCte is the main select
                        if (_ctes.UseIncludeLimitsAsIterateSources(includeExpression.SourceResourceType))
                        {
                            fromCte = IncludeIterateSourceNames();
                        }
                    }

                    // RevInclude Iterate
                    else
                    {
                        if (includeExpression.TargetResourceType != null)
                        {
                            if (_ctes.UseIncludeLimitsAsIterateSources(includeExpression.TargetResourceType))
                            {
                                fromCte = IncludeIterateSourceNames();
                            }
                        }
                        else if (includeExpression.ReferenceSearchParameter?.TargetResourceTypes != null)
                        {
                            // Assumes TargetResourceTypes is of length 1. Otherwise, a BadRequest would have been thrown earlier for _revinclude:iterate
                            _ctes.AddIncludeLimitsToIterateSources(includeExpression.ReferenceSearchParameter.TargetResourceTypes[0]);
                            fromCte = _ctes.IncludeIterateSources.Count > 0 ? IncludeIterateSourceNames() : fromCte;
                        }
                    }
                }

                if (includeExpression.Reversed && includeExpression.SourceResourceType != "*")
                {
                    delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.ResourceTypeId, ReferenceSourceAlias)
                        .Append(" = ").Append(Parameters.AddParameter(VLatest.ReferenceSearchParam.ResourceTypeId, Model.GetResourceTypeId(includeExpression.SourceResourceType), true));
                }

                var includesContinuationToken = IncludesContinuationToken.FromString(context.IncludesContinuationToken);
                if (context.IsIncludesOperation && !IsIncludesCount(context) && includesContinuationToken?.IncludeResourceTypeId != null && includesContinuationToken?.IncludeResourceSurrogateId != null)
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

                        scope.Append(" AND Row < ").Append(Parameters.AddParameter(context.MaxItemCount + 1, true));
                    }

                    if (index < fromCte.Count - 1)
                    {
                        scope.AppendLine(" UNION ALL ");
                    }
                }

                scope.Append(")");

                _writer.AppendSmartScopeFilter(delimited, includeExpression);
                _writer.AppendSmartAuthFilter(delimited, _smartAuth, includeExpression.Reversed);
            }

            if (context.IsIncludesOperation)
            {
                if (!IsIncludesCount(context))
                {
                    StringBuilder.AppendLine("ORDER BY T1 ASC, Sid1 ASC");
                }

                _ctes.AddIncludeResult();
            }

            // Update target reference cte dictionary
            // An includes operation has no per-include limit cte, so for a count the include cte itself is what
            // :iterate expressions read from. Otherwise the cte that follows (the next include) would be referenced.
            CteId curLimitCte = IsIncludesCount(context) ? _ctes.Current.Id : _ctes.Current.Id.Next;

            // Add current cte limit to the dictionary
            if (includeExpression.Reversed)
            {
                _ctes.AddIncludeLimit(includeExpression.SourceResourceType, curLimitCte);
            }
            else
            {
                // Not reversed and a specific target type is provided as the 3rd part of include value
                if (includeExpression.TargetResourceType != null)
                {
                    _ctes.AddIncludeLimit(includeExpression.TargetResourceType, curLimitCte);
                }
                else if (includeExpression.ReferenceSearchParameter != null)
                {
                    includeExpression.ReferenceSearchParameter.TargetResourceTypes?.ToList().ForEach(t => _ctes.AddIncludeLimit(t, curLimitCte));
                }
            }

            if (includeExpression.WildCard)
            {
                includeExpression.ReferencedTypes?.ToList().ForEach(t => _ctes.AddIncludeLimit(t, curLimitCte));
            }
        }

        private void HandleTableKindSort(SearchParamTableExpression searchParamTableExpression, SearchOptions context)
        {
            if (searchParamTableExpression.Kind == SearchParamTableExpressionKind.Sort && searchParamTableExpression.ChainLevel != 0)
            {
                throw new InvalidOperationException("Multiple chain level is not possible.");
            }

            SortContext sortContext = GetSortRelatedDetails(context);

            if (!string.IsNullOrEmpty(sortContext.SortColumnName) && searchParamTableExpression.QueryGenerator != null)
            {
                _ctes.Project(CteColumnSet.SidAndSortValue);
                StringBuilder.Append("SELECT ")
                    .Append(VLatest.Resource.ResourceTypeId, null).Append(" AS T1, ")
                    .Append(VLatest.Resource.ResourceSurrogateId, null).Append(" AS Sid1, ")
                    .Append(sortContext.SortColumnName, null).AppendLine(" AS SortValue")
                    .Append("FROM ").AppendLine(searchParamTableExpression.QueryGenerator.Table);

                if (UseAppendWithJoin())
                {
                    _writer.AppendIntersectionWithPredecessorUsingInnerJoin(searchParamTableExpression);
                }

                using (var delimited = StringBuilder.BeginDelimitedWhereClause())
                {
                    _writer.AppendHistoryClause(delimited, context.ResourceVersionTypes, searchParamTableExpression);
                    _writer.AppendMinOrMax(delimited, context);

                    if (searchParamTableExpression.Predicate != null)
                    {
                        delimited.BeginDelimitedElement();
                        searchParamTableExpression.Predicate.AcceptVisitor(searchParamTableExpression.QueryGenerator, _writer.PredicateContext());
                    }

                    // if continuation token exists, add it to the query
                    if (sortContext.ContinuationToken != null)
                    {
                        var sortOperand = sortContext.SortOrder == SortOrder.Ascending ? ">" : "<";

                        delimited.BeginDelimitedElement();
                        StringBuilder.Append("((").Append(sortContext.SortColumnName, null).Append(" = ").Append(Parameters.AddParameter(sortContext.SortColumnName, sortContext.SortValue, includeInHash: false));
                        StringBuilder.Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, null).Append(" > ").Append(Parameters.AddParameter(VLatest.Resource.ResourceSurrogateId, sortContext.ContinuationToken.ResourceSurrogateId, includeInHash: false)).Append(")");
                        StringBuilder.Append(" OR ").Append(sortContext.SortColumnName, null).Append(" ").Append(sortOperand).Append(" ").Append(Parameters.AddParameter(sortContext.SortColumnName, sortContext.SortValue, includeInHash: false)).AppendLine(")");
                    }

                    if (!UseAppendWithJoin())
                    {
                        _writer.AppendIntersectionWithPredecessor(delimited, searchParamTableExpression);
                    }
                }
            }
        }

        private void AppendNewSetOfUnionAllTableExpressions(SearchOptions context, UnionExpression unionExpression)
        {
            if (unionExpression.Operator != UnionOperator.All)
            {
                throw new ArgumentOutOfRangeException(unionExpression.Operator.ToString());
            }

            // Iterate through all expressions and create a unique CTE for each one.
            var legs = new List<CteId>();
            foreach (Expression innerExpression in unionExpression.Expressions)
            {
                // Determine the appropriate query generator for this specific inner expression
                var queryGenerator = DetermineQueryGeneratorForExpression(innerExpression);

                var searchParamExpression = new SearchParamTableExpression(
                    queryGenerator,
                    innerExpression,
                    SearchParamTableExpressionKind.Union);

                searchParamExpression.AcceptVisitor(this, context);
                legs.Add(_ctes.Current.Id);
            }

            _writer.AppendUnionAllAggregateCte(legs, CteRole.UnionAggregate);

            // check for a previous union all, and if so, join the new union all with the previous one
            if (_ctes.UnionResult is CteId previousUnion)
            {
                _writer.AppendJoinWithPreviousUnionAggregate(previousUnion);
            }

            _ctes.MarkUnionResult();
        }

        private void AppendSmartNewSetOfUnionAllTableExpressions(SearchOptions context, UnionExpression unionExpression, bool skipJoinFromPreviousUnions)
        {
            if (unionExpression.Operator != UnionOperator.All)
            {
                throw new ArgumentOutOfRangeException(unionExpression.Operator.ToString());
            }

            var legs = new List<CteId>();

            // Iterate through all expressions and create a unique CTE for each one.
            foreach (Expression innerExpression in unionExpression.Expressions)
            {
                context.SkipAppendIntersectionWithPredecessor = false;
                if (innerExpression is MultiaryExpression innerMultiaryExpression)
                {
                    // Each predicate of the leg gets its own CTE, restricting the one before it, so the last one holds the leg's result.
                    bool firstQueryParamExpression = true;
                    foreach (Expression childExpression in innerMultiaryExpression.Expressions)
                    {
                        _ctes.Open(CteRole.SmartScopeMember);

                        // Determine the appropriate query generator for this specific inner expression
                        var childQueryGenerator = DetermineQueryGeneratorForExpression(childExpression);

                        var childSearchParamExpression = new SearchParamTableExpression(
                            childQueryGenerator,
                            childExpression,
                            SearchParamTableExpressionKind.Normal);

                        context.SkipAppendIntersectionWithPredecessor = firstQueryParamExpression;
                        firstQueryParamExpression = false;
                        using (StringBuilder.Indent())
                        {
                            childSearchParamExpression.AcceptVisitor(this, context);
                        }

                        _ctes.Close();
                    }
                }
                else
                {
                    // Determine the appropriate query generator for this specific inner expression
                    var queryGenerator = DetermineQueryGeneratorForExpression(innerExpression);

                    var searchParamExpression = new SearchParamTableExpression(
                        queryGenerator,
                        innerExpression,
                        SearchParamTableExpressionKind.Union);

                    searchParamExpression.AcceptVisitor(this, context);
                }

                legs.Add(_ctes.Current.Id);
            }

            context.SkipAppendIntersectionWithPredecessor = false;
            _writer.AppendUnionAllAggregateCte(legs, CteRole.SmartScopeAggregate);

            // check for a previous union all, and if so, join the new union all with the previous one
            if (!skipJoinFromPreviousUnions && _ctes.UnionResult is CteId previousUnion)
            {
                _writer.AppendJoinWithPreviousUnionAggregate(previousUnion);
            }
        }

        private void AppendNewTableExpression(SearchParamTableExpression tableExpression, SearchOptions context, CteRole? role = null)
        {
            _ctes.Open(role ?? RoleOf(tableExpression.Kind), tableExpression.ChainLevel);

            using (StringBuilder.Indent())
            {
                tableExpression.AcceptVisitor(this, context);
            }

            _ctes.Close();
        }

        /// <summary>
        /// Determines the appropriate query generator for a specific expression within a UNION.
        /// This allows different expressions in a UNION to use different underlying SQL tables.
        /// </summary>
        private SearchParamTableExpressionQueryGenerator DetermineQueryGeneratorForExpression(Expression expression)
        {
            // Use the factory to determine the appropriate query generator for this expression
            var specificGenerator = expression.AcceptVisitor(_queryGeneratorFactory, _queryGeneratorFactory.InitialContext);
            return specificGenerator ?? NotReferencedQueryGenerator.Instance;
        }

        // if either:
        // 1. the number of table expressions is greater than the limit indicating a complex query
        // 2. the previous query generator failed to generate a query
        // then we will NOT use the EXISTS clause instead of the inner join
        private bool UseAppendWithJoin() =>
            _rootExpression.SearchParamTableExpressions.Count > _maxTableExpressionCountLimitForExists || _previousSqlQueryGeneratorFailure;

        internal bool IsSortValueNeeded(SearchOptions context)
        {
            if (context.Sort.Count == 0)
            {
                return false;
            }

            if (IsPrimaryKeySort(context))
            {
                return false;
            }

            foreach (var searchParamTableExpression in _rootExpression.SearchParamTableExpressions)
            {
                if (searchParamTableExpression.Kind == SearchParamTableExpressionKind.Sort ||
                    searchParamTableExpression.Kind == SearchParamTableExpressionKind.SortWithFilter)
                {
                    return true;
                }
            }

            return false;
        }

        private static SortContext GetSortRelatedDetails(SearchOptions context)
        {
            SortContext sortContext = new SortContext();
            SearchParameterInfo searchParamInfo = default;
            if (context.Sort?.Count > 0)
            {
                (searchParamInfo, sortContext.SortOrder) = context.Sort[0];
            }

            sortContext.ContinuationToken = ContinuationToken.FromString(context.ContinuationToken);

            switch (searchParamInfo.Type)
            {
                case ValueSets.SearchParamType.Date:
                    sortContext.SortColumnName = VLatest.DateTimeSearchParam.StartDateTime;
                    if (sortContext.ContinuationToken != null)
                    {
                        if (DateTime.TryParseExact(sortContext.ContinuationToken.SortValue, "o", null, DateTimeStyles.None, out DateTime dateSortValue))
                        {
                            sortContext.SortValue = dateSortValue;
                        }
                    }

                    break;
                case ValueSets.SearchParamType.String:
                    sortContext.SortColumnName = VLatest.StringSearchParam.Text;
                    if (sortContext.ContinuationToken != null)
                    {
                        sortContext.SortValue = sortContext.ContinuationToken.SortValue;
                    }

                    break;
            }

            return sortContext;
        }

        private static SearchParameterExpression CheckExpressionOrFirstChildIsSearchParam(Expression expression)
        {
            while (expression is MultiaryExpression multiaryExpression)
            {
                expression = multiaryExpression.Expressions[0];
            }

            return expression as SearchParameterExpression;
        }

        internal class SortContext
        {
            public SortOrder SortOrder { get; set; }

            public ContinuationToken ContinuationToken { get; set; }

            public object SortValue { get; set; }

            public Column SortColumnName { get; set; }
        }
    }
}
