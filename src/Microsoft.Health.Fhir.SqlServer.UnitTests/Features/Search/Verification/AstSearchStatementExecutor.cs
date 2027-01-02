// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification;

/// <summary>Runs the real service's commands and returns the resulting column values in SQL projection order.</summary>
internal sealed class AstSearchStatementExecutor : ISearchStatementExecutor
{
    private readonly Dictionary<string, TSqlScript> _parsed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Row>> _tables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Resource"] = [],
        ["TokenSearchParam"] = [],
        ["StringSearchParam"] = [],
        ["DateTimeSearchParam"] = [],
        ["ReferenceSearchParam"] = [],
        ["NumberSearchParam"] = [],
        ["QuantitySearchParam"] = [],
        ["UriSearchParam"] = [],
        ["CompartmentAssignment"] = [],
    };

    internal AstSearchStatementExecutor(IEnumerable<FhirFixture> records)
    {
        foreach (var record in records)
        {
            Index(record);
        }
    }

    internal PhysicalShape Shape { get; set; }

    internal List<SearchStatement> Statements { get; } = [];

    public async Task<T> ExecuteAsync<T>(
        Func<PhysicalShape, SearchStatement> compile,
        Func<DbDataReader, ResultShape, CancellationToken, Task<T>> read,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<SqlException, bool> shouldNotRetry = null)
    {
        var statement = compile(Shape);
        Statements.Add(statement);
        var rows = Evaluate(statement);
        using var table = new DataTable { Locale = CultureInfo.InvariantCulture };
        if (rows.Count != 0)
        {
            foreach (var column in rows[0].Keys)
            {
                table.Columns.Add(column, typeof(object));
            }

            foreach (var row in rows)
            {
                table.Rows.Add(row.Values.ToArray());
            }
        }

        using var reader = table.CreateDataReader();
        return await read(reader, statement.Result, cancellationToken);
    }

    internal List<Row> Evaluate(SearchStatement statement)
    {
        var values = statement.Parameters.ToDictionary(p => p.ParameterName, p => p.Value);
        if (statement.CommandType == CommandType.Text)
        {
            if (!_parsed.TryGetValue(statement.Text, out var script))
            {
                script = SqlContractVerifier.Parse(statement.Text);
                _parsed.Add(statement.Text, script);
            }

            SqlContractVerifier.Verify(statement, statement.Plan ?? throw new InvalidOperationException("SQL statement has no plan."), Shape, script);
            return new ScriptDomSqlEvaluator(_tables, values).Run(script);
        }

        var resources = _tables["Resource"].Where(row => row["ResourceTypeId"].Equals(values["@ResourceTypeId"]));
        var found = statement.Text switch
        {
            "dbo.GetResourcesByTokens" => Tokens(resources, values),
            "dbo.GetResourcesByTypeAndSurrogateIdRange" => Range(resources, values),
            _ => throw new NotSupportedException(statement.Text),
        };
        return found.Select(row =>
        {
            Row result = new(row);
            if (!statement.Result.HasHistory)
            {
                result.Remove("IsHistory");
            }

            return result;
        }).ToList();
    }

    internal List<Row> EvaluateMutant(SearchStatement statement, TSqlScript script) =>
        new ScriptDomSqlEvaluator(_tables, statement.Parameters.ToDictionary(p => p.ParameterName, p => p.Value)).Run(script);

    private IEnumerable<Row> Tokens(IEnumerable<Row> resources, Dictionary<string, object> parameters)
    {
        var tokens = ((IEnumerable<SqlDataRecord>)parameters["@Tokens"])
            .Select(t => (Code: t.GetString(0), Overflow: t.IsDBNull(1) ? null : t.GetString(1), System: t.GetValue(2), Unknown: !t.IsDBNull(3)))
            .ToList();
        var ids = _tables["TokenSearchParam"]
            .Where(row => row["ResourceTypeId"].Equals(parameters["@ResourceTypeId"]) && row["SearchParamId"].Equals(parameters["@SearchParamId"]))
            .Where(row => tokens.Any(t => !t.Unknown && t.Code == (string)row["Code"] && t.Overflow == (string)row["CodeOverflow"] &&
                (t.System is DBNull || t.System.Equals(row["SystemId"]))))
            .Select(row => (long)row["ResourceSurrogateId"]).Distinct().Order().Take((int)parameters["@Top"]).ToHashSet();
        return resources.Where(row => ids.Contains((long)row["ResourceSurrogateId"])).OrderBy(row => (long)row["ResourceSurrogateId"]);
    }

    private static IEnumerable<Row> Range(IEnumerable<Row> resources, Dictionary<string, object> parameters)
    {
        long start = (long)parameters["@StartId"];
        long end = (long)parameters["@EndId"];
        bool history = (bool)parameters["@IncludeHistory"];
        var snapshot = parameters.GetValueOrDefault("@GlobalEndId") as long?;
        var source = resources.Where(r => (long)r["ResourceSurrogateId"] >= start);
        if (!history && snapshot.HasValue)
        {
            source = source.Where(r => (long)r["ResourceSurrogateId"] <= snapshot.Value)
                .GroupBy(r => r["ResourceId"]).Select(g => g.MaxBy(r => (long)r["ResourceSurrogateId"]));
        }
        else if (!history)
        {
            source = source.Where(r => !(bool)r["IsHistory"]);
        }

        return source.Where(r => (long)r["ResourceSurrogateId"] <= end && ((bool)parameters["@IncludeDeleted"] || !(bool)r["IsDeleted"]))
            .OrderBy(r => (long)r["ResourceSurrogateId"]);
    }

    private void Index(FhirFixture item)
    {
        short type = FhirFixture.TypeId(item.Type);
        _tables["Resource"].Add(new(StringComparer.OrdinalIgnoreCase)
        {
            ["ResourceTypeId"] = type,
            ["ResourceId"] = item.Id,
            ["Version"] = item.Version,
            ["IsDeleted"] = item.Deleted,
            ["ResourceSurrogateId"] = item.Sid,
            ["RequestMethod"] = "PUT",
            ["IsMatch"] = true,
            ["IsPartial"] = false,
            ["IsRawResourceMetaSet"] = true,
            ["SearchParamHash"] = null,
            ["RawResource"] = new byte[] { item.Invisible ? (byte)15 : (byte)1 },
            ["IsHistory"] = item.History,
        });
        if (item.History || item.Deleted)
        {
            return;
        }

        Token(SearchFields.Code, item.Code);
        Token(SearchFields.Gender, item.Gender);
        Reference(SearchFields.Subject, item.Subject, FhirFixture.Patient);
        Reference(SearchFields.Encounter, item.Encounter, FhirFixture.EncounterType);
        Reference(SearchFields.Performer, item.Performer, FhirFixture.Patient);
        Reference(SearchFields.DerivedFrom, item.DerivedFrom, FhirFixture.Observation);
        if (item.Subject != null && item.ExternalBase == null)
        {
            Add("CompartmentAssignment", null, ("ReferenceResourceId", item.Subject), ("CompartmentTypeId", (byte)1), ("IsHistory", false));
        }

        if (item.Name is string name)
        {
            Add("StringSearchParam", SearchFields.Name, ("Text", name[..Math.Min(256, name.Length)]), ("TextOverflow", name.Length > 256 ? name : null), ("IsMin", true), ("IsMax", true));
        }

        if (item.Uri != null)
        {
            Add("UriSearchParam", SearchFields.UriField, ("Uri", item.Uri));
        }

        foreach (var (start, end) in item.Dates)
        {
            Add(
                "DateTimeSearchParam",
                SearchFields.Date,
                ("StartDateTime", FhirFixture.At(start).DateTime),
                ("EndDateTime", FhirFixture.At(end).DateTime),
                ("IsMin", start == item.Dates.Min(d => d.Start)),
                ("IsMax", start == item.Dates.Max(d => d.Start)),
                ("IsLongerThanADay", end - start > 1));
        }

        if (item.Number is decimal number)
        {
            Add("NumberSearchParam", SearchFields.Number, ("SingleValue", number), ("LowValue", number), ("HighValue", number));
        }

        if (item.Quantity is decimal quantity)
        {
            Add("QuantitySearchParam", SearchFields.Quantity, ("SingleValue", quantity), ("LowValue", quantity), ("HighValue", quantity), ("SystemId", 1), ("QuantityCodeId", 2));
        }

        void Token(SearchParameterInfo field, string code)
        {
            if (code != null)
            {
                Add("TokenSearchParam", field, ("Code", code), ("CodeOverflow", null), ("SystemId", null));
            }
        }

        void Reference(SearchParameterInfo field, string id, string target)
        {
            if (id != null)
            {
                Add("ReferenceSearchParam", field, ("ReferenceResourceTypeId", FhirFixture.TypeId(target)), ("ReferenceResourceId", id), ("BaseUri", item.ExternalBase), ("ReferenceResourceVersion", null));
            }
        }

        void Add(string table, SearchParameterInfo field, params (string Name, object Value)[] values)
        {
            var row = values.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase);
            row["ResourceTypeId"] = type;
            row["ResourceSurrogateId"] = item.Sid;
            if (field != null)
            {
                row["SearchParamId"] = SearchFields.Id(field.Url);
            }

            _tables[table].Add(row);
        }
    }
}
