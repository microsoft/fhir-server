// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Direction = Microsoft.Health.Fhir.Core.Features.Search.SortOrder;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification;

/// <summary>Checks search contracts on parsed statements before the relational evaluator runs them.</summary>
internal sealed class SqlContractVerifier : TSqlFragmentVisitor
{
    private readonly List<TSqlFragment> _nodes = [];

    public override void Visit(TSqlFragment node) => _nodes.Add(node);

    internal static TSqlScript Parse(string text)
    {
        using var reader = new StringReader(text);
        var script = new TSql170Parser(initialQuotedIdentifiers: true).Parse(reader, out var errors);
        if (errors.Count != 0)
        {
            Assert.Fail(string.Join("\n", errors.Select(e => $"{e.Line}:{e.Column} {e.Message}")) + "\n" + text);
        }

        return (TSqlScript)script;
    }

    internal static TSqlScript Verify(SearchStatement statement, SqlSearchPlan plan, PhysicalShape physical, TSqlScript parsed = null)
    {
        var script = parsed ?? Parse(statement.Text);
        var visitor = new SqlContractVerifier();
        script.Accept(visitor);
        visitor.Check(script, statement, plan, physical);
        return script;
    }

    private static string Text(TSqlFragment node) =>
        string.Concat(node.ScriptTokenStream.Skip(node.FirstTokenIndex).Take(node.LastTokenIndex - node.FirstTokenIndex + 1).Select(t => t.Text));

    private static string OutputName(SelectElement field) =>
        field is SelectScalarExpression { ColumnName: { } alias } ? alias.Value : Text(field);

    private static string[] Order(QueryExpression query) => query.OrderByClause.OrderByElements.Select(element =>
        Text(element.Expression) + (element.SortOrder == SortOrder.Descending ? " DESC" : " ASC")).ToArray();

    private static IEnumerable<string> ExpectedOrder(OrderAndPage page)
    {
        string direction = page.Order.Direction == Direction.Descending ? " DESC" : " ASC";
        return page.Order switch
        {
            OrderSpec.TypeThenSurrogate => ["T1" + direction, "Sid1" + direction],
            OrderSpec.Surrogate => ["Sid1" + direction, "T1 ASC"],
            OrderSpec.SearchValue when page.Phase == SortPhase.Valued => ["SortValue" + direction, "Sid1 ASC", "T1 ASC"],
            _ => ["Sid1 ASC", "T1 ASC"],
        };
    }

    private static IEnumerable<MatchFilter> Descendants(MatchFilter filter)
    {
        yield return filter;
        IEnumerable<MatchFilter> children = filter switch
        {
            MatchFilter.And group => group.Operands,
            MatchFilter.Or group => group.Operands,
            MatchFilter.Chain chain => [chain.Target],
            _ => [],
        };
        foreach (var child in children.SelectMany(Descendants))
        {
            yield return child;
        }
    }

    private IEnumerable<T> Within<T>(TSqlFragment parent)
        where T : TSqlFragment =>
        _nodes.OfType<T>().Where(n => n.FirstTokenIndex >= parent.FirstTokenIndex && n.LastTokenIndex <= parent.LastTokenIndex);

