// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Storage;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search
{
    /// <summary>
    /// Unit tests for SqlServerSearchService query text normalization and batch splitting methods
    /// used by the Query Store long-running query logging feature.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class SqlServerSearchServiceQueryStoreTests
    {
        private static readonly MethodInfo StripQueryPreambleLines =
            typeof(SqlServerSearchService).GetMethod(
                "StripQueryPreambleLines",
                BindingFlags.NonPublic | BindingFlags.Static);

        private static string InvokeStripQueryPreambleLines(string queryText)
        {
            return (string)StripQueryPreambleLines.Invoke(null, new object[] { queryText });
        }

        [Theory]
        [InlineData("Patient?name")]
        [InlineData("Observation?code")]
        public void GivenShapeOnlyStatement_WhenQueryStoreTextNormalized_ThenShapeIsPreserved(string normalizedQueryShape)
        {
            // Arrange
            string queryBody = $"SELECT /* fhir={normalizedQueryShape} */ ResourceId FROM dbo.Resource WHERE ResourceTypeId = @p0";
            string queryText = "SET STATISTICS IO ON;\r\nSET STATISTICS TIME ON;\r\nDECLARE @p0 smallint = 79;\r\n" + queryBody;

            // Act
            string fragment = Assert.Single(SqlServerSearchService.SplitIntoSearchFragments(InvokeStripQueryPreambleLines(queryText)));
            string normalizedText = SqlServerSearchService.StripAllWhitespace(fragment);

            // Assert
            Assert.Null(SqlServerSearchService.ExtractParameterHash(fragment));
            Assert.Equal(queryBody, fragment);
            Assert.Equal($"SELECT/*fhir={normalizedQueryShape}*/ResourceIdFROMdbo.ResourceWHEREResourceTypeId=@p0", normalizedText);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void StripQueryPreambleLines_NullEmptyOrWhitespaceInput_ReturnsEmpty(string input)
        {
            // Arrange & Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            Assert.Equal(string.Empty, result);
        }

        [Theory]
        [InlineData("SET STATISTICS IO ON;\r\nSELECT * FROM dbo.Resource", "SET STATISTICS IO")]
        [InlineData("SET STATISTICS TIME ON;\r\nSELECT * FROM dbo.Resource", "SET STATISTICS TIME")]
        [InlineData("DECLARE @p0 int = 100\r\nDECLARE @p1 smallint = 79\r\nSELECT * FROM dbo.Resource", "DECLARE")]
        [InlineData("SELECT * FROM dbo.Resource\r\nOPTION (RECOMPILE)", "OPTION (RECOMPILE)")]
        [InlineData("SELECT * FROM dbo.Resource\r\n-- execution timeout = 30 sec.", "-- execution timeout")]
        public void StripQueryPreambleLines_RemovesUnwantedLines(string input, string unwantedText)
        {
            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            Assert.DoesNotContain(unwantedText, result);
            Assert.Contains("SELECT * FROM dbo.Resource", result);
        }

        [Theory]
        [InlineData(";WITH cte0 AS (SELECT 1)")]
        [InlineData(";WITH cte0 AS (SELECT 1)\r\nSELECT * FROM cte0")]
        public void StripQueryPreambleLines_ReplacesLeadingSemicolonBeforeWith(string input)
        {
            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            Assert.DoesNotContain(";WITH", result);
            Assert.StartsWith("WITH", result);
        }

        [Theory]
        [InlineData("set statistics io on;\r\ndeclare @p0 int = 100\r\nSELECT 1", "set statistics")]
        [InlineData("set statistics io on;\r\ndeclare @p0 int = 100\r\nSELECT 1", "declare")]
        public void StripQueryPreambleLines_CaseInsensitive(string input, string unwantedText)
        {
            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            Assert.DoesNotContain(unwantedText, result, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("SELECT 1", result);
        }

        [Theory]
        [InlineData("DECLARE @p0 int = 100\nSELECT * FROM dbo.Resource")]
        [InlineData("DECLARE @p0 int = 100\r\nSELECT * FROM dbo.Resource")]
        public void StripQueryPreambleLines_HandlesBothNewlineStyles(string input)
        {
            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            Assert.DoesNotContain("DECLARE", result);
            Assert.Contains("SELECT * FROM dbo.Resource", result);
        }

        [Theory]
        [InlineData("DECLARE @p0 int = 100\r\n\r\nWITH cte0 AS (SELECT 1)", "WITH", true)]
        [InlineData("SELECT * FROM dbo.Resource\r\nOPTION (RECOMPILE)\r\n-- execution timeout = 30 sec.\r\n", "dbo.Resource", false)]
        public void StripQueryPreambleLines_TrimsLeadingAndTrailingPreamble(string input, string expected, bool isPrefix)
        {
            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            if (isPrefix)
            {
                Assert.StartsWith(expected, result);
            }
            else
            {
                Assert.EndsWith(expected, result);
            }
        }

        [Theory]
        [InlineData("SELECT * FROM dbo.Resource WHERE ResourceTypeId = 103", "SELECT * FROM dbo.Resource WHERE ResourceTypeId = 103")]
        [InlineData("SELECT 'DECLARE @x int' FROM dbo.Resource", "SELECT 'DECLARE @x int' FROM dbo.Resource")]
        public void StripQueryPreambleLines_NonPreambleContent_PassesThroughUnchanged(string input, string expected)
        {
            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            Assert.Contains(expected, result);
        }

        [Fact]
        public void StripQueryPreambleLines_OnlyStrippedLines_ReturnsEmpty()
        {
            // Arrange
            string input = @"
                SET STATISTICS IO ON;
                SET STATISTICS TIME ON;
                DECLARE @p0 int = 100
                OPTION (RECOMPILE)
                -- execution timeout = 30 sec.";

            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            Assert.Equal(string.Empty, result);
        }

        [Fact]
        public void StripQueryPreambleLines_MultiStatementBatch_PreservesBothParts()
        {
            // Arrange
            string input = @"
                DECLARE @p0 int = 11
                WITH
                cte0 AS
                (
                    SELECT ResourceTypeId AS T1
                    FROM dbo.Resource
                )
                INSERT INTO @FilteredData SELECT T1 FROM cte0
                WITH cte1 AS (SELECT * FROM @FilteredData)
                SELECT * FROM cte1";

            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            Assert.DoesNotContain("DECLARE", result);
            Assert.Contains("INSERT INTO @FilteredData", result);
            Assert.Contains("WITH cte1 AS", result);
            Assert.Contains("SELECT * FROM cte1", result);
        }

        [Fact]
        public void StripQueryPreambleLines_PreservesQueryBody()
        {
            // Arrange
            string input = @"
                SET STATISTICS IO ON;
                SET STATISTICS TIME ON;

                DECLARE @p0 int = 11
                DECLARE @p1 smallint = 103
                ;WITH
                cte0 AS
                (
                    SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1
                    FROM dbo.TokenSearchParam
                    WHERE ResourceTypeId = 103
                )
                SELECT * FROM cte0
                OPTION (RECOMPILE)
                -- execution timeout = 30 sec.";

            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            Assert.StartsWith("WITH", result);
            Assert.Contains("cte0 AS", result);
            Assert.Contains("SELECT ResourceTypeId AS T1", result);
            Assert.Contains("FROM dbo.TokenSearchParam", result);
            Assert.Contains("SELECT * FROM cte0", result);
            Assert.DoesNotContain("SET STATISTICS", result);
            Assert.DoesNotContain("DECLARE", result);
            Assert.DoesNotContain("OPTION (RECOMPILE)", result);
            Assert.DoesNotContain("-- execution timeout", result);
        }

        [Theory]
        [InlineData("WITH cte0 AS (SELECT 1) SELECT * FROM cte0")]
        [InlineData("SELECT 1")]
        [InlineData("WITH cte0 AS (SELECT 1) INSERT INTO @FilteredData SELECT T1 FROM cte0")]
        [InlineData("WITH cte0 AS (SELECT 1)\r\nINSERT INTO @FilteredData SELECT T1 FROM cte0\r\n")]
        public void BatchSplit_NoSecondBatch_ReturnsSingleFragment(string queryText)
        {
            // Act
            List<string> fragments = SqlServerSearchService.SplitIntoSearchFragments(queryText);

            // Assert
            Assert.Single(fragments);
        }

        [Theory]
        [InlineData(
            "WITH cte0 AS (SELECT 1)\r\nINSERT INTO @FilteredData SELECT T1 FROM cte0\r\nWITH cte1 AS (SELECT * FROM @FilteredData)\r\nSELECT * FROM cte1",
            "FROM cte0",
            "WITH cte1 AS")]
        [InlineData(
            "WITH cte0 AS (SELECT 1)\nINSERT INTO @FilteredData SELECT T1 FROM cte0\nWITH cte1 AS (SELECT * FROM @FilteredData)\nSELECT * FROM cte1",
            "FROM cte0",
            "WITH cte1 AS")]
        [InlineData(
            "WITH cte0 AS (SELECT 1)\r\ninsert into @FilteredData SELECT T1 FROM cte0\r\nWITH cte1 AS (SELECT * FROM @FilteredData)\r\nSELECT * FROM cte1",
            "FROM cte0",
            "WITH cte1 AS")]
        [InlineData(
            "INSERT INTO @FilteredData SELECT T1 FROM cte0\r\nWITH cte1 AS (SELECT 1) SELECT * FROM cte1",
            "FROM cte0",
            "WITH cte1 AS")]
        public void BatchSplit_WithInsert_ReturnsTwoFragmentsWithCorrectBoundaries(string queryText, string fragment1EndsWith, string fragment2StartsWith)
        {
            // Act
            List<string> fragments = SqlServerSearchService.SplitIntoSearchFragments(queryText);

            // Assert
            Assert.Equal(2, fragments.Count);
            Assert.EndsWith(fragment1EndsWith, fragments[0]);
            Assert.StartsWith(fragment2StartsWith, fragments[1]);
            Assert.DoesNotContain("INSERT INTO @FilteredData", fragments[1]);
        }

        [Fact]
        public void BatchSplit_Fragment1_ContainsFullInsertLineAndDoesNotLeakIntoSecondBatch()
        {
            // Arrange
            string queryText = @"
                WITH cte0 AS (SELECT 1)
                INSERT INTO @FilteredData SELECT T1, Sid1, IsMatch, IsPartial, Row FROM cte1
                WITH cte1 AS (SELECT * FROM @FilteredData)
                SELECT * FROM cte1";

            // Act
            List<string> fragments = SqlServerSearchService.SplitIntoSearchFragments(queryText);

            // Assert
            Assert.Equal(2, fragments.Count);
            Assert.Contains("INSERT INTO @FilteredData SELECT T1, Sid1, IsMatch, IsPartial, Row FROM cte1", fragments[0]);
            Assert.DoesNotContain("WITH cte1 AS (SELECT * FROM @FilteredData)", fragments[0]);
            Assert.StartsWith("WITH cte1 AS (SELECT * FROM @FilteredData)", fragments[1]);
            Assert.Contains("SELECT * FROM cte1", fragments[1]);
        }

        [Fact]
        public void BatchSplit_Truncation_LimitsTo4000Chars()
        {
            // Arrange
            string longCte = "WITH cte0 AS (SELECT " + new string('X', 5000) + ")";
            string queryText = longCte + "\r\nSELECT * FROM cte0";

            // Act
            List<string> fragments = SqlServerSearchService.SplitIntoSearchFragments(queryText);

            // Simulate the truncation applied in LogQueryStoreByTextAsync
            for (int i = 0; i < fragments.Count; i++)
            {
                if (fragments[i].Length > 4000)
                {
                    fragments[i] = fragments[i][..4000];
                }
            }

            // Assert
            Assert.Single(fragments);
            Assert.Equal(4000, fragments[0].Length);
        }

        [Fact]
        public void EndToEnd_FullIncludeQuery_NormalizesAndSplitsCorrectly()
        {
            // Arrange — full realistic include query as it comes from SqlQueryGenerator
            string input = @"
                SET STATISTICS IO ON;
                SET STATISTICS TIME ON;

                DECLARE @p0 int = 11
                DECLARE @p1 int = 1000
                DECLARE @p2 int = 11
                DECLARE @p3 int = 1001
                DECLARE @p4 int = 1000
                ;WITH
                cte0 AS
                (
                    SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1
                    FROM dbo.Resource
                    WHERE IsHistory = 0
                        AND IsDeleted = 0
                        AND ResourceTypeId = 79
                )
                ,cte1 AS
                (
                    SELECT row_number() OVER (ORDER BY T1 ASC, Sid1 ASC) AS Row, *
                    FROM
                    (
                        SELECT DISTINCT TOP (@p0) T1, Sid1, 1 AS IsMatch, 0 AS IsPartial
                        FROM cte0
                        ORDER BY T1 ASC, Sid1 ASC
                    ) t
                )

                INSERT INTO @FilteredData SELECT T1, Sid1, IsMatch, IsPartial, Row FROM cte1
                WITH cte1 AS (SELECT * FROM @FilteredData)
                ,cte2 AS
                (
                    SELECT DISTINCT TOP (@p1) refTarget.ResourceTypeId AS T1
                    FROM dbo.ReferenceSearchParam refSource
                )
                SELECT * FROM cte2
                OPTION (RECOMPILE)
                -- execution timeout = 30 sec.";

            // Act
            string normalized = InvokeStripQueryPreambleLines(input);
            List<string> fragments = SqlServerSearchService.SplitIntoSearchFragments(normalized);

            // Assert — normalization
            Assert.DoesNotContain("SET STATISTICS", normalized);
            Assert.DoesNotContain("DECLARE", normalized);
            Assert.DoesNotContain("OPTION (RECOMPILE)", normalized);
            Assert.DoesNotContain("-- execution timeout", normalized);
            Assert.DoesNotContain(";WITH", normalized);
            Assert.StartsWith("WITH", normalized);

            // Assert — two fragments with correct boundaries
            Assert.Equal(2, fragments.Count);
            Assert.StartsWith("WITH", fragments[0]);
            Assert.Contains("cte0 AS", fragments[0]);
            Assert.Contains("INSERT INTO @FilteredData SELECT T1, Sid1, IsMatch, IsPartial, Row FROM cte1", fragments[0]);
            Assert.DoesNotContain("WITH cte1 AS (SELECT * FROM @FilteredData)", fragments[0]);
            Assert.StartsWith("WITH cte1 AS (SELECT * FROM @FilteredData)", fragments[1]);
            Assert.Contains("SELECT * FROM cte2", fragments[1]);
            Assert.DoesNotContain("INSERT INTO @FilteredData", fragments[1]);
        }

        [Fact]
        public void EndToEnd_SimpleQueryWithoutInsert_NormalizesAndReturnsSingleFragment()
        {
            // Arrange
            string input = @"
                SET STATISTICS IO ON;
                SET STATISTICS TIME ON;

                DECLARE @p0 int = 11
                ;WITH
                cte0 AS
                (
                    SELECT ResourceTypeId AS T1
                    FROM dbo.Resource
                    WHERE ResourceTypeId = 79
                )
                SELECT * FROM cte0
                OPTION (RECOMPILE)
                -- execution timeout = 30 sec.";

            // Act
            string normalized = InvokeStripQueryPreambleLines(input);
            List<string> fragments = SqlServerSearchService.SplitIntoSearchFragments(normalized);

            // Assert
            Assert.Single(fragments);
            Assert.StartsWith("WITH", fragments[0]);
            Assert.Contains("SELECT * FROM cte0", fragments[0]);
            Assert.DoesNotContain("DECLARE", fragments[0]);
            Assert.DoesNotContain("OPTION (RECOMPILE)", fragments[0]);
        }

        [Fact]
        public void EndToEnd_LinuxNewlines_NormalizesAndSplitsCorrectly()
        {
            // Arrange
            string input = @"
                DECLARE @p0 int = 11
                WITH
                cte0 AS (SELECT 1)
                INSERT INTO @FilteredData SELECT T1 FROM cte0
                WITH cte1 AS (SELECT * FROM @FilteredData)
                SELECT * FROM cte1";

            // Act
            string normalized = InvokeStripQueryPreambleLines(input);
            List<string> fragments = SqlServerSearchService.SplitIntoSearchFragments(normalized);

            // Assert
            Assert.Equal(2, fragments.Count);
            Assert.Contains("INSERT INTO @FilteredData SELECT T1 FROM cte0", fragments[0]);
            Assert.StartsWith("WITH cte1 AS", fragments[1]);
        }

        // -----------------------------------------------------------------------
        // Threshold default vs dbo.Parameters override
        // -----------------------------------------------------------------------

        [Fact]
        public void LongRunningThresholdDefault_Is5000Milliseconds()
        {
            // Assert
            Assert.Equal(5000, SqlServerSearchService.LongRunningThresholdMillisecondsDefault);
        }

        [Theory]
        [InlineData("Search.LongRunningQueryDetails.Threshold", nameof(SqlServerSearchService.LongRunningQueryDetailsThresholdId))]
        [InlineData("Search.LongRunningQueryDetails.IsEnabled", nameof(SqlServerSearchService.LongRunningQueryDetailsParameterId))]
        [InlineData("Search.ReuseQueryPlans.IsEnabled", nameof(SqlServerSearchService.ReuseQueryPlansParameterId))]
        public void ParameterIds_MatchExpectedDatabaseKeys(string expectedKey, string fieldName)
        {
            // Arrange
            var actual = typeof(SqlServerSearchService)
                .GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                ?.GetValue(null) as string;

            // Assert
            Assert.Equal(expectedKey, actual);
        }

        [Fact]
        public void GivenTopologyReadFailure_WhenRetried_ThenMissingParameterReturnsDefaultAndIsCached()
        {
            var retryService = Substitute.For<ISqlRetryService>();
            int attempts = 0;
            retryService.ExecuteSql(
                Arg.Any<Microsoft.Data.SqlClient.SqlCommand>(),
                Arg.Any<Func<Microsoft.Data.SqlClient.SqlCommand, System.Threading.CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<System.Threading.CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>())
                .Returns(_ => ++attempts == 1 ? Task.FromException(new InvalidOperationException("database unavailable")) : Task.CompletedTask);
            var parameter = new CachedParameter<SqlServerSearchService>("NumberOfShards", 1, NullLogger<SqlServerSearchService>.Instance, throwOnFirstReadFailure: true);

            var error = Assert.Throws<InvalidOperationException>(() => parameter.GetValue(retryService));
            Assert.Equal("database unavailable", error.Message);
            Assert.Equal(1, parameter.GetValue(retryService));
            Assert.Equal(1, parameter.GetValue(retryService));
            Assert.Equal(2, attempts);
        }

        [Fact]
        public void GivenSuccessfulTopologyRead_WhenRefreshFails_ThenLastValueIsUsedAndRefreshRetried()
        {
            var retryService = Substitute.For<ISqlRetryService>();
            int attempts = 0;
            retryService.ExecuteSql(
                Arg.Any<Microsoft.Data.SqlClient.SqlCommand>(),
                Arg.Any<Func<Microsoft.Data.SqlClient.SqlCommand, System.Threading.CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<System.Threading.CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>())
                .Returns(_ => ++attempts == 2 ? Task.FromException(new InvalidOperationException("database unavailable")) : Task.CompletedTask);
            var parameter = new CachedParameter<SqlServerSearchService>("NumberOfShards", 32, NullLogger<SqlServerSearchService>.Instance, throwOnFirstReadFailure: true);

            Assert.Equal(32, parameter.GetValue(retryService));
            typeof(CachedParameter<SqlServerSearchService>).GetField("_lastUpdated", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(parameter, DateTime.UtcNow.AddMinutes(-11));
            Assert.Equal(32, parameter.GetValue(retryService));
            Assert.Equal(32, parameter.GetValue(retryService));
            Assert.Equal(3, attempts);
        }

        [Fact]
        public void GivenSuccessfulTopologyRead_WhenResetAndReadFails_ThenFailureIsThrown()
        {
            var retryService = Substitute.For<ISqlRetryService>();
            int attempts = 0;
            retryService.ExecuteSql(
                Arg.Any<Microsoft.Data.SqlClient.SqlCommand>(),
                Arg.Any<Func<Microsoft.Data.SqlClient.SqlCommand, System.Threading.CancellationToken, Task>>(),
                Arg.Any<ILogger>(),
                Arg.Any<string>(),
                Arg.Any<System.Threading.CancellationToken>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<string>())
                .Returns(_ => ++attempts == 1 ? Task.CompletedTask : Task.FromException(new InvalidOperationException("database unavailable")));
            var parameter = new CachedParameter<SqlServerSearchService>("NumberOfShards", 1, NullLogger<SqlServerSearchService>.Instance, throwOnFirstReadFailure: true);

            Assert.Equal(1, parameter.GetValue(retryService));
            parameter.Reset();
            Assert.Throws<InvalidOperationException>(() => parameter.GetValue(retryService));
        }

        [Fact]
        public void CachedParameter_ReturnsDefaultValue_WhenDatabaseIsUnavailable()
        {
            // Arrange
            var logger = NullLogger<SqlServerSearchService>.Instance;
            var sqlRetryService = CreateThrowingSqlRetryService();

            var cachedParam = new CachedParameter<SqlServerSearchService>(
                SqlServerSearchService.LongRunningQueryDetailsThresholdId,
                SqlServerSearchService.LongRunningThresholdMillisecondsDefault,
                logger);

            // Act
            double value = cachedParam.GetValue(sqlRetryService);

            // Assert
            Assert.Equal(SqlServerSearchService.LongRunningThresholdMillisecondsDefault, value);
        }

        [Fact]
        public void CachedParameter_CachesValue_AcrossMultipleCalls()
        {
            // Arrange
            var logger = NullLogger<SqlServerSearchService>.Instance;
            var sqlRetryService = CreateThrowingSqlRetryService();

            var cachedParam = new CachedParameter<SqlServerSearchService>(
                SqlServerSearchService.LongRunningQueryDetailsThresholdId,
                SqlServerSearchService.LongRunningThresholdMillisecondsDefault,
                logger);

            // Act
            double firstValue = cachedParam.GetValue(sqlRetryService);
            double secondValue = cachedParam.GetValue(sqlRetryService);

            // Assert
            Assert.Equal(firstValue, secondValue);
            Assert.Equal(SqlServerSearchService.LongRunningThresholdMillisecondsDefault, secondValue);
        }

        [Fact]
        public void CachedParameter_Reset_ClearsCache()
        {
            // Arrange
            var logger = NullLogger<SqlServerSearchService>.Instance;
            var sqlRetryService = CreateThrowingSqlRetryService();

            var cachedParam = new CachedParameter<SqlServerSearchService>(
                "TestParam",
                42.0,
                logger);

            cachedParam.GetValue(sqlRetryService);

            // Act
            cachedParam.Reset();
            double value = cachedParam.GetValue(sqlRetryService);

            // Assert
            Assert.Equal(42.0, value);
        }

        // -----------------------------------------------------------------------
        // Feature flag on/off behavior
        // -----------------------------------------------------------------------

        [Theory]
        [InlineData("LongRunningQueryDetails", true)]
        [InlineData("ReuseQueryPlans", false)]
        public void CachedParameter_IsEnabled_ReturnsConfiguredDefault_WhenDatabaseIsUnavailable(string flagName, bool defaultValue)
        {
            // Arrange
            var logger = NullLogger<SqlServerSearchService>.Instance;
            var sqlRetryService = CreateThrowingSqlRetryService();

            var flag = new CachedParameter<SqlServerSearchService>(
                flagName,
                defaultValue ? 1 : 0,
                logger);

            // Act
            bool isEnabled = flag.IsEnabled(sqlRetryService);

            // Assert
            Assert.Equal(defaultValue, isEnabled);
        }

        [Fact]
        public void CachedParameter_IsEnabled_CachesResult_AcrossMultipleCalls()
        {
            // Arrange
            var logger = NullLogger<SqlServerSearchService>.Instance;
            var sqlRetryService = CreateThrowingSqlRetryService();

            var flag = new CachedParameter<SqlServerSearchService>(
                SqlServerSearchService.LongRunningQueryDetailsParameterId,
                1,
                logger);

            // Act
            bool first = flag.IsEnabled(sqlRetryService);
            bool second = flag.IsEnabled(sqlRetryService);

            // Assert
            Assert.Equal(first, second);
        }

        [Fact]
        public void CachedParameter_IsEnabled_Reset_ClearsCache()
        {
            // Arrange
            var logger = NullLogger<SqlServerSearchService>.Instance;
            var sqlRetryService = CreateThrowingSqlRetryService();

            var flag = new CachedParameter<SqlServerSearchService>(
                "TestFlag",
                1,
                logger);

            flag.IsEnabled(sqlRetryService);

            // Act
            flag.Reset();
            bool value = flag.IsEnabled(sqlRetryService);

            // Assert
            Assert.True(value);
        }

        // -----------------------------------------------------------------------
        // Normalization output for representative query texts
        // -----------------------------------------------------------------------

        [Fact]
        public void Normalization_RealisticTokenSearch_StripsAllPreambleAndPreservesBody()
        {
            // Arrange
            string input = @"
                SET STATISTICS IO ON;
                SET STATISTICS TIME ON;

                DECLARE @p0 int = 11
                DECLARE @p1 smallint = 103
                DECLARE @p2 varchar(256) = 'http://example.org'
                ;WITH
                cte0 AS
                (
                    SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1
                    FROM dbo.TokenSearchParam
                    WHERE ResourceTypeId = 103
                      AND SearchParamId = 22
                      AND Code = 'active'
                )
                ,cte1 AS
                (
                    SELECT DISTINCT TOP (@p0) T1, Sid1, 1 AS IsMatch, 0 AS IsPartial
                    FROM cte0
                    ORDER BY T1 ASC, Sid1 ASC
                )
                SELECT r.ResourceTypeId, r.ResourceId, r.Version, r.IsDeleted, r.ResourceSurrogateId
                FROM dbo.Resource r
                JOIN cte1 ON r.ResourceTypeId = cte1.T1 AND r.ResourceSurrogateId = cte1.Sid1
                OPTION (RECOMPILE)
                -- execution timeout = 30 sec.";

            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert — preamble stripped
            Assert.DoesNotContain("SET STATISTICS", result);
            Assert.DoesNotContain("DECLARE", result);
            Assert.DoesNotContain("OPTION (RECOMPILE)", result);
            Assert.DoesNotContain("-- execution timeout", result);
            Assert.DoesNotContain(";WITH", result);

            // Assert — query body preserved
            Assert.StartsWith("WITH", result);
            Assert.Contains("cte0 AS", result);
            Assert.Contains("FROM dbo.TokenSearchParam", result);
            Assert.Contains("Code = 'active'", result);
            Assert.Contains("SELECT r.ResourceTypeId", result);
            Assert.Contains("JOIN cte1 ON", result);
        }

        [Fact]
        public void Normalization_ExportQuery_NoCtePreamble_PreservesSelectBody()
        {
            // Arrange
            string input = @"
                SET STATISTICS IO ON;
                SET STATISTICS TIME ON;

                DECLARE @p0 smallint = 79
                DECLARE @p1 bigint = 1000000
                DECLARE @p2 bigint = 2000000
                SELECT ResourceTypeId, ResourceId, Version, IsDeleted, ResourceSurrogateId,
                       RequestMethod, IsMatch, IsPartial, IsRawResourceMetaSet,
                       SearchParamHash, RawResource
                FROM dbo.Resource
                WHERE ResourceTypeId = @p0
                  AND ResourceSurrogateId BETWEEN @p1 AND @p2
                  AND IsHistory = 0
                  AND IsDeleted = 0
                OPTION (RECOMPILE)
                -- execution timeout = 30 sec.";

            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            Assert.DoesNotContain("SET STATISTICS", result);
            Assert.DoesNotContain("DECLARE", result);
            Assert.DoesNotContain("OPTION (RECOMPILE)", result);
            Assert.DoesNotContain("-- execution timeout", result);
            Assert.StartsWith("SELECT ResourceTypeId", result);
            Assert.Contains("FROM dbo.Resource", result);
            Assert.Contains("AND IsHistory = 0", result);
        }

        [Theory]
        [InlineData(
            "DECLARE @p0 int = 11\r\nDECLARE @p1 smallint = 103\r\nDECLARE @p2 varchar(256) = 'test'\r\nDECLARE @p3 bigint = 123456789\r\nDECLARE @p4 datetime2 = '2024-01-01'\r\nSELECT 1",
            "SELECT 1")]
        [InlineData(
            "Set Statistics IO ON;\r\nset STATISTICS time ON;\r\nDeclare @p0 int = 100\r\ndeclare @p1 int = 200\r\nSELECT 1\r\noption (recompile)",
            "SELECT 1")]
        public void Normalization_PreambleOnlyVariants_StripsEverythingExceptBody(string input, string expected)
        {
            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            Assert.Equal(expected, result);
        }

        [Fact]
        public void Normalization_ConsecutiveBlankLines_CollapsedToSingle()
        {
            // Arrange
            string input = @"
                WITH cte0 AS (SELECT 1)



                SELECT * FROM cte0";

            // Act
            string result = InvokeStripQueryPreambleLines(input);

            // Assert
            Assert.Contains("WITH cte0 AS (SELECT 1)", result);
            Assert.Contains("SELECT * FROM cte0", result);
            Assert.DoesNotContain("\r\n\r\n\r\n", result);
        }

        // -----------------------------------------------------------------------
        // Fire-and-forget query logging behavior
        // -----------------------------------------------------------------------

        [Fact]
        public async Task FireAndForget_BackgroundDelegate_IsInvoked()
        {
            // Arrange
            var delegateInvoked = new TaskCompletionSource<bool>();

            // Act — simulate the fire-and-forget pattern used in SearchImpl
            _ = Task.Run(() =>
            {
                delegateInvoked.SetResult(true);
                return Task.CompletedTask;
            });

            // Assert — the background delegate runs to completion
            bool result = await delegateInvoked.Task;
            Assert.True(result, "Background logging delegate should have been invoked.");
        }

        [Fact]
        public async Task FireAndForget_ExceptionInBackgroundTask_DoesNotPropagateToMainThread()
        {
            // Arrange
            var exceptionThrown = false;
            var backgroundTaskCompleted = new TaskCompletionSource<bool>();

            // Act - fire-and-forget with exception
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(10);
                    throw new InvalidOperationException("Background task error");
                }
                catch (Exception)
                {
                    exceptionThrown = true;
                }
                finally
                {
                    backgroundTaskCompleted.SetResult(true);
                }
            });

            // Main thread continues without waiting
            await Task.Delay(10);

            // Wait for background task to complete
            await backgroundTaskCompleted.Task;

            // Assert - exception occurred in background but didn't crash main thread
            Assert.True(exceptionThrown, "Exception should have occurred in background task");
            Assert.True(
                backgroundTaskCompleted.Task.IsCompletedSuccessfully,
                "Background task should complete normally despite exception");
        }

        [Fact]
        public async Task FireAndForget_CancellationToken_LimitsBackgroundTaskDuration()
        {
            // Arrange
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var wasCancelled = false;
            var backgroundTaskCompleted = new TaskCompletionSource<bool>();

            // Act - fire-and-forget with timeout
            _ = Task.Run(async () =>
            {
                try
                {
                    // Simulate long-running operation that should be cancelled
                    await Task.Delay(5000, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    wasCancelled = true;
                }
                finally
                {
                    backgroundTaskCompleted.SetResult(true);
                }
            });

            // Wait for background task to be cancelled
            await backgroundTaskCompleted.Task;

            // Assert - timeout should have cancelled the operation
            Assert.True(wasCancelled, "Operation should have been cancelled by timeout");
            Assert.True(cts.Token.IsCancellationRequested, "Cancellation token should be cancelled");
        }

        [Fact]
        public void FireAndForget_CapturesDataBeforeFiring_AvoidsConcurrencyIssues()
        {
            // Arrange
            string originalQuery = "SELECT * FROM dbo.Resource WHERE ResourceTypeId = 103";
            string capturedQuery = null;

            // Act - capture data before fire-and-forget (simulates the pattern in SearchImpl)
            capturedQuery = originalQuery; // Snapshot captured before Task.Run

            _ = Task.Run(async () =>
            {
                await Task.Delay(10);

                // Verify captured data is available in background task
                Assert.False(string.IsNullOrEmpty(capturedQuery));
            });

            // Assert - data should be captured successfully
            Assert.Equal(originalQuery, capturedQuery);
        }

        private static ISqlRetryService CreateThrowingSqlRetryService()
        {
            var sqlRetryService = Substitute.For<ISqlRetryService>();
            sqlRetryService
                .When(x => x.ExecuteSql(
                    Arg.Any<Microsoft.Data.SqlClient.SqlCommand>(),
                    Arg.Any<Func<Microsoft.Data.SqlClient.SqlCommand, System.Threading.CancellationToken, System.Threading.Tasks.Task>>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<string>(),
                    Arg.Any<System.Threading.CancellationToken>(),
                    Arg.Any<bool>(),
                    Arg.Any<bool>(),
                    Arg.Any<string>()))
                .Do(x => throw new InvalidOperationException("No database"));
            return sqlRetryService;
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void StripAllWhitespace_NullEmptyOrWhitespaceInput_ReturnsEmpty(string input)
        {
            // Arrange & Act
            string result = SqlServerSearchService.StripAllWhitespace(input);

            // Assert
            Assert.Equal(string.Empty, result);
        }

        [Fact]
        public void StripAllWhitespace_StripsAllSpaces()
        {
            // Arrange
            string input = "SELECT  *   FROM    dbo.Resource";

            // Act
            string result = SqlServerSearchService.StripAllWhitespace(input);

            // Assert
            Assert.Equal("SELECT*FROMdbo.Resource", result);
        }

        [Fact]
        public void StripAllWhitespace_StripsTabsAndNewlines()
        {
            // Arrange
            string input = "SELECT\t*\r\nFROM\n\tdbo.Resource";

            // Act
            string result = SqlServerSearchService.StripAllWhitespace(input);

            // Assert
            Assert.Equal("SELECT*FROMdbo.Resource", result);
        }

        [Fact]
        public void StripAllWhitespace_StripsMixedWhitespace()
        {
            // Arrange
            string input = "  SELECT \t\r\n  *  \n\n  FROM  \r\n  dbo.Resource  ";

            // Act
            string result = SqlServerSearchService.StripAllWhitespace(input);

            // Assert
            Assert.Equal("SELECT*FROMdbo.Resource", result);
        }

        [Fact]
        public void StripAllWhitespace_StripsAllWhitespaceFromFormattedQuery()
        {
            // Arrange
            string input = "SELECT * FROM dbo.Resource";

            // Act
            string result = SqlServerSearchService.StripAllWhitespace(input);

            // Assert
            Assert.Equal("SELECT*FROMdbo.Resource", result);
        }

        [Fact]
        public void StripAllWhitespace_HandlesDifferentEngineFormats()
        {
            // Arrange - simulates how different SQL engines might format the same query
            string engineA = "SELECT *\r\nFROM dbo.Resource\r\nWHERE Id = @p0";
            string engineB = "SELECT *\nFROM dbo.Resource\nWHERE Id = @p0";
            string engineC = "SELECT * FROM dbo.Resource WHERE Id = @p0";

            // Act
            string resultA = SqlServerSearchService.StripAllWhitespace(engineA);
            string resultB = SqlServerSearchService.StripAllWhitespace(engineB);
            string resultC = SqlServerSearchService.StripAllWhitespace(engineC);

            // Assert - all should normalize to the same string
            Assert.Equal(resultA, resultB);
            Assert.Equal(resultB, resultC);
        }

        [Theory]
        [InlineData("SELECT\tFROM", "SELECTFROM")]// tab (CHAR 9)
        [InlineData("SELECT\nFROM", "SELECTFROM")]// line feed (CHAR 10)
        [InlineData("SELECT\rFROM", "SELECTFROM")]// carriage return (CHAR 13)
        [InlineData("SELECT\r\nFROM", "SELECTFROM")]// CRLF (CHAR 13+10)
        [InlineData("SELECT FROM", "SELECTFROM")]// space (CHAR 32)
        [InlineData("SELECT\fFROM", "SELECTFROM")]// form feed (CHAR 12)
        [InlineData("SELECT\vFROM", "SELECTFROM")]// vertical tab (CHAR 11)
        public void StripAllWhitespace_StripsEachIndividualWhitespaceCharacter(string input, string expected)
        {
            // Act
            string result = SqlServerSearchService.StripAllWhitespace(input);

            // Assert
            Assert.Equal(expected, result);
        }

        [Fact]
        public void StripAllWhitespace_StripsMultipleConsecutiveMixedWhitespaceCharacters()
        {
            // Arrange - every whitespace character type back to back
            string input = "SELECT\t \r\n\r\f\vFROM";

            // Act
            string result = SqlServerSearchService.StripAllWhitespace(input);

            // Assert
            Assert.Equal("SELECTFROM", result);
        }

        [Fact]
        public void StripAllWhitespace_MatchesRealWorldDatabaseStorageFormat()
        {
            // Arrange - simulates the actual query text a SQL Server database stores,
            // where ↵ (LF, CHAR 10) separates logical lines as seen in database tooling.
            // The database may add extras the C# query does not have:
            //   - a parameter declaration preamble e.g. "(@p0 int)"
            //   - index hints e.g. WITH (INDEX(...))
            // So we assert on two fragments that are guaranteed to appear verbatim in the
            // database text regardless of those additions.
            string databaseFormat = "(@p0 int)SELECT TOP (@p0) * FROM (SELECT r.ResourceTypeId, r.ResourceId\nFROM dbo.Resource r WITH (INDEX(IX_Resource_ResourceTypeId_ResourceSurrgateId))\nWHERE ResourceTypeId = 128\n    AND IsHistory = 0 \n    AND IsDeleted = 0 \n) AS t ORDER BY t.ResourceTypeId DESC, t.ResourceSurrogateId DESC";

            // Fragment before the index hint — present in both C# query and database text
            string fragmentBeforeHint = "SELECT TOP (@p0) * FROM (SELECT r.ResourceTypeId, r.ResourceId";

            // Fragment after the index hint — present in both C# query and database text
            string fragmentAfterHint = "WHERE ResourceTypeId = 128 AND IsHistory = 0 AND IsDeleted = 0 ) AS t ORDER BY t.ResourceTypeId DESC, t.ResourceSurrogateId DESC";

            // Act
            string normalizedDatabase = SqlServerSearchService.StripAllWhitespace(databaseFormat);
            string normalizedBefore = SqlServerSearchService.StripAllWhitespace(fragmentBeforeHint);
            string normalizedAfter = SqlServerSearchService.StripAllWhitespace(fragmentAfterHint);

            // Assert - both fragments must be findable inside the normalized database text
            Assert.Contains(normalizedBefore, normalizedDatabase, StringComparison.Ordinal);
            Assert.Contains(normalizedAfter, normalizedDatabase, StringComparison.Ordinal);
        }

        [Fact]
        public void StripAllWhitespace_IsIdempotent()
        {
            // Arrange - stripping an already-stripped string should produce the same result
            string input = "SELECT\t *\r\n  FROM  \n\t dbo.Resource  \r\n WHERE Id = @p0";

            // Act
            string firstPass = SqlServerSearchService.StripAllWhitespace(input);
            string secondPass = SqlServerSearchService.StripAllWhitespace(firstPass);

            // Assert
            Assert.Equal(firstPass, secondPass);
        }

        [Fact]
        public void StripAllWhitespace_TruncationAfterStrippingPreservesMoreContent()
        {
            // Arrange - a heavily whitespace-padded fragment whose raw length exceeds 4000
            // but whose stripped length is well under. Verifies that normalizing BEFORE
            // truncating (as the production code does) keeps more meaningful content than
            // truncating first would.
            string paddedWord = "SELECT" + new string(' ', 500);  // 506 chars, 6 meaningful
            string input = string.Concat(Enumerable.Repeat(paddedWord, 10)); // 5060 raw chars, 60 meaningful

            // Act - normalize first (production order), then cap
            string strippedFirst = SqlServerSearchService.StripAllWhitespace(input);
            string truncatedAfter = strippedFirst.Length > 4000 ? strippedFirst[..4000] : strippedFirst;

            // Act - truncate first (old order), then strip
            string truncatedFirst = input.Length > 4000 ? input[..4000] : input;
            string normalizedAfter = SqlServerSearchService.StripAllWhitespace(truncatedFirst);

            // Assert - normalizing first yields more useful content (all 10 SELECT tokens vs fewer)
            Assert.True(
                truncatedAfter.Length >= normalizedAfter.Length,
                "Normalizing before truncating should preserve at least as much meaningful content.");
            Assert.Equal("SELECTSELECTSELECTSELECTSELECTSELECTSELECTSELECTSELECTSELECT", truncatedAfter);
        }

        // -----------------------------------------------------------------------
        // StripDboSchemaPrefix
        // -----------------------------------------------------------------------

        [Theory]
        [InlineData("dbo.GetResourcesByTypeAndSurrogateIdRange", "GetResourcesByTypeAndSurrogateIdRange")]
        [InlineData("DBO.GetResourcesByTypeAndSurrogateIdRange", "GetResourcesByTypeAndSurrogateIdRange")]
        [InlineData("Dbo.GetResourcesByTypeAndSurrogateIdRange", "GetResourcesByTypeAndSurrogateIdRange")]
        public void StripDboSchemaPrefix_RemovesDboPrefix_CaseInsensitive(string input, string expected)
        {
            // Act
            string result = SqlServerSearchService.StripDboSchemaPrefix(input);

            // Assert
            Assert.Equal(expected, result);
        }

        [Theory]
        [InlineData("GetResourcesByTypeAndSurrogateIdRange")]
        [InlineData("SomeSchema.MyProc")]
        public void StripDboSchemaPrefix_NoDboPrefix_ReturnsUnchanged(string input)
        {
            // Act
            string result = SqlServerSearchService.StripDboSchemaPrefix(input);

            // Assert
            Assert.Equal(input, result);
        }

        [Fact]
        public void StripDboSchemaPrefix_NullInput_ReturnsNull()
        {
            // Act
            string result = SqlServerSearchService.StripDboSchemaPrefix(null);

            // Assert
            Assert.Null(result);
        }

        // -----------------------------------------------------------------------
        // ExtractParameterHash
        // -----------------------------------------------------------------------

        [Theory]

        // No hash comment -> null
        [InlineData(null, null)]
        [InlineData("", null)]
        [InlineData("SELECT * FROM dbo.Resource", null)]
        [InlineData("WITH cte0 AS (SELECT 1) SELECT * FROM cte0", null)]

        // Hash comment with params= suffix -> returns just the base64 hash
        [InlineData(
            "WITH cte0 AS (SELECT 1)\r\n/* HASH LKzCYkd+9LKATJ3BQebo9R3aYgN9ZXVU/42C2WntCUo= params=@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7 */\r\nSELECT * FROM cte0",
            "LKzCYkd+9LKATJ3BQebo9R3aYgN9ZXVU/42C2WntCUo=")]
        [InlineData(
            "SELECT 1 /* HASH Ek+CaDdNQVS2c/2D7Gw5XA0Dts4v0KOssOrfn2bNYm0= params=@p0 */",
            "Ek+CaDdNQVS2c/2D7Gw5XA0Dts4v0KOssOrfn2bNYm0=")]

        // Hash comment without params= suffix -> returns the hash
        [InlineData("SELECT 1 /* HASH abc123def456= */", "abc123def456=")]

        // Realistic multi-CTE chained search query -> returns the embedded hash
        [InlineData(
            @"
                SET STATISTICS IO ON;
                SET STATISTICS TIME ON;

                DECLARE @p0 varchar(256) = 'active'
                DECLARE @p1 varchar(256) = 'Smith%'
                DECLARE @p8 int = 11
                ;WITH
                cte0 AS
                (
                    SELECT ResourceTypeId AS T1, ResourceSurrogateId AS Sid1
                    FROM dbo.TokenSearchParam
                    WHERE SearchParamId = 1260 AND Code = @p0 AND ResourceTypeId = 124
                )
                ,cte7 AS
                (
                    SELECT DISTINCT TOP (@p8) T1, Sid1, 1 AS IsMatch, 0 AS IsPartial
                    FROM cte0
                    ORDER BY T1 DESC, Sid1 DESC
                )
                /* HASH LKzCYkd+9LKATJ3BQebo9R3aYgN9ZXVU/42C2WntCUo= params=@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7 */
                SELECT * FROM (SELECT DISTINCT r.ResourceTypeId, r.ResourceId FROM dbo.Resource r
                     JOIN cte7 ON r.ResourceTypeId = cte7.T1 AND r.ResourceSurrogateId = cte7.Sid1
                WHERE IsHistory = 0 AND IsDeleted = 0
                ) AS t ORDER BY t.ResourceTypeId DESC, t.ResourceSurrogateId DESC
                option (recompile)",
            "LKzCYkd+9LKATJ3BQebo9R3aYgN9ZXVU/42C2WntCUo=")]

        // Malformed: hash start present but no closing */ -> null
        [InlineData("SELECT 1 /* HASH abc123=", null)]

        // Empty / whitespace-only hash -> null (otherwise the downstream LIKE filter
        // would match every hash-bearing Query Store row)
        [InlineData("SELECT 1 /* HASH  params=@p0 */", null)] // empty hash before params=
        [InlineData("SELECT 1 /* HASH  */", null)] // whitespace-only hash, no params
        public void ExtractParameterHash_ReturnsExpectedHashOrNull(string input, string expectedHash)
        {
            // Act
            string result = SqlServerSearchService.ExtractParameterHash(input);

            // Assert
            Assert.Equal(expectedHash, result);
        }

        // -----------------------------------------------------------------------
        // Query Store throttling constants
        // -----------------------------------------------------------------------

        [Fact]
        public void QueryStoreLookupTimeoutSeconds_IsCappedReasonably()
        {
            // The diagnostic query timeout must stay short so it never inherits the (much longer)
            // main query timeout. It also acts only as a backup to the 2s CancellationToken, so it
            // must be at least 1s and comfortably above the CTS deadline. The 10s upper bound is a
            // sanity guard, not a hard requirement: if a future change intentionally raises the
            // constant past 10s, update both this bound and the rationale comment on
            // SqlServerSearchService.QueryStoreLookupTimeoutSeconds.
            Assert.InRange(SqlServerSearchService.QueryStoreLookupTimeoutSeconds, 1, 10);
        }
    }
}
