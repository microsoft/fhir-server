// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.Test.Utilities;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Tests.Integration.Persistence
{
    /// <summary>
    /// The sharding routing writes must seek the routing tables from the input list whatever input size compiles the plan, because a
    /// scan plan compiled for a large batch is reused for the small batches most writes send.
    /// </summary>
    [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DataSourceValidation)]
    public class SqlServerShardRoutingPlanTests : IClassFixture<SqlServerFhirStorageTestsFixture>
    {
        private const string ShowplanColumn = "Microsoft SQL Server 2005 XML Showplan";
        private static readonly XNamespace Showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

        private readonly SqlServerFhirStorageTestsFixture _fixture;

        public SqlServerShardRoutingPlanTests(SqlServerFhirStorageTestsFixture fixture)
        {
            _fixture = fixture;
        }

        [Theory]
        [InlineData(
            "ResourceLocator",
            "DECLARE @Input dbo.ResourceLocatorList; INSERT INTO @Input SELECT TOP (5000) 96, 'plan-' + convert(varchar(20), row_number() OVER (ORDER BY (SELECT NULL))), 1 FROM sys.all_columns a CROSS JOIN sys.all_columns b;",
            "EXECUTE dbo.PutResourceLocators @Input WITH RECOMPILE")]
        [InlineData(
            "CompartmentPointer",
            "DECLARE @Input dbo.CompartmentPointerList; INSERT INTO @Input SELECT TOP (5000) 'plan-patient', 96, 'plan-' + convert(varchar(20), row_number() OVER (ORDER BY (SELECT NULL))), 1 FROM sys.all_columns a CROSS JOIN sys.all_columns b;",
            "EXECUTE dbo.PutCompartmentPointers @Input WITH RECOMPILE")]
        public async Task GivenALargeInputCompilesTheRoutingWrite_WhenExecuted_ThenEveryRoutingTableAccessIsASeek(string table, string declareInput, string execute)
        {
            // Run twice: the first call inserts every row, the second finds every row and takes the existing-row (touch and lookup) paths.
            for (int run = 0; run < 2; run++)
            {
                List<(string PhysicalOp, string Table)> operators = await GetPlanOperatorsAsync($"SET NOCOUNT ON; {declareInput} SET STATISTICS XML ON; {execute}");

                List<string> tableOperators = operators.Where(o => o.Table == $"[{table}]").Select(o => o.PhysicalOp).ToList();
                Assert.Contains("Clustered Index Seek", tableOperators);
                Assert.DoesNotContain(tableOperators, op => op.Contains("Scan", System.StringComparison.Ordinal));
            }
        }

        private async System.Threading.Tasks.Task<List<(string PhysicalOp, string Table)>> GetPlanOperatorsAsync(string batch)
        {
            var operators = new List<(string PhysicalOp, string Table)>();
            await using var connection = new SqlConnection(_fixture.TestConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand(batch, connection);
            await using SqlDataReader reader = await command.ExecuteReaderAsync();
            do
            {
                if (reader.FieldCount != 1 || reader.GetName(0) != ShowplanColumn)
                {
                    continue;
                }

                while (await reader.ReadAsync())
                {
                    XDocument plan = XDocument.Parse(reader.GetString(0));
                    foreach (XElement relOp in plan.Descendants(Showplan + "RelOp"))
                    {
                        // The accessed object is a child of the operator's own element (IndexScan, Update, ...), not of nested RelOps.
                        string accessed = relOp.Elements().Elements(Showplan + "Object").Select(o => (string)o.Attribute("Table")).FirstOrDefault(t => t != null);
                        if (accessed != null)
                        {
                            operators.Add(((string)relOp.Attribute("PhysicalOp"), accessed));
                        }
                    }
                }
            }
            while (await reader.NextResultAsync());

            Assert.NotEmpty(operators);
            return operators;
        }
    }
}
