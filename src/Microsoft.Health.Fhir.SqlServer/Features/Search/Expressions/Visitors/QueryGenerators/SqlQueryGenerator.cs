// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using EnsureThat;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Api.Features.Filters;
using Microsoft.Health.Fhir.Core.Exceptions;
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
using Microsoft.Health.SqlServer.Features.Storage;
using static Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.CteRegistry;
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
        private const string _joinShift = "     ";
        private const string _referenceSourceTableAlias = "refSource";
        private const string _referenceTargetResourceTableAlias = "refTarget";
        internal const string ParametersHashStart = "/* HASH ";
        internal const string ParametersHashEnd = " */";

        private readonly CteRegistry _ctes;
        private SqlRootExpression _rootExpression;
        private readonly SchemaInformation _schemaInfo;
        private bool _hasIdentifier;
        private int _searchParamCount;
        private readonly bool _previousSqlQueryGeneratorFailure;
        private readonly bool _reuseQueryPlans;
        private readonly bool _isAsyncOperation;
        private readonly SearchParamTableExpressionQueryGeneratorFactory _queryGeneratorFactory;
        private readonly bool _enableChainSourceDeduplication;
        private readonly List<(int position, bool insideHash)> _queryShapePositions = [];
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
            Parameters = parameters;
            Model = model;
            _schemaInfo = schemaInfo;
            _queryGeneratorFactory = queryGeneratorFactory;
            _reuseQueryPlans = reuseQueryPlans;
            _isAsyncOperation = isAsyncOperation;
            _enableChainSourceDeduplication = enableChainSourceDeduplication;
            _logger = logger ?? NullLogger.Instance;
            _previousSqlQueryGeneratorFailure = sqlException?.Number == SqlErrorCodes.QueryProcessorNoQueryPlan;
        }

        public HashSet<short> SearchParamIds { get; } = new();

        public IndentedStringBuilder StringBuilder { get; }

        public HashingSqlQueryParameterManager Parameters { get; }

        public ISqlServerFhirModel Model { get; }

        private bool HasIncludeExpressions => _rootExpression.SearchParamTableExpressions.Any(t => t.Kind == SearchParamTableExpressionKind.Include);

        private CteId RestrictingPredecessorOfCurrent =>
            _ctes.Current.RestrictingPredecessor ?? throw new InvalidOperationException($"{_ctes.Current.Name} has no predecessor to restrict.");

        public override object VisitSqlRoot(SqlRootExpression expression, SearchOptions context)
        {
            if (context is null)
            {
                throw new ArgumentException($"Argument should be of type {nameof(SearchOptions)}", nameof(context));
            }

            _rootExpression = expression;

            // Fail-closed invariant: when a SMART compartment membership context was attached for this search
            // (see SqlServerSearchService.AttachSmartCompartmentMembership), it must still be present on the
            // root expression that reaches SQL generation. SmartCompartmentMembership is carried outside the
            // visitable expression tree, so a rewrite step that reconstructs SqlRootExpression after the attach
            // would silently drop it — and the include and chain CTEs would be generated without compartment
            // authorization. Refuse to generate that SQL. This cannot affect non-SMART or system-scope
            // searches: IsSmartCompartmentSearch is only set when a membership context was actually attached.
            if (context is SqlSearchOptions { IsSmartCompartmentSearch: true }
                && expression.SmartCompartmentMembership == null
                && expression.RequiresSmartCompartmentMembership)
            {
                _logger.LogError("SMART compartment membership context was dropped between AttachSmartCompartmentMembership and SQL generation; refusing to generate _include/_revinclude or chained/_has SQL.");

                throw new InvalidOperationException(
                    "SMART compartment membership context was dropped before SQL generation; refusing to generate _include/_revinclude or chained/_has SQL without compartment authorization.");
            }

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
                    StringBuilder.Append("DECLARE @FilteredData AS TABLE (T1 smallint, Sid1 bigint, IsMatch bit, IsPartial bit, Row int");
                    if (isSortValueNeeded)
                    {
                        var sortContext = GetSortRelatedDetails(context);
                        var dbType = sortContext.SortColumnName.Metadata.SqlDbType;
                        var typeStr = dbType.ToString().ToLowerInvariant();
                        StringBuilder.Append($", SortValue {typeStr}");
                        if (dbType != System.Data.SqlDbType.DateTime2 && dbType != System.Data.SqlDbType.DateTime) // we support only date time and short string
                        {
                            StringBuilder.Append($"({sortContext.SortColumnName.Metadata.MaxLength})");
                        }
                    }

                    StringBuilder.AppendLine(")");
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
                                MarkNewParametersAsSmartScopeParameter(parametersBeforeSmartScopesAreApplied);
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
                            _ctes.EndBatch();
                            AddParametersHash(); // hash is required in upper SQL
                            StringBuilder.AppendLine($"INSERT INTO @FilteredData SELECT T1, Sid1, IsMatch, IsPartial, Row{(isSortValueNeeded ? ", SortValue " : " ")}FROM {_ctes.Current.Name}");
                            AddOptionClause();

                            if (_ctes.SmartScopeResult != null)
                            {
                                StringBuilder.AppendLine("OPTION (RECOMPILE)");
                                _ctes.ReplaySmartScope(() => AppendSmartNewSetOfUnionAllTableExpressions(context, smartV2UnionExpression, true));
                            }

                            _ctes.AppendFilteredDataAlias(isSortValueNeeded ? CteColumnSet.MatchRowAndSortValue : CteColumnSet.MatchRow);
                            visitedInclude = true;
                        }

                        AppendNewTableExpression(tableExpression, context);
                    }
                }

                _ctes.EndBatch();
            }

            bool hasParametersHash = false;
            if (!visitedInclude)
            {
                hasParametersHash = AddParametersHash(); // for include and rev-include we already added hash for all filtering conditions to the filter query
            }
            else if (_ctes.SmartScopeResult != null)
            {
                hasParametersHash = AddParametersHash(true); // for include and rev-include with smart v2 scopes with search parameters add the hash
            }
            else
            {
                _queryShapePositions.Add((StringBuilder.Length, false));
            }

            string resourceTableAlias = "r";
            bool selectingFromResourceTable;

            StringBuilder.Append("SELECT ");
            if (!hasParametersHash && expression.SearchParamTableExpressions.Count == 0)
            {
                _queryShapePositions.Add((StringBuilder.Length, false));
            }

            if (context.CountOnly)
            {
                if (expression.SearchParamTableExpressions.Count > 0)
                {
                    // The last CTE has all the surrogate IDs that match the results.
                    // We just need to count those and don't need to join with the Resource table
                    selectingFromResourceTable = false;

                    // The $includes count is over distinct (ResourceTypeId, ResourceSurrogateId) pairs, which a single
                    // count_big(DISTINCT ...) cannot express, so the distinct set is computed in a derived table below.
                    StringBuilder.AppendLine(IsIncludesCount(context) ? "count_big(*)" : "count_big(DISTINCT Sid1)");
                }
                else
                {
                    // We will be counting over the Resource table.
                    selectingFromResourceTable = true;
                    StringBuilder.AppendLine("count_big(*)");
                }
            }
            else
            {
                selectingFromResourceTable = true;

                // When there are no SearchParamTableExpressions, we need TOP on the outer SELECT (after ORDER BY)
                // to ensure pagination works correctly. Previously TOP was in the inner subquery without ORDER BY,
                // causing SQL Server to return arbitrary rows before the outer ORDER BY reordered them.
                // Fix for pagination bug introduced in commit 6dd540c7d.
                if (expression.SearchParamTableExpressions.Count == 0)
                {
                    StringBuilder.Append("TOP (").Append(Parameters.AddParameter(context.MaxItemCount + 1, includeInHash: false)).Append(") * FROM (");
                }
                else
                {
                    StringBuilder.Append("* FROM (");
                }

                // DISTINCT is used since different ctes may return the same resources due to _include and _include:iterate search parameters
                StringBuilder.Append("SELECT DISTINCT ");

                StringBuilder.Append(VLatest.Resource.ResourceTypeId, resourceTableAlias).Append(", ")
                    .Append(VLatest.Resource.ResourceId, resourceTableAlias).Append(", ")
                    .Append(VLatest.Resource.Version, resourceTableAlias).Append(", ")
                    .Append(VLatest.Resource.IsDeleted, resourceTableAlias).Append(", ")
                    .Append(VLatest.Resource.ResourceSurrogateId, resourceTableAlias).Append(", ")
                    .Append(VLatest.Resource.RequestMethod, resourceTableAlias).Append(", ");

                // If there's a table expression, use the previously selected bit, otherwise everything in the select is considered a match
                StringBuilder.Append(expression.SearchParamTableExpressions.Count > 0 ? "CAST(IsMatch AS bit) AS IsMatch, " : "CAST(1 AS bit) AS IsMatch, ");
                StringBuilder.Append(expression.SearchParamTableExpressions.Count > 0 ? "CAST(IsPartial AS bit) AS IsPartial, " : "CAST(0 AS bit) AS IsPartial, ");

                StringBuilder.Append(VLatest.Resource.IsRawResourceMetaSet, resourceTableAlias).Append(", ");

                if (_schemaInfo.Current >= SchemaVersionConstants.SearchParameterHashSchemaVersion)
                {
                    StringBuilder.Append(VLatest.Resource.SearchParamHash, resourceTableAlias).Append(", ");
                }

                StringBuilder.Append(VLatest.Resource.RawResource, resourceTableAlias);

                if (IsSortValueNeeded(context) && !context.IsIncludesOperation)
                {
                    StringBuilder.Append(", ").Append(_ctes.Current.Name).Append(".SortValue");
                }

                StringBuilder.AppendLine();
            }

            if (selectingFromResourceTable)
            {
                if (expression.SearchParamTableExpressions.Count == 0 &&
                    !context.ResourceVersionTypes.HasFlag(ResourceVersionType.History) &&
                    !context.ResourceVersionTypes.HasFlag(ResourceVersionType.SoftDeleted) &&
                    expression.ResourceTableExpressions.Any(e => e.AcceptVisitor(ExpressionContainsParameterVisitor.Instance, SearchParameterNames.ResourceType)) &&
                    !expression.ResourceTableExpressions.Any(e => e.AcceptVisitor(ExpressionContainsParameterVisitor.Instance, SearchParameterNames.Id)))
                {
                    StringBuilder.Append("FROM ").Append(VLatest.Resource).Append(" ").Append(resourceTableAlias);

                    // If this is a simple search over a resource type (like GET /Observation)
                    // make sure the optimizer does not decide to do a scan on the clustered index, since we have an index specifically for this common case
                    StringBuilder.Append(" WITH (INDEX(").Append(VLatest.Resource.IX_Resource_ResourceTypeId_ResourceSurrgateId).AppendLine("))");
                }
                else
                {
                    StringBuilder.Append("FROM ").Append(VLatest.Resource).Append(" ").AppendLine(resourceTableAlias);
                }

                if (expression.SearchParamTableExpressions.Count > 0)
                {
                    StringBuilder.Append(_joinShift).Append("JOIN ").Append(_ctes.Current.Name);
                    StringBuilder.Append(" ON ")
                        .Append(VLatest.Resource.ResourceTypeId, resourceTableAlias).Append(" = ").Append(_ctes.Current.Name).Append(".T1 AND ")
                        .Append(VLatest.Resource.ResourceSurrogateId, resourceTableAlias).Append(" = ").Append(_ctes.Current.Name).AppendLine(".Sid1");
                }

                using (var delimitedClause = StringBuilder.BeginDelimitedWhereClause())
                {
                    foreach (var denormalizedPredicate in expression.ResourceTableExpressions)
                    {
                        delimitedClause.BeginDelimitedElement();
                        denormalizedPredicate.AcceptVisitor(ResourceTableSearchParameterQueryGenerator.Instance, GetContext());
                    }

                    AppendHistoryClause(delimitedClause, context.ResourceVersionTypes);

                    AppendDeletedClause(delimitedClause, context.ResourceVersionTypes);
                }

                if (!context.CountOnly)
                {
                    var orderTableAlias = "t";
                    StringBuilder.Append(") AS ").Append(orderTableAlias).Append(" ORDER BY ");

                    var hasIncludes = HasIncludeExpressions;

                    if (hasIncludes)
                    {
                        // ensure the matches appear before includes
                        StringBuilder.Append("IsMatch DESC, ");
                    }

                    if (IsPrimaryKeySort(context))
                    {
                        StringBuilder.AppendDelimited(", ", context.Sort, (sb, sort) =>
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
                                sb.Append(column, orderTableAlias);
                                sb.Append(" ELSE NULL END) ");
                            }
                            else
                            {
                                sb.Append(column, orderTableAlias).Append(" ");
                            }

                            sb.Append(sort.sortOrder == SortOrder.Ascending ? "ASC" : "DESC");
                        });

                        if (hasIncludes)
                        {
                            StringBuilder.Append(", (CASE WHEN IsMatch = 0 THEN ").Append(VLatest.Resource.ResourceTypeId, orderTableAlias).Append(" ELSE NULL END) ASC, ");
                            StringBuilder.Append("(CASE WHEN IsMatch = 0 THEN ").Append(VLatest.Resource.ResourceSurrogateId, orderTableAlias).Append(" ELSE NULL END) ASC ");
                        }

                        StringBuilder.AppendLine();
                    }
                    else if (IsSortValueNeeded(context) && !context.IsIncludesOperation)
                    {
                        if (hasIncludes)
                        {
                            StringBuilder
                                .Append("(CASE WHEN IsMatch = 1 THEN ")
                                .Append(orderTableAlias)
                                .Append(".SortValue ELSE NULL END) ");
                        }
                        else
                        {
                            StringBuilder
                                .Append(orderTableAlias)
                                .Append(".SortValue ");
                        }

                        StringBuilder
                            .Append(context.Sort[0].sortOrder == SortOrder.Ascending ? "ASC" : "DESC").Append(", ")
                            .Append(VLatest.Resource.ResourceTypeId, orderTableAlias).Append(" ASC, ")
                            .Append(VLatest.Resource.ResourceSurrogateId, orderTableAlias).AppendLine(" ASC ");
                    }
                    else
                    {
                        StringBuilder
                            .Append(VLatest.Resource.ResourceTypeId, orderTableAlias).Append(" ASC, ")
                            .Append(VLatest.Resource.ResourceSurrogateId, orderTableAlias).AppendLine(" ASC ");
                    }

                    AddOptionClause();
                }
            }
            else
            {
                // this is selecting only from the last CTE (for a count)
                if (IsIncludesCount(context))
                {
                    StringBuilder.Append("FROM (SELECT DISTINCT T1, Sid1 FROM ").Append(_ctes.Current.Name).AppendLine(") AS IncludedResources");
                }
                else
                {
                    StringBuilder.Append("FROM ").AppendLine(_ctes.Current.Name);
                }
            }

            return null;
        }

        // TODO: Remove when code starts using TokenSearchParamHighCard table
        private void AddOptionClause()
        {
            // if we have a complex query more than one SearchParemter, one of the parameters is "identifier", and we have an include
            // then we will tell SQL to ignore the parameter values and base the query plan one the
            // statistics only.  We have seen SQL make poor choices in this instance, so we are making a special case here
            if (AddOptimizeForUnknownClause())
            {
                StringBuilder.AppendLine("OPTION (OPTIMIZE FOR UNKNOWN)");
            }
        }

        internal string CalculateHashThenAddNormalizedQueryShape(
            string queryText,
            string normalizedQueryShape,
            ISqlQueryHashCalculator queryHashCalculator,
            out string queryHash)
        {
            queryHash = queryHashCalculator.CalculateHash(queryText);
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

        private bool AddParametersHash(bool forSmartV2Include = false)
        {
            foreach (var searchParamId in Parameters.SearchParamIds)
            {
                SearchParamIds.Add(searchParamId);
            }

            bool hasParametersHash = Parameters.HasParametersToHash && !_reuseQueryPlans;
            if (hasParametersHash) // hash cannot be last comment as it will not be stored in query store
            {
                // Add a hash of (most of the) parameter values as a comment.
                // We do this to avoid re-using query plans unless two queries have
                // the same parameter values. We currently exclude from the hash parameters
                // that are related to TOP clauses or continuation tokens.
                // We can exclude more in the future.

                StringBuilder.Append(ParametersHashStart);
                if (forSmartV2Include)
                {
                    // Only add the hash for smart scope parameters
                    Parameters.AppendSmartScopeHash(StringBuilder);
                    Parameters.AppendSmartScopeParameterNames(StringBuilder);
                }
                else
                {
                    Parameters.AppendHash(StringBuilder);
                    Parameters.AppendHashedParameterNames(StringBuilder);
                }

                _queryShapePositions.Add((StringBuilder.Length, true));
                StringBuilder.Append(ParametersHashEnd);
            }
            else if (_rootExpression.SearchParamTableExpressions.Count > 0)
            {
                _queryShapePositions.Add((StringBuilder.Length, false));
            }

            StringBuilder.AppendLine(); // do not include EOL into parameters hash line to get same behavior on Windows and Linux
            return hasParametersHash;
        }

        /// <summary>
        /// Marks parameters that were added after a specific point in time as SMART scope parameters.
        /// </summary>
        /// <param name="parametersBefore">The set of parameters that existed before the operation.</param>
        private void MarkNewParametersAsSmartScopeParameter(IReadOnlyCollection<SqlParameter> parametersBefore)
        {
            foreach (var param in Parameters.ParametersToHash.Except(parametersBefore))
            {
                Parameters.MarkAsSmartScopeParameter(param);
            }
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
                        HandleTableKindIncludeLimit(context);
                        break;

                    case SearchParamTableExpressionKind.IncludeUnionAll:
                        HandleTableKindIncludeUnionAll(context);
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
                    AppendHistoryClause(delimited, context.ResourceVersionTypes, searchParamTableExpression, null, specialCaseTableName);

                    if (specialCaseTableName.Equals(VLatest.Resource))
                    {
                        AppendDeletedClause(delimited, context.ResourceVersionTypes);
                    }

                    if (searchParamTableExpression.Predicate != null && !(searchParamTableExpression.Predicate is CompartmentSearchExpression))
                    {
                        delimited.BeginDelimitedElement();
                        searchParamTableExpression.Predicate.AcceptVisitor(searchParamTableExpression.QueryGenerator, GetContext());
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
                    var cte = predecessor.Name;
                    _ctes.Project(CteColumnSet.SidAndSortValue);
                    StringBuilder.Append("SELECT ")
                        .Append(VLatest.Resource.ResourceTypeId, null).Append(" AS T1, ")
                        .Append(VLatest.Resource.ResourceSurrogateId, null).Append(" AS Sid1, ")
                        .Append(cte).AppendLine(".SortValue")
                        .Append("FROM ").AppendLine(searchParamTableExpression.QueryGenerator.Table)
                        .Append(_joinShift).Append("JOIN ").Append(cte)
                        .Append(" ON ").Append(VLatest.Resource.ResourceTypeId, null).Append(" = ").Append(cte).Append(".T1")
                        .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, null).Append(" = ").Append(cte).AppendLine(".Sid1");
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

                AppendSelectAsChainTargetJoinedTo(specialCaseTableName, joinOnChainTarget);
                _ctes.MarkChainTargetExposedSinceUnion();
            }
            else
            {
                AppendSelectAsChainTargetJoinedTo(searchParamTableExpression.QueryGenerator.Table, joinOnChainTarget: true);
            }

            if (UseAppendWithJoin()
                && searchParamTableExpression.ChainLevel == 0 && !IsInSortMode(context) && !context.SkipAppendIntersectionWithPredecessor)
            {
                AppendIntersectionWithPredecessorUsingInnerJoin(StringBuilder, searchParamTableExpression);
            }

            using (var delimited = StringBuilder.BeginDelimitedWhereClause())
            {
                AppendHistoryClause(delimited, context.ResourceVersionTypes, searchParamTableExpression, null, specialCaseTableName);

                if (specialCaseTableName.Equals(VLatest.Resource))
                {
                    AppendDeletedClause(delimited, context.ResourceVersionTypes);
                }

                // For smart request when we have union of all scopes ANDed with their respective search parameters
                // Like (ResourceType = x and searchParam1 = foo) Intersect (ResourceType = x and searchParam2 = doo) UNION (ResourceType = y and searchParam3 = goo) Intersect (ResourceType = y and searchParam4 = woo)
                // To get the intersection we need to AppendIntersectionWithPredecessor
                // if chainLevel > 0 or if in sort mode or if we need to simplify the query, the intersection is already handled in a JOIN
                if (searchParamTableExpression.ChainLevel == 0 && !IsInSortMode(context) && !UseAppendWithJoin() && !context.SkipAppendIntersectionWithPredecessor)
                {
                    AppendIntersectionWithPredecessor(delimited, searchParamTableExpression);
                }

                if (searchParamTableExpression.Predicate != null)
                {
                    delimited.BeginDelimitedElement();
                    CheckForIdentifierSearchParams(searchParamTableExpression.Predicate);
                    searchParamTableExpression.Predicate.AcceptVisitor(searchParamTableExpression.QueryGenerator, GetContext());
                }
            }
        }

        private void AppendSelectAsChainTargetJoinedTo(Table table, bool joinOnChainTarget)
        {
            _ctes.BindToPredecessor(joinOnChainTarget);
            _ctes.Project(CteColumnSet.SidAndChainTarget);
            StringBuilder.Append("SELECT T1, Sid1, ")
                .Append(VLatest.Resource.ResourceTypeId, null).Append(" AS T2, ")
                .Append(VLatest.Resource.ResourceSurrogateId, null).AppendLine(" AS Sid2")
                .Append("FROM ").AppendLine(table)
                .Append(_joinShift).Append("JOIN ").Append(RestrictingPredecessorOfCurrent.Name)
                .Append(" ON ").Append(VLatest.Resource.ResourceTypeId, null).Append(" = ").Append(joinOnChainTarget ? "T2" : "T1")
                .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, null).Append(" = ").AppendLine(joinOnChainTarget ? "Sid2" : "Sid1");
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
                var cte = predecessor.Name;
                StringBuilder.Append(_joinShift).Append("JOIN ").Append(cte)
                    .Append(" ON ").Append(VLatest.Resource.ResourceTypeId, null).Append(" = ").Append(cte).Append(".T1")
                    .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, null).Append(" = ").Append(cte).AppendLine(".Sid1");
            }

            using (var delimited = StringBuilder.BeginDelimitedWhereClause())
            {
                AppendHistoryClause(delimited, context.ResourceVersionTypes);
                AppendDeletedClause(delimited, context.ResourceVersionTypes);
                if (searchParamTableExpression.Predicate != null)
                {
                    delimited.BeginDelimitedElement();
                    searchParamTableExpression.Predicate.AcceptVisitor(ResourceTableSearchParameterQueryGenerator.Instance, GetContext());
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
                    AppendHistoryClause(delimited, context.ResourceVersionTypes, searchParamTableExpression);

                    delimited.BeginDelimitedElement();
                    searchParamTableExpression.Predicate.AcceptVisitor(searchParamTableExpression.QueryGenerator, GetContext());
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
                StringBuilder.Append(VLatest.ReferenceSearchParam.ResourceTypeId, _referenceSourceTableAlias).Append(" AS ").Append(chainedExpression.Reversed ? "T2" : "T1").Append(", ");
                StringBuilder.Append(VLatest.ReferenceSearchParam.ResourceSurrogateId, _referenceSourceTableAlias).Append(" AS ").Append(chainedExpression.Reversed ? "Sid2" : "Sid1").Append(", ");
            }
            else
            {
                StringBuilder.Append("T1, Sid1, ");
            }

            StringBuilder
                .Append(VLatest.Resource.ResourceTypeId, chainedExpression.Reversed && searchParamTableExpression.ChainLevel > 1 ? _referenceSourceTableAlias : _referenceTargetResourceTableAlias).Append(" AS ").Append(chainedExpression.Reversed && searchParamTableExpression.ChainLevel == 1 ? "T1, " : "T2, ")
                .Append(VLatest.Resource.ResourceSurrogateId, chainedExpression.Reversed && searchParamTableExpression.ChainLevel > 1 ? _referenceSourceTableAlias : _referenceTargetResourceTableAlias).Append(" AS ").AppendLine(chainedExpression.Reversed && searchParamTableExpression.ChainLevel == 1 ? "Sid1 " : "Sid2 ")
                .Append("FROM ").Append(VLatest.ReferenceSearchParam).Append(' ').AppendLine(_referenceSourceTableAlias)
                .Append(_joinShift).Append("JOIN ").Append(VLatest.Resource).Append(' ').Append(_referenceTargetResourceTableAlias)
                .Append(" ON ").Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, _referenceSourceTableAlias).Append(" = ").Append(VLatest.Resource.ResourceTypeId, _referenceTargetResourceTableAlias)
                .Append(" AND ").Append(VLatest.ReferenceSearchParam.ReferenceResourceId, _referenceSourceTableAlias).Append(" = ").AppendLine(VLatest.Resource.ResourceId, _referenceTargetResourceTableAlias);

            // For reverse chaining, if there is a parameter on the _id search parameter, we need another join to get the resource ID of the reference source (all we have is the surrogate ID at this point)
            bool expressionOnTargetHandledBySecondJoin = chainedExpression.ExpressionOnTarget != null && chainedExpression.Reversed && chainedExpression.ExpressionOnTarget.AcceptVisitor(ExpressionContainsParameterVisitor.Instance, SearchParameterNames.Id);
            if (expressionOnTargetHandledBySecondJoin)
            {
                const string referenceSourceResourceTableAlias = "refSourceResource";
                StringBuilder.Append(_joinShift).Append("JOIN ").Append(VLatest.Resource).Append(' ').Append(referenceSourceResourceTableAlias)
                    .Append(" ON ").Append(VLatest.Resource.ResourceTypeId, _referenceSourceTableAlias).Append(" = ").Append(VLatest.Resource.ResourceTypeId, referenceSourceResourceTableAlias)
                    .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, _referenceSourceTableAlias).Append(" = ").Append(VLatest.Resource.ResourceSurrogateId, referenceSourceResourceTableAlias)
                    .Append(" AND ");
                chainedExpression.ExpressionOnTarget.AcceptVisitor(ResourceTableSearchParameterQueryGenerator.Instance, GetContext(referenceSourceResourceTableAlias));
                StringBuilder.AppendLine();
            }

            if (searchParamTableExpression.ChainLevel > 1)
            {
                StringBuilder.Append(_joinShift).Append("JOIN ").Append(RestrictingPredecessorOfCurrent.Name)
                    .Append(" ON ").Append(VLatest.Resource.ResourceTypeId, chainedExpression.Reversed ? _referenceTargetResourceTableAlias : _referenceSourceTableAlias).Append(" = ").Append("T2")
                    .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, chainedExpression.Reversed ? _referenceTargetResourceTableAlias : _referenceSourceTableAlias).Append(" = ").AppendLine("Sid2");
            }

            // since we are in chain table expression, we know the Table is the ReferenceSearchParam table
            else if (UseAppendWithJoin())
            {
                AppendIntersectionWithPredecessorUsingInnerJoin(StringBuilder, searchParamTableExpression, chainedExpression.Reversed ? _referenceTargetResourceTableAlias : _referenceSourceTableAlias);
            }

            using (var delimited = StringBuilder.BeginDelimitedWhereClause())
            {
                delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.SearchParamId, _referenceSourceTableAlias)
                    .Append(" = ").Append(Parameters.AddParameter(VLatest.ReferenceSearchParam.SearchParamId, Model.GetSearchParamId(chainedExpression.ReferenceSearchParameter.Url), true));

                // We should remove IsHistory from ReferenceSearchParam (Source) only but keep on Resource (Target)
                AppendHistoryClause(delimited, context.ResourceVersionTypes, null, _referenceTargetResourceTableAlias);
                AppendDeletedClause(delimited, context.ResourceVersionTypes, _referenceTargetResourceTableAlias);

                delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.ResourceTypeId, _referenceSourceTableAlias)
                    .Append(" IN (")
                    .Append(string.Join(", ", chainedExpression.ResourceTypes.Select(x => Parameters.AddParameter(VLatest.ReferenceSearchParam.ResourceTypeId, Model.GetResourceTypeId(x), true))))
                    .Append(")");

                delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, _referenceSourceTableAlias)
                    .Append(" IN (")
                    .Append(string.Join(", ", chainedExpression.TargetResourceTypes.Select(x => Parameters.AddParameter(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, Model.GetResourceTypeId(x), true))))
                    .Append(")");

                if (searchParamTableExpression.ChainLevel == 1 && !UseAppendWithJoin())
                {
                    // if > 1, the intersection is handled by the JOIN
                    AppendIntersectionWithPredecessor(delimited, searchParamTableExpression, chainedExpression.Reversed ? _referenceTargetResourceTableAlias : _referenceSourceTableAlias);
                }

                if (chainedExpression.ExpressionOnTarget != null && !expressionOnTargetHandledBySecondJoin)
                {
                    delimited.BeginDelimitedElement();
                    chainedExpression.ExpressionOnTarget.AcceptVisitor(ResourceTableSearchParameterQueryGenerator.Instance, GetContext(chainedExpression.Reversed ? _referenceSourceTableAlias : _referenceTargetResourceTableAlias));
                }

                if (chainedExpression.ExpressionOnSource != null)
                {
                    delimited.BeginDelimitedElement();
                    chainedExpression.ExpressionOnSource.AcceptVisitor(ResourceTableSearchParameterQueryGenerator.Instance, GetContext(chainedExpression.Reversed ? _referenceTargetResourceTableAlias : _referenceSourceTableAlias));
                }

                // The root compartment filter only restricts the returned resources. Each chain link introduces a new
                // resource (the reference source for _has, the reference target for a forward chain) whose search
                // predicates would otherwise be evaluated across every compartment, turning the outer result into an
                // oracle over out-of-compartment data. Authorize that resource exactly as _include/_revinclude do.
                if (_rootExpression.SmartCompartmentMembership != null)
                {
                    AppendSmartCompartmentCandidatePredicate(
                        delimited.BeginDelimitedElement(),
                        chainedExpression.Reversed ? _referenceSourceTableAlias : _referenceTargetResourceTableAlias,
                        candidateIsResourceTable: !chainedExpression.Reversed);
                }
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

            var table = !includeExpression.Reversed ? _referenceTargetResourceTableAlias : _referenceSourceTableAlias;

            StringBuilder.Append(VLatest.Resource.ResourceTypeId, table).Append(" AS T1, ")
                .Append(VLatest.Resource.ResourceSurrogateId, table);

            // Always project IsPartial to maintain consistent column count across UNION branches
            StringBuilder.AppendLine(" AS Sid1, 0 AS IsMatch, 0 AS IsPartial ");

            StringBuilder.Append("FROM ").Append(VLatest.ReferenceSearchParam).Append(' ').AppendLine(_referenceSourceTableAlias)
                .Append(_joinShift).Append("JOIN ").Append(VLatest.Resource).Append(' ').Append(_referenceTargetResourceTableAlias)
                .Append(" ON ").Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, _referenceSourceTableAlias).Append(" = ").Append(VLatest.Resource.ResourceTypeId, _referenceTargetResourceTableAlias)
                .Append(" AND ").Append(VLatest.ReferenceSearchParam.ReferenceResourceId, _referenceSourceTableAlias).Append(" = ").AppendLine(VLatest.Resource.ResourceId, _referenceTargetResourceTableAlias);

            using (var delimited = StringBuilder.BeginDelimitedWhereClause())
            {
                if (!includeExpression.WildCard)
                {
                    delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.SearchParamId, _referenceSourceTableAlias)
                        .Append(" = ").Append(Parameters.AddParameter(VLatest.ReferenceSearchParam.SearchParamId, Model.GetSearchParamId(includeExpression.ReferenceSearchParameter.Url), true));

                    if (includeExpression.TargetResourceType != null)
                    {
                        delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, _referenceSourceTableAlias)
                            .Append(" = ").Append(Parameters.AddParameter(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, Model.GetResourceTypeId(includeExpression.TargetResourceType), true));
                    }
                    else
                    {
                        AppendAllowedResourceTypesByScopeFilter(delimited, includeExpression);
                    }
                }
                else
                {
                    AppendAllowedResourceTypesByScopeFilter(delimited, includeExpression);
                }

                // We should remove IsHistory from ReferenceSearchParam (Source) only but keep on Resource (Target)
                AppendHistoryClause(delimited, context.ResourceVersionTypes, null, _referenceTargetResourceTableAlias);

                AppendDeletedClause(delimited, context.ResourceVersionTypes, _referenceTargetResourceTableAlias);

                table = !includeExpression.Reversed ? _referenceSourceTableAlias : _referenceTargetResourceTableAlias;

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
                    delimited.BeginDelimitedElement().Append(VLatest.ReferenceSearchParam.ResourceTypeId, _referenceSourceTableAlias)
                        .Append(" = ").Append(Parameters.AddParameter(VLatest.ReferenceSearchParam.ResourceTypeId, Model.GetResourceTypeId(includeExpression.SourceResourceType), true));
                }

                var includesContinuationToken = IncludesContinuationToken.FromString(context.IncludesContinuationToken);
                if (context.IsIncludesOperation && !IsIncludesCount(context) && includesContinuationToken?.IncludeResourceTypeId != null && includesContinuationToken?.IncludeResourceSurrogateId != null)
                {
                    var tableAlias = includeExpression.Reversed ? _referenceSourceTableAlias : _referenceTargetResourceTableAlias;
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

                if (includeExpression.AllowedResourceTypesByScope != null && _ctes.SmartScopeResult is CteId smartScope)
                {
                    var scopeForSmartV2 = delimited.BeginDelimitedElement()
                        .Append("EXISTS (SELECT * FROM ").Append(smartScope.Name).Append(" WHERE ");
                    if (!includeExpression.Reversed)
                    {
                        scopeForSmartV2.Append(VLatest.ReferenceSearchParam.ReferenceResourceTypeId, _referenceSourceTableAlias).Append(" = T1 AND ")
                            .Append(VLatest.Resource.ResourceSurrogateId, _referenceTargetResourceTableAlias).Append(" = Sid1)");
                    }
                    else
                    {
                        scopeForSmartV2.Append(VLatest.ReferenceSearchParam.ResourceTypeId, _referenceSourceTableAlias).Append(" = T1 AND ")
                            .Append(VLatest.ReferenceSearchParam.ResourceSurrogateId, _referenceSourceTableAlias).Append(" = Sid1)");
                    }
                }

                if (_rootExpression.SmartCompartmentMembership != null)
                {
                    AppendSmartCompartmentCandidatePredicate(
                        delimited.BeginDelimitedElement(),
                        includeExpression.Reversed ? _referenceSourceTableAlias : _referenceTargetResourceTableAlias,
                        candidateIsResourceTable: !includeExpression.Reversed);
                }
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

        private void AppendAllowedResourceTypesByScopeFilter(in IndentedStringBuilder.DelimitedScope delimited, IncludeExpression includeExpression)
        {
            // AllowedResourceTypesByScope - types allowed by SMART scopes on this request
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
            delimited.BeginDelimitedElement().Append(column, _referenceSourceTableAlias)
                .Append(" IN (")
                .Append(string.Join(", ", includeExpression.AllowedResourceTypesByScope.Select(x => Parameters.AddParameter(column, Model.GetResourceTypeId(x), true))))
                .Append(")");
        }

        private void AppendSmartCompartmentCandidatePredicate(
            IndentedStringBuilder scope,
            string candidateTableAlias,
            bool candidateIsResourceTable)
        {
            const string membershipAlias = "smartCompartmentMembership";
            const string rootAlias = "smartCompartmentRoot";

            SmartCompartmentMembershipContext membership = _rootExpression.SmartCompartmentMembership;
            var candidateResourceTypeId = candidateIsResourceTable
                ? VLatest.Resource.ResourceTypeId
                : VLatest.ReferenceSearchParam.ResourceTypeId;
            var candidateResourceSurrogateId = candidateIsResourceTable
                ? VLatest.Resource.ResourceSurrogateId
                : VLatest.ReferenceSearchParam.ResourceSurrogateId;

            object compartmentResourceTypeId = Parameters.AddParameter(
                VLatest.Resource.ResourceTypeId,
                Model.GetResourceTypeId(membership.CompartmentResourceType),
                true);
            object compartmentResourceId = Parameters.AddParameter(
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
                        membership.SharedResourceTypes.Select(resourceType => Parameters.AddParameter(
                            VLatest.Resource.ResourceTypeId,
                            Model.GetResourceTypeId(resourceType),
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
                        .Append(Parameters.AddParameter(
                            VLatest.ReferenceSearchParam.ResourceTypeId,
                            Model.GetResourceTypeId(rule.ResourceType),
                            true))
                        .Append(" AND ")
                        .Append(VLatest.ReferenceSearchParam.SearchParamId, membershipAlias)
                        .Append(" IN (")
                        .Append(string.Join(
                            ", ",
                            rule.SearchParameterUrls.Select(url => Parameters.AddParameter(
                                VLatest.ReferenceSearchParam.SearchParamId,
                                Model.GetSearchParamId(url),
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

                    object ruleResourceTypeId = Parameters.AddParameter(
                        VLatest.Resource.ResourceTypeId,
                        Model.GetResourceTypeId(rule.ResourceType),
                        true);
                    object ruleSearchParamId = Parameters.AddParameter(
                        VLatest.ReferenceSearchParam.SearchParamId,
                        Model.GetSearchParamId(new Uri(rule.ReferenceSearchParameterUrl)),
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

        private void HandleTableKindIncludeLimit(SearchOptions context)
        {
            if (IsIncludesCount(context))
            {
                // A count must not be limited; pass the included resources through unchanged.
                StringBuilder.Append("SELECT T1, Sid1, IsMatch, IsPartial FROM ").AppendLine(_ctes.Current.Id.Previous.Name);
                return;
            }

            StringBuilder.Append("SELECT DISTINCT TOP (")
                .Append(Parameters.AddParameter(context.IncludeCount + 1, includeInHash: false))
                .Append(") T1, Sid1, IsMatch, ");

            StringBuilder.Append("CASE WHEN count_big(*) over() > ")
                .Append(Parameters.AddParameter(context.IncludeCount, true))
                .AppendLine(" THEN 1 ELSE 0 END AS IsPartial ");

            StringBuilder.Append("FROM ").AppendLine(_ctes.Current.Id.Previous.Name);
            if (!context.IsIncludesOperation)
            {
                // the 'original' include cte is not in the union, but this new layer is instead
                _ctes.AddIncludeResult();
            }
            else
            {
                StringBuilder.AppendLine("ORDER BY T1 ASC, Sid1 ASC");
            }
        }

        private void HandleTableKindIncludeUnionAll(SearchOptions context)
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
                        StringBuilder.AppendLine("UNION ALL");
                    }

                    StringBuilder.Append("SELECT T1, Sid1, IsMatch, IsPartial ");
                    AppendFromIncludeCteExcludingMatches(includeCte);
                }

                return;
            }

            StringBuilder.Append("SELECT T1, Sid1, IsMatch, IsPartial ");

            bool sortValueNeeded = IsSortValueNeeded(context);

            // The includes operation does not contain matched resources, so no sort value is needed.
            if (sortValueNeeded && !context.IsIncludesOperation)
            {
                StringBuilder.AppendLine(", SortValue");
            }
            else
            {
                StringBuilder.AppendLine();
            }

            // Excluding a cte for matched resources for $includes operation.
            var rootCte = _ctes.MainSelect?.Name;
            var skip = 0;
            if (context.IsIncludesOperation)
            {
                rootCte = _ctes.IncludeResults.Count > 0 ? _ctes.IncludeResults[0].Name : null;
                skip = rootCte == null ? 0 : 1;
            }

            StringBuilder.Append("FROM ").AppendLine(rootCte);

            foreach (var includeCte in _ctes.IncludeResults.Skip(skip).Select(id => id.Name))
            {
                StringBuilder.AppendLine("UNION ALL");
                StringBuilder.Append("SELECT T1, Sid1, IsMatch, IsPartial");
                if (sortValueNeeded && !context.IsIncludesOperation)
                {
                    StringBuilder.AppendLine(", NULL as SortValue ");
                }
                else
                {
                    StringBuilder.AppendLine();
                }

                AppendFromIncludeCteExcludingMatches(includeCte);
            }
        }

        // Matched results should be excluded from included CTEs
        private void AppendFromIncludeCteExcludingMatches(string includeCte)
        {
            var mainSelect = _ctes.MainSelect?.Name;
            StringBuilder.Append("FROM ").Append(includeCte)
                .Append(" WHERE NOT EXISTS (SELECT * FROM ").Append(mainSelect)
                .Append(" WHERE ").Append(mainSelect).Append(".Sid1 = ").Append(includeCte).Append(".Sid1")
                .Append(" AND ").Append(mainSelect).Append(".T1 = ").Append(includeCte).AppendLine(".T1)");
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
                    AppendIntersectionWithPredecessorUsingInnerJoin(StringBuilder, searchParamTableExpression);
                }

                using (var delimited = StringBuilder.BeginDelimitedWhereClause())
                {
                    AppendHistoryClause(delimited, context.ResourceVersionTypes, searchParamTableExpression);
                    AppendMinOrMax(delimited, context);

                    if (searchParamTableExpression.Predicate != null)
                    {
                        delimited.BeginDelimitedElement();
                        searchParamTableExpression.Predicate.AcceptVisitor(searchParamTableExpression.QueryGenerator, GetContext());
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
                        AppendIntersectionWithPredecessor(delimited, searchParamTableExpression);
                    }
                }
            }
        }

        private SearchParameterQueryGeneratorContext GetContext(string tableAlias = null)
        {
            return new SearchParameterQueryGeneratorContext(StringBuilder, Parameters, Model, _schemaInfo, isAsyncOperation: _isAsyncOperation, tableAlias);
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

            AppendUnionAllAggregateCte(legs, CteRole.UnionAggregate);

            // check for a previous union all, and if so, join the new union all with the previous one
            if (_ctes.UnionResult is CteId previousUnion)
            {
                AppendJoinWithPreviousUnionAggregate(previousUnion);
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
            AppendUnionAllAggregateCte(legs, CteRole.SmartScopeAggregate);

            // check for a previous union all, and if so, join the new union all with the previous one
            if (!skipJoinFromPreviousUnions && _ctes.UnionResult is CteId previousUnion)
            {
                AppendJoinWithPreviousUnionAggregate(previousUnion);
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

        private void AppendUnionAllAggregateCte(List<CteId> legs, CteRole role)
        {
            _ctes.Open(role, members: legs);
            for (var index = 0; index < legs.Count; index++)
            {
                using (StringBuilder.Indent())
                {
                    StringBuilder.Append("SELECT * FROM ").Append(legs[index].Name);

                    if (index < legs.Count - 1)
                    {
                        StringBuilder.AppendLine();
                        StringBuilder.Append("UNION ALL ");
                    }
                }
            }

            StringBuilder.AppendLine();
            _ctes.Close();
        }

        private void AppendJoinWithPreviousUnionAggregate(CteId previousUnion)
        {
            var prevUnionAggregateTableName = previousUnion.Name;
            var currentUnionAggregateTableName = _ctes.Current.Name;

            _ctes.Open(CteRole.UnionJoin);
            _ctes.Project(CteColumnSet.Sid);

            using (StringBuilder.Indent())
            {
                StringBuilder.Append("SELECT ").Append(prevUnionAggregateTableName + ".T1, ").Append(prevUnionAggregateTableName + ".Sid1")
                .AppendLine()
                .Append("FROM ").Append(prevUnionAggregateTableName)
                .AppendLine()
                .Append(_joinShift).Append("JOIN ").Append(currentUnionAggregateTableName)
                .Append(" ON ").Append(prevUnionAggregateTableName + ".T1").Append(" = ").Append(currentUnionAggregateTableName + ".T1")
                .Append(" AND ").Append(prevUnionAggregateTableName + ".Sid1").Append(" = ").Append(currentUnionAggregateTableName + ".Sid1")
                .AppendLine();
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

        private void AppendIntersectionWithPredecessor(IndentedStringBuilder.DelimitedScope delimited, SearchParamTableExpression searchParamTableExpression, string tableAlias = null)
        {
            if (_ctes.Current.RestrictingPredecessor is CteId predecessor)
            {
                delimited.BeginDelimitedElement();

                bool intersectWithFirst = (searchParamTableExpression.Kind == SearchParamTableExpressionKind.Chain ? searchParamTableExpression.ChainLevel - 1 : searchParamTableExpression.ChainLevel) == 0;

                StringBuilder.Append("EXISTS (SELECT * FROM ").Append(predecessor.Name)
                    .Append(" WHERE ").Append(VLatest.Resource.ResourceTypeId, tableAlias).Append(" = ").Append(intersectWithFirst ? "T1" : "T2")
                    .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, tableAlias).Append(" = ").Append(intersectWithFirst ? "Sid1" : "Sid2")
                    .Append(')');
            }
        }

        private void AppendIntersectionWithPredecessorUsingInnerJoin(IndentedStringBuilder sb, SearchParamTableExpression searchParamTableExpression, string tableAlias = null)
        {
            if (_ctes.Current.RestrictingPredecessor is CteId predecessor)
            {
                bool intersectWithFirst = (searchParamTableExpression.Kind == SearchParamTableExpressionKind.Chain ? searchParamTableExpression.ChainLevel - 1 : searchParamTableExpression.ChainLevel) == 0;

                // To simplify query plan generation, if we are intersecting with the Reference search param table, we will use an inner join
                // rather than an EXISTS clause.  We have see that this significanlty reduces the query plan generation time for
                // complex queries
                sb.Append(_joinShift).Append("JOIN ");
                bool restartsChain = searchParamTableExpression.Kind == SearchParamTableExpressionKind.Chain && searchParamTableExpression.ChainLevel == 1;
                bool filtersChainSources = searchParamTableExpression.ChainLevel == 0 && _ctes[predecessor].ExposesChainTarget;
                if (_enableChainSourceDeduplication && (restartsChain || filtersChainSources))
                {
                    // Independent chains and root-level filters intersect on source existence, not on a chain's target.
                    // Project unique source keys so the predecessor's matching references cannot multiply this table.
                    sb.Append("(SELECT DISTINCT T1, Sid1 FROM ").Append(predecessor.Name).Append(") predecessor");
                }
                else
                {
                    sb.Append(predecessor.Name);
                }

                sb.Append(" ON ").Append(VLatest.Resource.ResourceTypeId, tableAlias).Append(" = ").Append(intersectWithFirst ? "T1" : "T2")
                    .Append(" AND ").Append(VLatest.Resource.ResourceSurrogateId, tableAlias).Append(" = ").Append(intersectWithFirst ? "Sid1" : "Sid2")
                    .AppendLine();
            }
        }

        private void AppendDeletedClause(in IndentedStringBuilder.DelimitedScope delimited, ResourceVersionType resourceVersionType, string tableAlias = null)
        {
            if (resourceVersionType.HasFlag(ResourceVersionType.Latest) && !resourceVersionType.HasFlag(ResourceVersionType.SoftDeleted))
            {
                delimited.BeginDelimitedElement();
                StringBuilder.Append(VLatest.Resource.IsDeleted, tableAlias).Append(" = 0 ");
            }
            else if (resourceVersionType.HasFlag(ResourceVersionType.SoftDeleted) && !resourceVersionType.HasFlag(ResourceVersionType.Latest))
            {
                delimited.BeginDelimitedElement();
                StringBuilder.Append(VLatest.Resource.IsDeleted, tableAlias).Append(" = 1 ");
            }
        }

        private void AppendHistoryClause(in IndentedStringBuilder.DelimitedScope delimited, ResourceVersionType resourceVersionType, SearchParamTableExpression expression = null, string tableAlias = null, string specialCaseTableName = null)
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
                StringBuilder.Append(VLatest.Resource.IsHistory, tableAlias).Append(" = 0 ");
            }
            else if (resourceVersionType.HasFlag(ResourceVersionType.History) && !resourceVersionType.HasFlag(ResourceVersionType.Latest))
            {
                delimited.BeginDelimitedElement();
                StringBuilder.Append(VLatest.Resource.IsHistory, tableAlias).Append(" = 1 ");
            }
        }

        private void AppendMinOrMax(in IndentedStringBuilder.DelimitedScope delimited, SearchOptions context)
        {
            if (_schemaInfo.Current < SchemaVersionConstants.AddMinMaxForDateAndStringSearchParamVersion)
            {
                return;
            }

            delimited.BeginDelimitedElement();
            if (context.Sort[0].sortOrder == SortOrder.Ascending)
            {
                StringBuilder.Append(VLatest.StringSearchParam.IsMin, tableAlias: null).Append(" = 1");
            }
            else if (context.Sort[0].sortOrder == SortOrder.Descending)
            {
                StringBuilder.Append(VLatest.StringSearchParam.IsMax, tableAlias: null).Append(" = 1");
            }
        }

        /// <summary>
        /// A count over an $includes operation counts the distinct included resources of the whole original search.
        /// It ignores the includes continuation token (match page, include cursor, page sizes), the limits and the sort.
        /// </summary>
        private static bool IsIncludesCount(SearchOptions context) => context.CountOnly && context.IsIncludesOperation;

        private static bool IsPrimaryKeySort(SearchOptions searchOptions)
        {
            return searchOptions.Sort.All(s => s.searchParameterInfo.Name is SearchParameterNames.ResourceType or SearchParameterNames.LastUpdated);
        }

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

        /// <summary>
        /// We are looking for 3 conditions to add the OptimizeForUnknownClause:
        /// 1. Has an include expression
        /// 2. Has an identifier search
        /// 3. Has at least one more search parameter
        /// </summary>
        /// <returns>True if all condition are met</returns>
        private bool AddOptimizeForUnknownClause()
        {
            return HasIncludeExpressions && _hasIdentifier && (_searchParamCount >= 2);
        }

        private void CheckForIdentifierSearchParams(Expression predicate)
        {
            var searchParameterExpressionPredicate = predicate as SearchParameterExpression;
            if (searchParameterExpressionPredicate != null)
            {
                _searchParamCount++;
                if (searchParameterExpressionPredicate.Parameter.Name == KnownQueryParameterNames.Identifier)
                {
                    _hasIdentifier = true;
                }
            }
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

        /// <summary>
        /// A visitor to determine if there are any references to a search parameter in an expression.
        /// </summary>
        private class ExpressionContainsParameterVisitor : DefaultExpressionVisitor<string, bool>
        {
            public static readonly ExpressionContainsParameterVisitor Instance = new ExpressionContainsParameterVisitor();

            private ExpressionContainsParameterVisitor()
                : base((acc, curr) => acc || curr)
            {
            }

            public override bool VisitSearchParameter(SearchParameterExpression expression, string context) => string.Equals(expression.Parameter.Code, context, StringComparison.Ordinal);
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
