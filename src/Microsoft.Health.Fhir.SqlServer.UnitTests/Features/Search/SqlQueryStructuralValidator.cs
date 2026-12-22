// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

/// <summary>
/// Parses a generated search batch and checks the structural invariants every SqlQueryGenerator output must hold,
/// independent of the exact text the generator emits.
/// </summary>
internal static class SqlQueryStructuralValidator
{
    private static readonly Regex CteName = new(@"^cte\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> SmartCompartmentAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "smartCompartmentMembership",
        "smartCompartmentRoot",
    };

    public static void Validate(string sql, SqlParameterCollection parameters, bool requireSmartCompartmentOnIncludesOrChains = false)
    {
        IReadOnlyList<string> violations = FindViolations(
            sql,
            parameters.Cast<SqlParameter>().Select(p => p.ParameterName),
            requireSmartCompartmentOnIncludesOrChains);

        if (violations.Count > 0)
        {
            Assert.Fail($"Generated SQL violates {violations.Count} structural invariant(s):{Environment.NewLine}- {string.Join($"{Environment.NewLine}- ", violations)}{Environment.NewLine}SQL:{Environment.NewLine}{sql}");
        }
    }

    public static IReadOnlyList<string> FindViolations(string sql, IEnumerable<string> parameterNames, bool requireSmartCompartmentOnIncludesOrChains = false)
    {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        TSqlFragment script;
        using (var reader = new StringReader(sql))
        {
            script = parser.Parse(reader, out IList<ParseError> parseErrors);
            if (parseErrors.Count > 0)
            {
                return parseErrors.Select(e => $"parse error at line {e.Line}, column {e.Column}: {e.Message}").ToList();
            }
        }

        var violations = new List<string>();
        var tableVariableColumnCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (TSqlStatement statement in ((TSqlScript)script).Batches.SelectMany(b => b.Statements))
        {
            if (statement is DeclareTableVariableStatement declareTable)
            {
                tableVariableColumnCounts[declareTable.Body.VariableName.Value] = declareTable.Body.Definition.ColumnDefinitions.Count;
            }

            CheckStatement(statement, tableVariableColumnCounts, requireSmartCompartmentOnIncludesOrChains, violations);
        }

        CheckParameterBinding(script, parameterNames, violations);

        return violations;
    }

    private static void CheckStatement(
        TSqlStatement statement,
        IReadOnlyDictionary<string, int> tableVariableColumnCounts,
        bool requireSmartCompartment,
        List<string> violations)
    {
        string statementName = statement.GetType().Name;
        var scope = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        var cteBodyReferences = new HashSet<NamedTableReference>(ReferenceEqualityComparer.Instance);

        if (statement is StatementWithCtesAndXmlNamespaces { WithCtesAndXmlNamespaces: { } with })
        {
            foreach (CommonTableExpression cte in with.CommonTableExpressions)
            {
                string name = cte.ExpressionName.Value;
                if (scope.ContainsKey(name))
                {
                    violations.Add($"{statementName}: CTE '{name}' is declared more than once in the same WITH clause");
                }

                foreach (NamedTableReference reference in Collect<NamedTableReference>(cte.QueryExpression))
                {
                    cteBodyReferences.Add(reference);
                    string referenced = reference.SchemaObject.BaseIdentifier.Value;
                    if (CteName.IsMatch(referenced) && !scope.ContainsKey(referenced))
                    {
                        violations.Add($"{statementName}: CTE '{name}' references '{referenced}', which is not declared earlier in the same WITH clause");
                    }
                }

                CheckUnionParity(cte.QueryExpression, scope, tableVariableColumnCounts, $"{statementName} CTE '{name}'", violations);

                if (requireSmartCompartment)
                {
                    CheckSmartCompartmentPredicate(cte, statementName, violations);
                }

                scope[name] = cte.Columns.Count > 0 ? cte.Columns.Count : ProjectedColumnCount(cte.QueryExpression, scope, tableVariableColumnCounts);
            }
        }

        foreach (NamedTableReference reference in Collect<NamedTableReference>(statement).Where(r => !cteBodyReferences.Contains(r)))
        {
            string referenced = reference.SchemaObject.BaseIdentifier.Value;
            if (CteName.IsMatch(referenced) && !scope.ContainsKey(referenced))
            {
                violations.Add($"{statementName}: references '{referenced}', which is not declared by this statement's WITH clause");
            }
        }

        QueryExpression body = statement switch
        {
            SelectStatement select => select.QueryExpression,
            InsertStatement { InsertSpecification.InsertSource: SelectInsertSource source } => source.Select,
            _ => null,
        };
        if (body != null)
        {
            CheckUnionParity(body, scope, tableVariableColumnCounts, statementName, violations);
        }

        IList<OptimizerHint> hints = statement switch
        {
            SelectStatement select => select.OptimizerHints,
            InsertStatement insert => insert.OptimizerHints,
            _ => [],
        };
        foreach (IGrouping<OptimizerHintKind, OptimizerHint> duplicate in hints.GroupBy(h => h.HintKind).Where(g => g.Count() > 1))
        {
            violations.Add($"{statementName}: optimizer hint '{duplicate.Key}' appears {duplicate.Count()} times in its OPTION clause");
        }
    }