    private void Check(TSqlScript script, SearchStatement statement, SqlSearchPlan plan, PhysicalShape physical)
    {
        var batch = Assert.Single(script.Batches);
        var final = Assert.IsType<SelectStatement>(batch.Statements[^1]).QueryExpression;
        var ctes = _nodes.OfType<CommonTableExpression>().ToLookup(c => c.ExpressionName.Value, c => c.QueryExpression);
        var parameters = statement.Parameters.ToDictionary(p => p.ParameterName, p => p.Value);
        var references = _nodes.OfType<VariableReference>().Select(v => v.Name).Where(n => n != "@FilteredData").Distinct().ToArray();
        Assert.All(references, name => Assert.Matches(@"^@p\d+$", name));
        Assert.Equal(parameters.Keys.Order(), references.Order());
        foreach (var literal in _nodes.OfType<StringLiteral>())
        {
            Assert.True(literal.Value switch
            {
                "!" => _nodes.OfType<LikePredicate>().Any(like => like.EscapeExpression == literal),
                "%" or "x" => _nodes.OfType<BinaryExpression>().Any(add => add.BinaryExpressionType == BinaryExpressionType.Add && add.SecondExpression == literal),
                _ => false,
            });
        }

        Assert.Empty(_nodes.OfType<SelectStarExpression>());
        Assert.DoesNotContain(_nodes.OfType<InPredicate>(), predicate => predicate.NotDefined);
        Assert.DoesNotMatch(@"\b1\s*=\s*1\s+AND\s+1\s*=\s*1\b", statement.Text);
        foreach (var select in _nodes.OfType<QuerySpecification>())
        {
            if (select.TopRowFilter != null)
            {
                Assert.NotNull(select.OrderByClause);
                Assert.Single(Within<VariableReference>(select.TopRowFilter));
            }

            if (select.UniqueRowFilter == UniqueRowFilter.Distinct)
            {
                Assert.All(select.SelectElements, field => Assert.Contains(OutputName(field), new[] { "T1", "Sid1", "SortValue" }));
            }

            if (select.FromClause?.TableReferences is [QueryDerivedTable { Alias.Value: "repeated" }])
            {
                Assert.Equal(UniqueRowFilter.Distinct, select.UniqueRowFilter);
            }
        }

        bool count = statement.Result.Projection == Projection.Count;
        bool includes = ctes.Contains("Included");
        string role = count ? "count" : includes ? "includes" : "page";
        string tag = $@"\/\* (?:fhir=[^*]+ )?plan={Regex.Escape(statement.ShapeHash)} stmt=";
        Assert.Matches(tag + role + @" \*\/", Text(final));
        if (includes && !count)
        {
            Assert.IsType<DeclareTableVariableStatement>(batch.Statements[0]);
            var insert = Assert.IsType<InsertStatement>(batch.Statements[1]);
            Assert.Matches(tag + @"match \*\/", Text(insert));
            Assert.Equal("@FilteredData", Text(insert.InsertSpecification.Target));
            Assert.Contains("FROM @FilteredData", Text(ctes["Fetched"].Last()));
            var matches = Assert.IsType<QuerySpecification>(Assert.Single(ctes["PageMatches"]));
            Assert.NotNull(matches.WhereClause);
            var bound = Assert.IsType<BooleanComparisonExpression>(matches.WhereClause.SearchCondition);
            Assert.Equal("[Row]", Text(bound.FirstExpression));
            Assert.Equal(BooleanComparisonType.LessThanOrEqualTo, bound.ComparisonType);
            var pageSize = parameters[Assert.IsType<VariableReference>(bound.SecondExpression).Name];
            if (plan != null)
            {
                Assert.Equal(plan.Page.PageSize, pageSize);
            }
        }

        if (!count && statement.Result.Projection == Projection.KeysOnly)
        {
            var fields = Assert.IsType<QuerySpecification>(final).SelectElements;
            Assert.Equal("CAST(NULL AS varbinary(max)) AS RawResource", Text(fields[10]));
            Assert.DoesNotContain(fields, f => Text(f).Contains("r.RawResource", StringComparison.OrdinalIgnoreCase));
        }

        var matched = Assert.Single(ctes["Matched"]);
        if (plan != null)
        {
            Assert.Equal(plan.Projection, statement.Result.Projection);
            Assert.Equal(plan.Includes.Mode != IncludeMode.None, includes);
        }

        foreach (var root in Within<NamedTableReference>(matched).Where(t => t.Alias?.Value == "r"))
        {
            var select = Within<QuerySpecification>(matched).Where(s => s.FirstTokenIndex <= root.FirstTokenIndex && s.LastTokenIndex >= root.LastTokenIndex)
                .MinBy(s => s.FragmentLength);
            var where = select.WhereClause == null ? string.Empty : Text(select.WhereClause);
            if (plan != null)
            {
                Assert.Equal(plan.Scope.Versions.ExcludeInvisible, where.Contains("r.RawResource <> 0xF", StringComparison.Ordinal));
                if (plan.Scope.Versions.IsHistory is bool history)
                {
                    Assert.Contains($"r.IsHistory = {(history ? 1 : 0)}", where);
                }

                if (plan.Scope.Versions.IsDeleted is bool deleted)
                {
                    Assert.Contains($"r.IsDeleted = {(deleted ? 1 : 0)}", where);
                }

                if (!plan.Scope.Versions.ExcludeInvisible)
                {
                    Assert.DoesNotContain("RawResource", where);
                }
            }
        }

        if (plan != null)
        {
            CheckTraversal(plan, matched, ctes, parameters);
            if (physical == PhysicalShape.KeyJoin)
            {
                int extra = MatchFilterFactory.Conjuncts(plan.Filter).ToArray().OfType<MatchFilter.TableExists>().Count() - 1;
                Assert.True(Within<QueryDerivedTable>(matched).Count(t => t.Alias.Value.StartsWith("keys", StringComparison.Ordinal)) >= extra);
            }
        }

        if (!count)
        {
            var fetched = Assert.IsType<QuerySpecification>(ctes["Fetched"].First());
            var order = Order(fetched);
            if (plan != null)
            {
                Assert.Equal(ExpectedOrder(plan.Page), order);
                Assert.Equal(plan.Includes.Mode == IncludeMode.Inline, ctes["ResultKeys"].Single() is BinaryQueryExpression);
                Assert.Equal(plan.Page.Fetch, parameters[Assert.Single(Within<VariableReference>(fetched.TopRowFilter)).Name]);
                if (plan.Page.Cursor is { } cursor)
                {
                    Assert.NotNull(fetched.WhereClause);
                    var values = Within<VariableReference>(fetched.WhereClause).Select(p => parameters[p.Name]).ToList();
                    Assert.Contains(cursor.SurrogateId, values);
                    if (cursor.ResourceTypeId is short type)
                    {
                        Assert.Contains(type, values);
                    }

                    if (cursor.TextValue != null || cursor.SortValue.HasValue)
                    {
                        Assert.Contains((object)cursor.TextValue ?? cursor.SortValue, values);
                    }
                }
            }

            bool inline = ctes["ResultKeys"].Single() is BinaryQueryExpression;
            IEnumerable<string> expected = includes && !inline ? ["k.T1 ASC", "k.Sid1 ASC"] : order.Select(key => "k." + key);
            if (inline)
            {
                expected = expected.Prepend("k.IsMatch DESC");
            }

            Assert.Equal(expected, Order(final));
        }
    }

