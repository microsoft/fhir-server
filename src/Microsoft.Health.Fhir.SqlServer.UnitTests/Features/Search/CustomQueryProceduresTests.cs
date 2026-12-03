// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class CustomQueryProceduresTests
    {
        private static readonly CustomQueryProcedures Procedures = CustomQueryProcedures.Create(
            ["CustomQuery_hash1", "CustomQuery_hash1", "customquery_Hash2", "CustomQuery_a_b", "OtherQuery_hash3", "badData"]);

        [Theory]
        [InlineData("hash1", "CustomQuery_hash1")] // duplicates are ignored
        [InlineData("Hash2", "customquery_Hash2")] // the prefix matches case-insensitively, like the SQL LIKE filter
        [InlineData("hash2", null)] // the hash itself must match exactly
        [InlineData("a", null)] // more than one '_' is not a custom query name
        [InlineData("hash3", null)] // other prefixes are ignored
        [InlineData("badData", null)]
        public void GivenProcedureNames_WhenLookingUpAHash_ThenOnlyCustomQueryProceduresMatch(string queryHash, string expectedProcedureName)
        {
            bool found = Procedures.TryGetProcedureName(queryHash, out string procedureName);

            Assert.Equal(expectedProcedureName != null, found);
            Assert.Equal(expectedProcedureName, procedureName);
        }
    }
}
