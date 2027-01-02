// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification;

/// <summary>
/// Bounded executable verification of the relational subset used by search. This interprets the parsed
/// T-SQL AST, not the compiler plan. Exact collations and query-plan selection require live SQL Server tests.
/// </summary>
internal sealed class ScriptDomSqlEvaluator(IReadOnlyDictionary<string, List<Row>> tables, IReadOnlyDictionary<string, object> parameters)
{
    private readonly Dictionary<string, List<Row>> _variables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Row>> _ctes = new(StringComparer.OrdinalIgnoreCase);

    internal List<Row> Run(TSqlScript script)
    {
        List<Row> output = null;
        foreach (var statement in script.Batches.Single().Statements)
        {
            _ctes.Clear();
            if (statement is StatementWithCtesAndXmlNamespaces { WithCtesAndXmlNamespaces: { } withClause })
            {
                foreach (var cte in withClause.CommonTableExpressions)
                {
                    _ctes.Add(cte.ExpressionName.Value, Query(cte.QueryExpression, null));
                }
            }

            switch (statement)
            {
                case DeclareTableVariableStatement declaration:
                    _variables.Add(declaration.Body.VariableName.Value, []);
                    break;
                case InsertStatement { InsertSpecification: { Target: VariableTableReference target, InsertSource: SelectInsertSource source } insert }:
                    foreach (var row in Query(source.Select, null))
                    {
                        _variables[target.Variable.Name].Add(Rename(row, insert.Columns.Select(Name)));
                    }

                    break;
                case SelectStatement select:
                    output = Query(select.QueryExpression, null);
                    break;
                default:
                    throw Unsupported(statement);
            }
        }

        return output ?? throw new InvalidOperationException("No result set.");
    }

    private static Row Rename(Row row, IEnumerable<string> names) =>
        names.Zip(row.Values).ToDictionary(pair => pair.First, pair => pair.Second, StringComparer.OrdinalIgnoreCase);

    private static string Name(ColumnReferenceExpression column) => column.MultiPartIdentifier.Identifiers[^1].Value;

    private static NotSupportedException Unsupported(TSqlFragment node) =>
        new($"{node.GetType().Name} at {node.StartLine}:{node.StartColumn}");

    private List<Row> Query(QueryExpression query, Binding outer)
    {
        if (query.OffsetClause != null)
        {
            throw Unsupported(query.OffsetClause);
        }

        if (query is BinaryQueryExpression { BinaryQueryExpressionType: BinaryQueryExpressionType.Union, All: true } union)
        {
            var left = Query(union.FirstQueryExpression, outer);
            var names = Columns(union.FirstQueryExpression);
            left.AddRange(Query(union.SecondQueryExpression, outer).Select(row => Rename(row, names)));
            return left;
        }

        if (query is QueryParenthesisExpression nested)
        {
            return Query(nested.QueryExpression, outer);
        }

        if (query is not QuerySpecification select)
        {
            throw Unsupported(query);
        }

        if (select.HavingClause != null)
        {
            throw Unsupported(select.HavingClause);
        }

        var input = Source(select.FromClause.TableReferences.Single(), outer)
            .Where(row => select.WhereClause == null || Test(select.WhereClause.SearchCondition, row) == true)
            .ToList();
        if (select.SelectElements is [SelectScalarExpression { Expression: FunctionCall { FunctionName.Value: "COUNT_BIG", OverClause: null } }])
        {
            return [new Row { ["count"] = (long)input.Count }];
        }

        if (select.GroupByClause != null)
        {
            var groupKeys = select.GroupByClause.GroupingSpecifications.Cast<ExpressionGroupingSpecification>().ToArray();
            input = input.GroupBy(
                row => groupKeys.Select(k => Value(k.Expression, row)).ToArray(),
                ValueComparer.Instance).Select(group => group.First() with { Group = group }).ToList();
        }

        var fields = select.SelectElements.Cast<SelectScalarExpression>().ToArray();
        foreach (var window in fields.Select(f => f.Expression).OfType<FunctionCall>().Where(f => f.FunctionName.Value == "ROW_NUMBER"))
        {
            long ordinal = 0;
            foreach (var row in Order(input, window.OverClause.OrderByClause))
            {
                row.Ordinal = ++ordinal;
            }
        }

        var columns = Columns(query);
        var result = Order(input, select.OrderByClause).Select(row =>
        {
            var values = new Row(StringComparer.OrdinalIgnoreCase);
            row.Count = input.Count;
            for (int i = 0; i < fields.Length; i++)
            {
                values.Add(columns[i], Value(fields[i].Expression, row));
            }

            return values;
        });
        if (select.UniqueRowFilter == UniqueRowFilter.Distinct)
        {
            result = result.DistinctBy(row => row.Values.ToArray(), ValueComparer.Instance);
        }

        if (select.TopRowFilter != null)
        {
            long limit = Convert.ToInt64(Value(select.TopRowFilter.Expression, outer), CultureInfo.InvariantCulture);
            result = result.Take((int)Math.Min(limit, int.MaxValue));
        }

        return result.ToList();
    }

