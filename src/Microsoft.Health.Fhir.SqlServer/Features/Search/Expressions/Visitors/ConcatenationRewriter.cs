// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Diagnostics;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors
{
    /// <summary>
    /// An abstract rewriter to rewrite a table expression into a concatenation of two table expressions,
    /// or, when <see cref="RewrittenPredicateSubsumesOriginal"/> is true and the table expression contains a SMART v2
    /// scope union, to replace it with its rewritten form.
    /// </summary>
    internal abstract class ConcatenationRewriter : SqlExpressionRewriterWithInitialContext<object>
    {
        private readonly IExpressionVisitor<object, bool> _booleanScout;
        private readonly ExpressionRewriter<object> _rewritingScout;

        protected ConcatenationRewriter(IExpressionVisitor<object, bool> scout)
        {
            EnsureArg.IsNotNull(scout, nameof(scout));
            _booleanScout = scout;
        }

        protected ConcatenationRewriter(ExpressionRewriter<object> scout)
        {
            EnsureArg.IsNotNull(scout, nameof(scout));
            _rewritingScout = scout;
        }

        /// <summary>
        /// Gets a value indicating whether the rewritten predicate matches every row the original predicate matches.
        /// When true, a table expression containing a SMART v2 scope union is replaced by its rewritten form instead of
        /// being split into an original and a concatenation table expression.
        /// </summary>
        protected virtual bool RewrittenPredicateSubsumesOriginal => false;

        public override Expression VisitSqlRoot(SqlRootExpression expression, object context)
        {
            if (expression.SearchParamTableExpressions.Count == 0)
            {
                return expression;
            }

            List<SearchParamTableExpression> newTableExpressions = null;
            for (var i = 0; i < expression.SearchParamTableExpressions.Count; i++)
            {
                SearchParamTableExpression searchParamTableExpression = expression.SearchParamTableExpressions[i];
                bool found = false;

                switch (searchParamTableExpression.Kind)
                {
                    case SearchParamTableExpressionKind.Chain:
                    case SearchParamTableExpressionKind.Include:
                    case SearchParamTableExpressionKind.Sort:
                    case SearchParamTableExpressionKind.All:
                        // The expressions contained within a ChainExpression, IncludeExpression, SortExpression, AllExpression
                        // have been promoted to SearchParamTableExpressions in this list and are not considered.
                        break;

                    default:
                        if (_rewritingScout != null)
                        {
                            var newPredicate = searchParamTableExpression.Predicate.AcceptVisitor(_rewritingScout, null);
                            if (!ReferenceEquals(newPredicate, searchParamTableExpression.Predicate))
                            {
                                found = true;
                                searchParamTableExpression = new SearchParamTableExpression(searchParamTableExpression.QueryGenerator, newPredicate, searchParamTableExpression.Kind, searchParamTableExpression.ChainLevel);
                            }
                        }
                        else
                        {
                            found = searchParamTableExpression.Predicate.AcceptVisitor(_booleanScout, null);
                        }

                        break;
                }

                if (found)
                {
                    EnsureAllocatedAndPopulated(ref newTableExpressions, expression.SearchParamTableExpressions, i);

                    if (RewrittenPredicateSubsumesOriginal
                        && searchParamTableExpression.HasUnionAllExpression()
                        && searchParamTableExpression.HasSmartV2UnionExpression())
                    {
                        // A SMART scope union is emitted as its own set of CTEs rather than as a concatenation,
                        // so keeping both copies would generate a set of CTEs that is never referenced.
                        newTableExpressions.Add(RewriteTable(searchParamTableExpression, searchParamTableExpression.Kind, context));
                    }
                    else
                    {
                        newTableExpressions.Add(searchParamTableExpression);
                        newTableExpressions.Add(RewriteTable(searchParamTableExpression, SearchParamTableExpressionKind.Concatenation, context));
                    }
                }
                else
                {
                    newTableExpressions?.Add(searchParamTableExpression);
                }
            }

            if (newTableExpressions == null)
            {
                return expression;
            }

            return new SqlRootExpression(newTableExpressions, expression.ResourceTableExpressions);
        }

        public override Expression VisitTable(SearchParamTableExpression searchParamTableExpression, object context)
        {
            return RewriteTable(searchParamTableExpression, SearchParamTableExpressionKind.Concatenation, context);
        }

        private SearchParamTableExpression RewriteTable(SearchParamTableExpression searchParamTableExpression, SearchParamTableExpressionKind kind, object context)
        {
            var predicate = searchParamTableExpression.Predicate.AcceptVisitor(this, context);

            Debug.Assert(predicate != searchParamTableExpression.Predicate, "expecting table expression to have been rewritten");

            return new SearchParamTableExpression(
                searchParamTableExpression.QueryGenerator,
                predicate,
                kind,
                searchParamTableExpression.ChainLevel);
        }
    }
}