    private static void CheckUnionParity(
        TSqlFragment fragment,
        IReadOnlyDictionary<string, int?> scope,
        IReadOnlyDictionary<string, int> tableVariableColumnCounts,
        string location,
        List<string> violations)
    {
        foreach (BinaryQueryExpression union in Collect<BinaryQueryExpression>(fragment))
        {
            int? left = ProjectedColumnCount(union.FirstQueryExpression, scope, tableVariableColumnCounts);
            int? right = ProjectedColumnCount(union.SecondQueryExpression, scope, tableVariableColumnCounts);
            if (left.HasValue && right.HasValue && left != right)
            {
                violations.Add($"{location}: {union.BinaryQueryExpressionType} combines {left} column(s) with {right} column(s) at line {union.StartLine}");
            }
        }
    }

    private static int? ProjectedColumnCount(
        QueryExpression query,
        IReadOnlyDictionary<string, int?> scope,
        IReadOnlyDictionary<string, int> tableVariableColumnCounts)
    {
        switch (query)
        {
            case QueryParenthesisExpression parenthesis:
                return ProjectedColumnCount(parenthesis.QueryExpression, scope, tableVariableColumnCounts);
            case BinaryQueryExpression binary:
                return ProjectedColumnCount(binary.FirstQueryExpression, scope, tableVariableColumnCounts);
            case QuerySpecification specification:
                var sources = new List<(string Name, string Alias, int? Columns)>();
                foreach (TableReference reference in specification.FromClause?.TableReferences ?? [])
                {
                    AddSources(reference, scope, tableVariableColumnCounts, sources);
                }

                int total = 0;
                foreach (SelectElement element in specification.SelectElements)
                {
                    int? count = element switch
                    {
                        SelectStarExpression { Qualifier: null } => sources.Count == 0 ? null : Sum(sources.Select(s => s.Columns)),
                        SelectStarExpression star => sources
                            .Where(s => string.Equals(s.Alias ?? s.Name, star.Qualifier.Identifiers[^1].Value, StringComparison.OrdinalIgnoreCase))
                            .Select(s => s.Columns)
                            .FirstOrDefault(),
                        _ => 1,
                    };
                    if (count == null)
                    {
                        return null;
                    }

                    total += count.Value;
                }

                return total;
            default:
                return null;
        }
    }

    private static void AddSources(
        TableReference reference,
        IReadOnlyDictionary<string, int?> scope,
        IReadOnlyDictionary<string, int> tableVariableColumnCounts,
        List<(string Name, string Alias, int? Columns)> sources)
    {
        switch (reference)
        {
            case JoinParenthesisTableReference parenthesis:
                AddSources(parenthesis.Join, scope, tableVariableColumnCounts, sources);
                break;
            case JoinTableReference join:
                AddSources(join.FirstTableReference, scope, tableVariableColumnCounts, sources);
                AddSources(join.SecondTableReference, scope, tableVariableColumnCounts, sources);
                break;
            case NamedTableReference named:
                string name = named.SchemaObject.BaseIdentifier.Value;
                sources.Add((name, named.Alias?.Value, scope.TryGetValue(name, out int? cteColumns) ? cteColumns : null));
                break;
            case VariableTableReference variable:
                sources.Add((variable.Variable.Name, variable.Alias?.Value, tableVariableColumnCounts.TryGetValue(variable.Variable.Name, out int variableColumns) ? variableColumns : null));
                break;
            case QueryDerivedTable derived:
                sources.Add((null, derived.Alias?.Value, ProjectedColumnCount(derived.QueryExpression, scope, tableVariableColumnCounts)));
                break;
            default:
                sources.Add((null, null, null));
                break;
        }
    }