    private static string[] Columns(QueryExpression query) => query switch
    {
        BinaryQueryExpression union => Columns(union.FirstQueryExpression),
        QueryParenthesisExpression nested => Columns(nested.QueryExpression),
        QuerySpecification select => select.SelectElements.Cast<SelectScalarExpression>()
            .Select((f, i) => f.ColumnName?.Value ?? (f.Expression is ColumnReferenceExpression c ? Name(c) : $"#{i}")).ToArray(),
        _ => throw Unsupported(query),
    };

    private IEnumerable<Binding> Order(List<Binding> rows, OrderByClause order)
    {
        if (order == null)
        {
            return rows;
        }

        IOrderedEnumerable<Binding> sorted = null;
        var comparer = Comparer<object>.Create(Compare);
        foreach (var key in order.OrderByElements)
        {
            object Key(Binding row) => Value(key.Expression, row);
            sorted = key.SortOrder == SortOrder.Descending
                ? sorted == null ? rows.OrderByDescending(Key, comparer) : sorted.ThenByDescending(Key, comparer)
                : sorted == null ? rows.OrderBy(Key, comparer) : sorted.ThenBy(Key, comparer);
        }

        return sorted;
    }

    private IEnumerable<Binding> Source(TableReference source, Binding outer)
    {
        if (source is QualifiedJoin { QualifiedJoinType: QualifiedJoinType.Inner } inner)
        {
            var right = Source(inner.SecondTableReference, outer).ToList();
            return from left in Source(inner.FirstTableReference, outer)
                   from other in right
                   let pair = other with { Parent = left }
                   where Test(inner.SearchCondition, pair) == true
                   select pair;
        }

        (string alias, List<Row> rows) = source switch
        {
            NamedTableReference named => (
                named.Alias?.Value ?? named.SchemaObject.BaseIdentifier.Value,
                named.SchemaObject.SchemaIdentifier == null
                    ? _ctes[named.SchemaObject.BaseIdentifier.Value]
                    : tables[named.SchemaObject.BaseIdentifier.Value]),
            VariableTableReference variable => (variable.Alias?.Value ?? variable.Variable.Name, _variables[variable.Variable.Name]),
            QueryDerivedTable derived => (derived.Alias.Value, Query(derived.QueryExpression, outer)),
            _ => throw Unsupported(source),
        };
        return rows.Select(row => new Binding(alias, row, outer, outer));
    }