    private void CheckTraversal(
        SqlSearchPlan plan,
        QueryExpression matched,
        ILookup<string, QueryExpression> ctes,
        Dictionary<string, object> parameters)
    {
        var chains = Descendants(plan.Filter).OfType<MatchFilter.Chain>().ToList();
        var targets = Within<NamedTableReference>(matched).Where(n => n.Alias?.Value.StartsWith("ref", StringComparison.Ordinal) == true).ToList();
        Assert.Equal(chains.Count, targets.Count);
        foreach (var (chain, target) in chains.Zip(targets))
        {
            var query = Within<QuerySpecification>(matched).Where(s => s.FirstTokenIndex <= target.FirstTokenIndex && s.LastTokenIndex >= target.LastTokenIndex).MinBy(s => s.FragmentLength);
            CheckAuth(chain.Link.Auth, target.Alias.Value, query.WhereClause, parameters);
        }

        foreach (var edge in plan.Includes.Edges.Where(e => e.Producers.Count > 0))
        {
            var query = Assert.IsType<QuerySpecification>(Assert.Single(ctes[$"candidate{edge.Id}"]));
            CheckAuth(edge.Auth, edge.Reversed ? "refSource" : "refTarget", query.WhereClause, parameters);
        }
    }

    private void CheckAuth(TraversalAuth auth, string alias, WhereClause where, Dictionary<string, object> parameters)
    {
        string sql = Text(where);
        Assert.Contains(".BaseUri IS NULL", sql);
        Assert.Contains($"{alias}.IsHistory = 0", sql);
        Assert.Contains($"{alias}.IsDeleted = 0", sql);
        if (auth.AllowedTypes.IsRestricted)
        {
            var ids = auth.AllowedTypes.Ids;
            string restriction = ids.Count switch
            {
                0 => "1 = 0",
                1 => $"{alias}.ResourceTypeId = {ids[0]}",
                _ => $"{alias}.ResourceTypeId IN ({string.Join(", ", ids)})",
            };
            Assert.Contains(restriction, sql);
        }

        if (auth.Compartment != null)
        {
            Assert.Contains($"{alias}.ResourceId = @p", sql);
            Assert.Contains(auth.Compartment.CompartmentResourceId, Within<VariableReference>(where).Select(v => parameters[v.Name]));
        }

        foreach (var leg in Descendants(auth.GranularScope))
        {
            switch (leg)
            {
                case MatchFilter.TableExists positive:
                    Assert.Contains($"EXISTS (SELECT 1 FROM {positive.Probe.Generator.Table.TableName} p WHERE p.ResourceTypeId = {alias}.ResourceTypeId", sql);
                    Assert.Contains($"SearchParamId = {positive.Probe.SearchParamId}", sql);
                    break;
                case MatchFilter.TableNotExists negative:
                    Assert.Contains($"NOT EXISTS (SELECT 1 FROM {negative.Probe.Generator.Table.TableName} p WHERE p.ResourceTypeId = {alias}.ResourceTypeId", sql);
                    Assert.Contains($"SearchParamId = {negative.Probe.SearchParamId}", sql);
                    break;
                case MatchFilter.ResourcePredicate:
                    Assert.Contains($"scalarRow.ResourceTypeId = {alias}.ResourceTypeId", sql);
                    break;
                case MatchFilter.Compartment:
                    Assert.Contains("CompartmentAssignment", sql);
                    break;
                case MatchFilter.Empty:
                    Assert.Contains("1 = 0", sql);
                    break;
            }
        }
    }
}
