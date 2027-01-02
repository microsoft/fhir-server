// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Emission;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Execution;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Lowering;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Planning;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.SqlServer.Features.Schema;
using NSubstitute;

namespace Microsoft.Health.Fhir.Tests.Integration.Features.Search
{
    /// <summary>
    /// Compiles a search with the production planner and emitter for tests that run the statement against local temporary tables.
    /// </summary>
    internal static class SqlSearchCompiler
    {
        internal static SchemaInformation Schema { get; } = new(SchemaVersionConstants.Min, SchemaVersionConstants.Max) { Current = SchemaVersionConstants.Max };

        internal static SearchPlanner CreatePlanner(ISqlServerFhirModel model, ISearchParameterDefinitionManager definitions)
        {
            var lazyDefinitions = new Lazy<ISearchParameterDefinitionManager>(() => definitions);
            var compartments = new SqlCompartmentSearchRewriter(new Lazy<ICompartmentDefinitionManager>(() => Substitute.For<ICompartmentDefinitionManager>()), lazyDefinitions);
            var smart = new SmartCompartmentSearchRewriter(compartments, lazyDefinitions, Options.Create(new CoreFeatureConfiguration()));
            return new SearchPlanner(model, new SearchParamTableExpressionQueryGeneratorFactory(new SearchParameterToSearchValueTypeMap()), compartments, smart);
        }

        internal static SearchStatement Emit(ISqlServerFhirModel model, SqlSearchPlan plan) => new SearchSqlEmitter(model, Schema).Emit(plan);

        /// <summary>
        /// Creates a command for the statement. The command reads the temporary tables of the connection instead of the schema tables.
        /// </summary>
        internal static SqlCommand CreateCommand(SqlConnection connection, SearchStatement statement)
        {
            SqlCommand command = connection.CreateCommand();
#pragma warning disable CA2100 // The statement comes from the emitter, which binds values as parameters.
            command.CommandText = statement.Text
                .Replace("dbo.ReferenceSearchParam", "#ReferenceSearchParam", StringComparison.Ordinal)
                .Replace("dbo.DateTimeSearchParam", "#DateTimeSearchParam", StringComparison.Ordinal)
                .Replace("dbo.TokenSearchParam", "#TokenSearchParam", StringComparison.Ordinal)
                .Replace("dbo.Resource", "#Resource", StringComparison.Ordinal);
#pragma warning restore CA2100
            foreach (SqlParameter parameter in statement.Parameters)
            {
                command.Parameters.Add(((ICloneable)parameter).Clone());
            }

            return command;
        }
    }
}