    private object Value(ScalarExpression expression, Binding row) => expression switch
    {
        ColumnReferenceExpression column => row.Lookup(column),
        ParenthesisExpression parens => Value(parens.Expression, row),
        VariableReference parameter => parameters[parameter.Name],
        IntegerLiteral integer => int.Parse(integer.Value, CultureInfo.InvariantCulture),
        NumericLiteral number => decimal.Parse(number.Value, CultureInfo.InvariantCulture),
        BinaryLiteral binary => Convert.FromHexString(binary.Value.Length % 2 == 0 ? binary.Value[2..] : "0" + binary.Value[2..]),
        StringLiteral literal => literal.Value,
        NullLiteral => null,
        CastCall cast when Value(cast.Parameter, row) == null => null,
        CastCall { DataType: SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.Bit } } cast =>
            Convert.ToBoolean(Value(cast.Parameter, row), CultureInfo.InvariantCulture),
        CastCall { DataType: SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.VarBinary } } cast => (byte[])Value(cast.Parameter, row),
        FunctionCall { FunctionName.Value: "ROW_NUMBER" } => row.Ordinal,
        FunctionCall { FunctionName.Value: "LEN" } len => ((string)Value(len.Parameters.Single(), row))?.TrimEnd(' ').Length,
        BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } add =>
            Value(add.FirstExpression, row) is string a && Value(add.SecondExpression, row) is string b ? a + b : throw Unsupported(add),
        FunctionCall { FunctionName.Value: "COUNT_BIG", OverClause: not null } => (long)row.Count,
        FunctionCall { FunctionName.Value: "MAX" or "MIN" } aggregate => Aggregate(aggregate, row),
        SearchedCaseExpression cases => Value(cases.WhenClauses.FirstOrDefault(c => Test(c.WhenExpression, row) == true)?.ThenExpression ?? cases.ElseExpression, row),
        ScalarSubquery nested => Query(nested.QueryExpression, row).SingleOrDefault()?.Values.Single(),
        _ => throw Unsupported(expression),
    };

    private object Aggregate(FunctionCall aggregate, Binding row)
    {
        var values = row.Group.Select(member => Value(aggregate.Parameters.Single(), member)).Where(v => v != null);
        var comparer = Comparer<object>.Create(Compare);
        return aggregate.FunctionName.Value == "MAX" ? values.Max(comparer) : values.Min(comparer);
    }

    private bool? Test(BooleanExpression predicate, Binding row) => predicate switch
    {
        BooleanParenthesisExpression parens => Test(parens.Expression, row),
        BooleanNotExpression not => !Test(not.Expression, row),
        BooleanBinaryExpression binary => Combine(binary, row),
        BooleanIsNullExpression check => (Value(check.Expression, row) == null) != check.IsNot,
        ExistsPredicate exists => Query(exists.Subquery.QueryExpression, row).Count != 0,
        BooleanComparisonExpression comparison => ComparePredicate(comparison, row),
        InPredicate { Subquery: null } list => In(list, row),
        LikePredicate like => Like(like, row),
        _ => throw Unsupported(predicate),
    };

    private bool? Combine(BooleanBinaryExpression binary, Binding row)
    {
        var left = Test(binary.FirstExpression, row);
        if (binary.BinaryExpressionType == BooleanBinaryExpressionType.And)
        {
            return left == false ? false : left & Test(binary.SecondExpression, row);
        }

        return left == true ? true : left | Test(binary.SecondExpression, row);
    }

    private bool? ComparePredicate(BooleanComparisonExpression predicate, Binding row)
    {
        var left = Value(predicate.FirstExpression, row);
        var right = Value(predicate.SecondExpression, row);
        if (left == null || right == null)
        {
            return null;
        }

        int delta = left is string text && (CaseSensitive(predicate.FirstExpression) || CaseSensitive(predicate.SecondExpression))
            ? string.CompareOrdinal(text, (string)right)
            : Compare(left, right);
        return predicate.ComparisonType switch
        {
            BooleanComparisonType.Equals => delta == 0,
            BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => delta != 0,
            BooleanComparisonType.LessThan => delta < 0,
            BooleanComparisonType.LessThanOrEqualTo => delta <= 0,
            BooleanComparisonType.GreaterThan => delta > 0,
            BooleanComparisonType.GreaterThanOrEqualTo => delta >= 0,
            _ => throw Unsupported(predicate),
        };
    }

    private bool? In(InPredicate list, Binding row)
    {
        object item = Value(list.Expression, row);
        bool? found = false;
        foreach (var value in list.Values.Select(v => Value(v, row)))
        {
            found |= item == null || value == null ? (bool?)null :
                item is string text && CaseSensitive(list.Expression) ? text == (string)value : Compare(item, value) == 0;
        }

        return list.NotDefined ? !found : found;
    }

    private bool? Like(LikePredicate like, Binding row)
    {
        if (Value(like.FirstExpression, row) is not string text || Value(like.SecondExpression, row) is not string pattern)
        {
            return null;
        }

        char? escape = like.EscapeExpression == null ? null : ((string)Value(like.EscapeExpression, row)).Single();
        var regex = new StringBuilder(@"\A");
        for (int i = 0; i < pattern.Length; i++)
        {
            regex.Append(pattern[i] == escape ? Regex.Escape(pattern[++i].ToString()) : pattern[i] switch
            {
                '%' => ".*",
                '_' => ".",
                '[' => throw Unsupported(like),
                _ => Regex.Escape(pattern[i].ToString()),
            });
        }

        var options = RegexOptions.CultureInvariant | RegexOptions.Singleline;
        if (!CaseSensitive(like.FirstExpression))
        {
            options |= RegexOptions.IgnoreCase;
        }

        return Regex.IsMatch(text, regex.Append(@"\z").ToString(), options, TimeSpan.FromSeconds(1)) != like.NotDefined;
    }

    private static bool CaseSensitive(ScalarExpression expression) =>
        (expression as PrimaryExpression)?.Collation?.Value.Contains("_CS_", StringComparison.Ordinal) == true ||
        (expression as PrimaryExpression)?.Collation?.Value.Contains("_BIN", StringComparison.Ordinal) == true ||
        (expression is ColumnReferenceExpression column && Name(column) is "Code" or "CodeOverflow" or "Code1" or "Code2" or "ResourceId" or "ReferenceResourceId" or "Uri");

    private static int Compare(object left, object right) => (left, right) switch
    {
        (null, null) => 0,
        (null, _) => -1,
        (_, null) => 1,
        (string a, string b) => CultureInfo.InvariantCulture.CompareInfo.Compare(a, b, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace),
        (byte[] a, byte[] b) => a.AsSpan().SequenceCompareTo(b),
        (DateTime a, DateTimeOffset b) => a.CompareTo(b.UtcDateTime),
        (DateTimeOffset a, DateTime b) => a.UtcDateTime.CompareTo(b),
        (IComparable a, _) when left.GetType() == right.GetType() => a.CompareTo(right),
        _ => Convert.ToDecimal(left, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture)),
    };

    private sealed record Binding(string Alias, Row Fields, Binding Parent, Binding Outer)
    {
        internal long Ordinal { get; set; }

        internal int Count { get; set; }

        internal IEnumerable<Binding> Group { get; init; }

        internal object Lookup(ColumnReferenceExpression column)
        {
            var parts = column.MultiPartIdentifier.Identifiers;
            for (var scope = this; scope != null; scope = scope.Parent)
            {
                if (parts.Count > 1 && !string.Equals(parts[^2].Value, scope.Alias, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (scope.Fields.TryGetValue(Name(column), out var value))
                {
                    if (parts.Count == 1)
                    {
                        for (var other = scope.Parent; !ReferenceEquals(other, scope.Outer); other = other.Parent)
                        {
                            if (other.Fields.ContainsKey(Name(column)))
                            {
                                throw new NotSupportedException($"Ambiguous column {Name(column)}.");
                            }
                        }
                    }

                    return value;
                }
            }

            throw new InvalidOperationException($"Unbound column {string.Join(".", parts.Select(p => p.Value))}.");
        }
    }

    private sealed class ValueComparer : IEqualityComparer<object[]>
    {
        internal static readonly ValueComparer Instance = new();

        public bool Equals(object[] x, object[] y) => StructuralComparisons.StructuralEqualityComparer.Equals(x, y);

        public int GetHashCode(object[] obj) => StructuralComparisons.StructuralEqualityComparer.GetHashCode(obj);
    }
}
