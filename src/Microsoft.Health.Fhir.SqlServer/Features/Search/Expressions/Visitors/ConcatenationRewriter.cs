// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors
{
    /// <summary>
    /// An abstract rewriter to rewrite a table expression into a concatenation of two table expressions.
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

                    if (searchParamTableExpression.HasUnionAllExpression())
                    {
                        // A union is generated as one group of CTEs, so its concatenation is expressed as additional union legs.
                        newTableExpressions.Add(ConcatenateUnionLegs(searchParamTableExpression, context));
                    }
                    else
                    {
                        newTableExpressions.Add(searchParamTableExpression);
                        newTableExpressions.Add((SearchParamTableExpression)searchParamTableExpression.AcceptVisitor(this, context));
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

        private SearchParamTableExpression ConcatenateUnionLegs(SearchParamTableExpression carrier, object context)
        {
            UnionExpression union = carrier.Predicate as UnionExpression
                ?? ((IExpressionsContainer)carrier.Predicate).Expressions.OfType<UnionExpression>().Single();

            var legs = new List<Expression>(union.Expressions.Count * 2);
            foreach (Expression leg in union.Expressions)
            {
                legs.AddRange(ConcatenateLeg(leg, union.IsSmartV2UnionExpressionForScopesSearchParameters, context));
            }

            var concatenatedUnion = new UnionExpression(union.Operator, legs)
            {
                IsSmartV2UnionExpressionForScopesSearchParameters = union.IsSmartV2UnionExpressionForScopesSearchParameters,
            };

            Expression predicate = concatenatedUnion;
            if (carrier.Predicate is MultiaryExpression container)
            {
                predicate = new MultiaryExpression(
                    container.MultiaryOperation,
                    container.Expressions.Select(e => ReferenceEquals(e, union) ? concatenatedUnion : e).ToList())
                {
                    IsSmartV2UnionExpressionForScopesSearchParameters = container.IsSmartV2UnionExpressionForScopesSearchParameters,
                };
            }

            return new SearchParamTableExpression(carrier.QueryGenerator, predicate, carrier.Kind, carrier.ChainLevel);
        }

        // SMART AND legs emit one CTE per child, so splitting each rewritten child into an in-place UnionExpression stays linear in k instead of 2^k legs.
        private Expression[] ConcatenateLeg(Expression leg, bool isSmartUnion, object context)
        {
            if (isSmartUnion && leg is MultiaryExpression { MultiaryOperation: MultiaryOperator.And } and)
            {
                var children = new List<Expression>(and.Expressions.Count);
                if (!AppendConcatenatedAndChildren(and, children, context))
                {
                    return new[] { leg };
                }

                return new Expression[]
                {
                    new MultiaryExpression(MultiaryOperator.And, children)
                    {
                        IsSmartV2UnionExpressionForScopesSearchParameters = and.IsSmartV2UnionExpressionForScopesSearchParameters,
                    },
                };
            }

            Expression rewritten = leg.AcceptVisitor(this, context);
            return ReferenceEquals(rewritten, leg) ? new[] { leg } : new[] { leg, rewritten };
        }

        private bool AppendConcatenatedAndChildren(MultiaryExpression and, List<Expression> target, object context)
        {
            bool changed = false;

            foreach (Expression child in and.Expressions)
            {
                if (child is MultiaryExpression { MultiaryOperation: MultiaryOperator.And } nestedAnd)
                {
                    var flattened = new List<Expression>(nestedAnd.Expressions.Count);
                    if (AppendConcatenatedAndChildren(nestedAnd, flattened, context))
                    {
                        target.AddRange(flattened);
                        changed = true;
                    }
                    else
                    {
                        target.Add(child);
                    }

                    continue;
                }

                if (child is MultiaryExpression { MultiaryOperation: MultiaryOperator.Or })
                {
                    target.Add(child);
                    continue;
                }

                Expression rewritten = child.AcceptVisitor(this, context);
                if (ReferenceEquals(rewritten, child))
                {
                    target.Add(child);
                }
                else
                {
                    target.Add(Expression.Or(child, rewritten));
                    changed = true;
                }
            }

            return changed;
        }

        public override Expression VisitTable(SearchParamTableExpression searchParamTableExpression, object context)
        {
            var predicate = searchParamTableExpression.Predicate.AcceptVisitor(this, context);

            Debug.Assert(predicate != searchParamTableExpression.Predicate, "expecting table expression to have been rewritten for concatenation");

            return new SearchParamTableExpression(
                searchParamTableExpression.QueryGenerator,
                predicate,
                SearchParamTableExpressionKind.Concatenation,
                searchParamTableExpression.ChainLevel);
        }
    }
}
