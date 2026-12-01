// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Schema;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.SqlServer;
using Microsoft.Health.SqlServer.Features.Schema;
using Microsoft.Health.SqlServer.Features.Storage;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Expressions.Visitors.QueryGenerators
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class ResourceKeyParameterQueryGeneratorTests
    {
        private readonly ISqlServerFhirModel _model = Substitute.For<ISqlServerFhirModel>();
        private readonly SchemaInformation _schemaInformation = new(SchemaVersionConstants.Min, SchemaVersionConstants.Max) { Current = SchemaVersionConstants.Max };

        public ResourceKeyParameterQueryGeneratorTests()
        {
            _model.TryGetResourceTypeId("Patient", out Arg.Any<short>()).Returns(x =>
            {
                x[1] = (short)103;
                return true;
            });
            _model.TryGetResourceTypeId("Group", out Arg.Any<short>()).Returns(x =>
            {
                x[1] = (short)45;
                return true;
            });
        }

        [Fact]
        public void GivenIdsOfSeveralTypes_WhenGenerated_ThenEachTypeQualifiesItsOwnIds()
        {
            string sql = Generate(("Group", new[] { "cohort" }), ("Patient", new[] { "a", "b" }));

            Assert.Matches(@"\(ResourceTypeId = 45 AND ResourceId IN \(SELECT value FROM OPENJSON\(@\w+\)", sql);
            Assert.Matches(@"OR \(ResourceTypeId = 103 AND ResourceId IN \(SELECT value FROM OPENJSON\(@\w+\)", sql);
            Assert.Single(Regex.Matches(sql, @"\bOR\b"));
        }

        [Fact]
        public void GivenNoKnownTypeWithIds_WhenGenerated_ThenNothingMatches()
        {
            string sql = Generate(("Unknown", new[] { "x" }), ("Patient", new string[0]));

            Assert.Contains("1 = 0", sql);
            Assert.DoesNotContain("ResourceId", sql);
        }

        private string Generate(params (string ResourceType, string[] Ids)[] idsByType)
        {
            var keys = new List<(string ResourceType, IReadOnlyList<string> ResourceIds)>();
            foreach ((string type, string[] ids) in idsByType)
            {
                keys.Add((type, ids));
            }

            using var command = new SqlCommand();
            var context = new SearchParameterQueryGeneratorContext(
                new IndentedStringBuilder(new StringBuilder()),
                new HashingSqlQueryParameterManager(new SqlQueryParameterManager(command.Parameters)),
                _model,
                _schemaInformation,
                isAsyncOperation: false);

            ResourceKeyParameterQueryGenerator.Instance.VisitBinary(new BinaryExpression(BinaryOperator.Equal, SqlFieldName.ResourceKey, null, new ResourceIdsByType(keys)), context);
            return context.StringBuilder.ToString();
        }
    }
}