    private static void CheckSmartCompartmentPredicate(CommonTableExpression cte, string statementName, List<string> violations)
    {
        foreach (QuerySpecification specification in Collect<QuerySpecification>(cte.QueryExpression))
        {
            var fromTables = new List<NamedTableReference>();
            foreach (TableReference reference in specification.FromClause?.TableReferences ?? [])
            {
                CollectFromTables(reference, fromTables);
            }

            bool joinsReferenceToResource =
                fromTables.Any(t => IsTable(t, "ReferenceSearchParam")) && fromTables.Any(t => IsTable(t, "Resource"));
            if (!joinsReferenceToResource)
            {
                continue;
            }

            bool hasCompartmentPredicate =
                Collect<NamedTableReference>(specification).Any(t => t.Alias != null && SmartCompartmentAliases.Contains(t.Alias.Value)) ||
                Collect<BooleanComparisonExpression>(specification).Any(IsResourceIdBoundToVariable);
            if (!hasCompartmentPredicate)
            {
                violations.Add($"{statementName}: CTE '{cte.ExpressionName.Value}' joins ReferenceSearchParam to Resource (include or chain) without a SMART compartment membership predicate");
            }
        }
    }

    private static void CollectFromTables(TableReference reference, List<NamedTableReference> tables)
    {
        switch (reference)
        {
            case JoinParenthesisTableReference parenthesis:
                CollectFromTables(parenthesis.Join, tables);
                break;
            case JoinTableReference join:
                CollectFromTables(join.FirstTableReference, tables);
                CollectFromTables(join.SecondTableReference, tables);
                break;
            case NamedTableReference named:
                tables.Add(named);
                break;
        }
    }

    private static bool IsTable(NamedTableReference reference, string table) =>
        string.Equals(reference.SchemaObject.BaseIdentifier.Value, table, StringComparison.OrdinalIgnoreCase);

    private static bool IsResourceIdBoundToVariable(BooleanComparisonExpression comparison) =>
        comparison.ComparisonType == BooleanComparisonType.Equals &&
        ((IsResourceIdColumn(comparison.FirstExpression) && comparison.SecondExpression is VariableReference) ||
         (IsResourceIdColumn(comparison.SecondExpression) && comparison.FirstExpression is VariableReference));

    private static bool IsResourceIdColumn(ScalarExpression expression) =>
        expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } identifiers } &&
        string.Equals(identifiers[^1].Value, "ResourceId", StringComparison.OrdinalIgnoreCase);

    private static void CheckParameterBinding(TSqlFragment script, IEnumerable<string> parameterNames, List<string> violations)
    {
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DeclareTableVariableBody table in Collect<DeclareTableVariableBody>(script))
        {
            declared.Add(table.VariableName.Value);
        }

        foreach (DeclareVariableElement variable in Collect<DeclareVariableElement>(script))
        {
            declared.Add(variable.VariableName.Value);
        }

        var referenced = new HashSet<string>(
            Collect<VariableReference>(script).Select(v => v.Name).Where(n => !declared.Contains(n)),
            StringComparer.OrdinalIgnoreCase);
        var bound = new HashSet<string>(parameterNames, StringComparer.OrdinalIgnoreCase);

        foreach (string unbound in referenced.Where(n => !bound.Contains(n)).Order(StringComparer.Ordinal))
        {
            violations.Add($"variable '{unbound}' is referenced in SQL but is not in the parameter collection");
        }

        foreach (string unused in bound.Where(n => !referenced.Contains(n)).Order(StringComparer.Ordinal))
        {
            violations.Add($"parameter '{unused}' is in the parameter collection but is never referenced in SQL");
        }
    }

    private static int? Sum(IEnumerable<int?> counts)
    {
        int total = 0;
        foreach (int? count in counts)
        {
            if (count == null)
            {
                return null;
            }

            total += count.Value;
        }

        return total;
    }

    private static List<T> Collect<T>(TSqlFragment fragment)
        where T : TSqlFragment
    {
        var collector = new Collector<T>();
        fragment.Accept(collector);
        return collector.Found;
    }

    private sealed class Collector<T> : TSqlFragmentVisitor
        where T : TSqlFragment
    {
        public List<T> Found { get; } = [];

        public override void Visit(TSqlFragment fragment)
        {
            if (fragment is T match)
            {
                Found.Add(match);
            }
        }
    }
}
