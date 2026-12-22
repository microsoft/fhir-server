// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

[Trait(Traits.OwningTeam, OwningTeam.Fhir)]
[Trait(Traits.Category, Categories.Search)]
public class SqlQueryStructuralValidatorTests
{
    private const string FilteredData = "DECLARE @FilteredData AS TABLE (T1 smallint, Sid1 bigint, IsMatch bit, IsPartial bit, Row int)\n";

    [Fact]
    public void GivenWellFormedSearchBatch_WhenValidated_ThenNoViolationsAreReported()
    {
        string sql = FilteredData + """
            ;WITH
            cte0 AS (SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1 FROM dbo.TokenSearchParam WHERE Code = @p0)
            ,cte1 AS (SELECT * FROM cte0 UNION ALL SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1 FROM dbo.Resource)
            INSERT INTO @FilteredData SELECT T1, Sid1, 1, 0, 1 FROM cte1
            OPTION (RECOMPILE)
            ;WITH cte2 AS (SELECT * FROM @FilteredData)
            SELECT * FROM cte2 UNION ALL SELECT * FROM @FilteredData OPTION (OPTIMIZE FOR UNKNOWN)
            """;

        Assert.Empty(SqlQueryStructuralValidator.FindViolations(sql, ["@p0"]));
    }

    [Fact]
    public void GivenSqlThatDoesNotParse_WhenValidated_ThenParseErrorIsReported()
    {
        string sql = "SELECT * FROM dbo.Resource OPTION (OPTIMIZE FOR UNKNOWN)\nOPTION (RECOMPILE)";

        AssertSingleViolation(SqlQueryStructuralValidator.FindViolations(sql, []), "parse error");
    }

    [Fact]
    public void GivenUnionBranchesWithDifferentColumnCounts_WhenValidated_ThenUnionMismatchIsReported()
    {
        string sql = """
            ;WITH
            cte0 AS (SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1 FROM dbo.Resource)
            ,cte1 AS (SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1, ResourceId AS SortValue FROM dbo.Resource)
            ,cte2 AS (SELECT * FROM cte0 UNION ALL SELECT * FROM cte1)
            SELECT count_big(*) FROM cte2
            """;

        AssertSingleViolation(SqlQueryStructuralValidator.FindViolations(sql, []), "combines 2 column(s) with 3 column(s)");
    }

    [Fact]
    public void GivenReferenceToUndeclaredCte_WhenValidated_ThenDanglingCteIsReported()
    {
        string sql = """
            ;WITH
            cte0 AS (SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1 FROM dbo.Resource)
            ,cte1 AS (SELECT T1, Sid1 FROM cte99)
            SELECT count_big(*) FROM cte1
            """;

        AssertSingleViolation(SqlQueryStructuralValidator.FindViolations(sql, []), "'cte99'");
    }

    [Fact]
    public void GivenForwardReferenceToLaterCte_WhenValidated_ThenScopingViolationIsReported()
    {
        string sql = """
            ;WITH
            cte0 AS (SELECT T1, Sid1 FROM cte1)
            ,cte1 AS (SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1 FROM dbo.Resource)
            SELECT count_big(*) FROM cte0
            """;

        AssertSingleViolation(SqlQueryStructuralValidator.FindViolations(sql, []), "references 'cte1', which is not declared earlier");
    }

    [Fact]
    public void GivenParameterMismatch_WhenValidated_ThenUnboundAndUnusedParametersAreReported()
    {
        string sql = "SELECT * FROM dbo.Resource WHERE ResourceId = @p99";

        IReadOnlyList<string> violations = SqlQueryStructuralValidator.FindViolations(sql, ["@p0"]);

        Assert.Equal(2, violations.Count);
        Assert.Contains(violations, v => v.Contains("'@p99' is referenced in SQL but is not in the parameter collection"));
        Assert.Contains(violations, v => v.Contains("'@p0' is in the parameter collection but is never referenced"));
    }

    [Fact]
    public void GivenDuplicateCteName_WhenValidated_ThenDuplicateIsReported()
    {
        string sql = """
            ;WITH
            cte0 AS (SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1 FROM dbo.Resource)
            ,cte0 AS (SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1 FROM dbo.Resource)
            SELECT count_big(*) FROM cte0
            """;

        AssertSingleViolation(SqlQueryStructuralValidator.FindViolations(sql, []), "'cte0' is declared more than once");
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void GivenIncludeCteWithoutCompartmentPredicate_WhenSmartCompartmentRequired_ThenUnrestrictedJoinIsReported(bool requireSmartCompartment, int expectedViolations)
    {
        string sql = """
            ;WITH
            cte0 AS (SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1 FROM dbo.Resource)
            ,cte1 AS (
              SELECT DISTINCT refTarget.ResourceTypeId AS T1, refTarget.ResourceSurrogateId AS Sid1
              FROM dbo.ReferenceSearchParam refSource
                   JOIN dbo.Resource refTarget ON refSource.ReferenceResourceId = refTarget.ResourceId
              WHERE EXISTS (SELECT * FROM cte0 WHERE refSource.ResourceTypeId = T1 AND refSource.ResourceSurrogateId = Sid1)
            )
            SELECT count_big(*) FROM cte1
            """;

        IReadOnlyList<string> violations = SqlQueryStructuralValidator.FindViolations(sql, [], requireSmartCompartment);

        Assert.Equal(expectedViolations, violations.Count);
        Assert.All(violations, v => Assert.Contains("without a SMART compartment membership predicate", v));
    }

    [Fact]
    public void GivenIncludeCteWithOnlyOrdinaryResourceIdFilter_WhenSmartCompartmentRequired_ThenUnrestrictedJoinIsReported()
    {
        string sql = """
            ;WITH
            cte0 AS (
              SELECT DISTINCT refTarget.ResourceTypeId AS T1, refTarget.ResourceSurrogateId AS Sid1
              FROM dbo.ReferenceSearchParam refSource
                   JOIN dbo.Resource refTarget ON refSource.ReferenceResourceId = refTarget.ResourceId
              WHERE refTarget.ResourceId = @p0
            )
            SELECT count_big(*) FROM cte0
            """;

        AssertSingleViolation(SqlQueryStructuralValidator.FindViolations(sql, ["@p0"], requireSmartCompartmentOnIncludesOrChains: true), "without a SMART compartment membership predicate");
    }

    [Fact]
    public void GivenReferenceToColumnTheCteDoesNotProject_WhenValidated_ThenMissingColumnIsReported()
    {
        string sql = """
            ;WITH
            cte0 AS (SELECT ResourceSurrogateId AS Sid1 FROM dbo.Resource)
            SELECT cte0.SortValue FROM cte0
            """;

        AssertSingleViolation(SqlQueryStructuralValidator.FindViolations(sql, []), "'cte0.SortValue' at line 3 is not a column that 'cte0' projects");
    }

    private static void AssertSingleViolation(IReadOnlyList<string> violations, string expected)
    {
        string violation = Assert.Single(violations);
        Assert.Contains(expected, violation);
    }
}
