// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.ValueSets;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

/// <summary>
/// SMART compartment candidate predicates emitted through <see cref="SmartCompartmentPredicateSqlWriter"/> for include and chain candidates, plus the fail-closed root guard.
/// </summary>
public partial class SqlQueryGeneratorTests
{
    [Theory]
    [InlineData(false, "refTarget")]
    [InlineData(true, "refSource")]
    public void GivenSmartCompartmentInclude_WhenSqlGenerated_ThenCandidateMembershipIsCheckedBeforeBranchLimit(
        bool reversed,
        string candidateAlias)
    {
        // Arrange
        var includeParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var membershipParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/DiagnosticReport-subject");
        var includeParameter = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            includeParameterUrl,
            null,
            "Observation.subject",
            ["Patient"]);
        var includeExpression = new IncludeExpression(
            ["Observation"],
            includeParameter,
            "Observation",
            "Patient",
            null,
            false,
            reversed,
            false);
        var membership = new SmartCompartmentMembershipContext(
            "Patient",
            "patient-a",
            ["Practitioner"],
            [new SmartCompartmentMembershipRule("DiagnosticReport", [membershipParameterUrl])]);
        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, includeExpression, SearchParamTableExpressionKind.Include),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeLimit),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeUnionAll),
            ],
            [],
            membership);
        SearchOptions searchOptions = new()
        {
            IncludeCount = 1,
            MaxItemCount = 10,
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.Latest,
        };

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(includeParameterUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(membershipParameterUrl).Returns((short)41);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        // Assert
        string generatedSql = _strBuilder.ToString();
        Assert.Contains("smartCompartmentMembership", generatedSql);
        Assert.Contains($"smartCompartmentMembership.ResourceTypeId = {candidateAlias}.ResourceTypeId", generatedSql);
        Assert.Contains($"smartCompartmentMembership.ResourceSurrogateId = {candidateAlias}.ResourceSurrogateId", generatedSql);
        Assert.Contains("smartCompartmentMembership.BaseUri IS NULL", generatedSql);
        Assert.DoesNotContain("OPTION (RECOMPILE)", generatedSql);
        _fhirModel.Received(1).GetSearchParamId(membershipParameterUrl);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivenIncludeWithoutSmartCompartmentMembership_WhenSqlGenerated_ThenNoCandidatePredicateIsEmitted(bool reversed)
    {
        // Arrange - same include shape as the SMART compartment test, but no membership attached
        // (non-SMART request). The candidate authorization predicate must not appear.
        var includeParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var includeParameter = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            includeParameterUrl,
            null,
            "Observation.subject",
            ["Patient"]);
        var includeExpression = new IncludeExpression(
            ["Observation"],
            includeParameter,
            "Observation",
            "Patient",
            null,
            false,
            reversed,
            false);
        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, includeExpression, SearchParamTableExpressionKind.Include),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeLimit),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeUnionAll),
            ],
            []);
        SearchOptions searchOptions = new()
        {
            IncludeCount = 1,
            MaxItemCount = 10,
            Sort = [],
            ResourceVersionTypes = ResourceVersionType.Latest,
        };

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(includeParameterUrl).Returns((short)40);

        // Act
        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        // Assert
        string generatedSql = _strBuilder.ToString();
        Assert.DoesNotContain("smartCompartmentMembership", generatedSql);
        Assert.DoesNotContain("smartCompartmentRoot", generatedSql);
    }

    [Theory]
    [InlineData(false, "refTarget", 1)]
    [InlineData(true, "refSource", 1)]
    [InlineData(false, "refTarget", 2)]
    [InlineData(true, "refSource", 2)]
    public void GivenSmartCompartmentChainOrHas_WhenSqlGenerated_ThenEveryChainLinkCandidateIsMembershipChecked(
        bool reversed,
        string candidateAlias,
        int chainDepth)
    {
        // Arrange - a patient-compartment token issuing a chained search (subject:Patient.x=...) or
        // _has (_has:Observation:subject:x=...). Each link pulls in a new resource (refTarget for a forward
        // chain, refSource for _has) that must be inside the caller's compartment. Depth 2 is a connected
        // chain: DiagnosticReport.result -> Observation.subject -> Patient.
        var referenceUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var resultUrl = new Uri("http://hl7.org/fhir/SearchParameter/DiagnosticReport-result");
        var membershipParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject-membership");
        var reference = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            referenceUrl,
            null,
            "Observation.subject",
            ["Patient"]);
        var result = new SearchParameterInfo(
            "result",
            "result",
            SearchParamType.Reference,
            resultUrl,
            null,
            "DiagnosticReport.result",
            ["Observation"]);
        var subjectLink = new SqlChainLinkExpression(["Observation"], reference, ["Patient"], reversed);
        var resultLink = new SqlChainLinkExpression(["DiagnosticReport"], result, ["Observation"], reversed);

        // Forward: DiagnosticReport?result:Observation.subject:Patient.x  (result hop, then subject hop).
        // Reverse: Patient?_has:Observation:subject:_has:DiagnosticReport:result:x  (subject hop, then result hop).
        SqlChainLinkExpression[] links = chainDepth == 1
            ? [subjectLink]
            : reversed ? [subjectLink, resultLink] : [resultLink, subjectLink];
        var membership = new SmartCompartmentMembershipContext(
            "Patient",
            "patient-a",
            ["Practitioner"],
            [new SmartCompartmentMembershipRule("Observation", [membershipParameterUrl])]);
        var tables = new List<SearchParamTableExpression>
        {
            new(null, null, SearchParamTableExpressionKind.All),
        };
        for (int level = 1; level <= links.Length; level++)
        {
            tables.Add(new SearchParamTableExpression(
                ChainLinkQueryGenerator.Instance,
                links[level - 1],
                SearchParamTableExpressionKind.Chain,
                chainLevel: level));
        }

        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(referenceUrl).Returns((short)40);
        _fhirModel.GetSearchParamId(resultUrl).Returns((short)42);
        _fhirModel.GetSearchParamId(membershipParameterUrl).Returns((short)41);

        // Act
        _queryGenerator.VisitSqlRoot(
            new SqlRootExpression(tables, [], membership),
            new SearchOptions { Sort = [], CountOnly = true, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert
        string generatedSql = _strBuilder.ToString();
        string membershipCheck = $"smartCompartmentMembership.ResourceSurrogateId = {candidateAlias}.ResourceSurrogateId";
        int occurrences = (generatedSql.Length - generatedSql.Replace(membershipCheck, string.Empty, StringComparison.Ordinal).Length) / membershipCheck.Length;
        Assert.Equal(chainDepth, occurrences);
        Assert.Contains($"smartCompartmentMembership.ResourceTypeId = {candidateAlias}.ResourceTypeId", generatedSql);
        Assert.Contains("smartCompartmentMembership.BaseUri IS NULL", generatedSql);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivenChainWithoutSmartCompartmentMembership_WhenSqlGenerated_ThenNoCandidatePredicateIsEmitted(bool reversed)
    {
        // Arrange
        var reference = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"),
            null,
            "Observation.subject",
            ["Patient"]);
        ConfigureResourceTypeIds();
        _fhirModel.GetSearchParamId(reference.Url).Returns((short)40);

        // Act
        _queryGenerator.VisitSqlRoot(
            new SqlRootExpression(
                [
                    new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All),
                    new SearchParamTableExpression(
                        ChainLinkQueryGenerator.Instance,
                        new SqlChainLinkExpression(["Observation"], reference, ["Patient"], reversed),
                        SearchParamTableExpressionKind.Chain,
                        chainLevel: 1),
                ],
                []),
            new SearchOptions { Sort = [], CountOnly = true, ResourceVersionTypes = ResourceVersionType.Latest });

        // Assert
        string generatedSql = _strBuilder.ToString();
        Assert.DoesNotContain("smartCompartmentMembership", generatedSql);
        Assert.DoesNotContain("smartCompartmentRoot", generatedSql);
    }

    [Fact]
    public void GivenSmartCompartmentSearchWithChainButMembershipDropped_WhenSqlGenerated_ThenGenerationFailsClosed()
    {
        // Arrange
        var reference = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"),
            null,
            "Observation.subject",
            ["Patient"]);
        var searchOptions = new SqlSearchOptions(new SearchOptions
        {
            Sort = [],
            SearchParameters = [],
            UnsupportedSearchParams = [],
            CountOnly = true,
            ResourceVersionTypes = ResourceVersionType.Latest,
        })
        {
            IsSmartCompartmentSearch = true,
        };
        SqlRootExpression sqlExpression = new(
            [
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All),
                new SearchParamTableExpression(
                    ChainLinkQueryGenerator.Instance,
                    new SqlChainLinkExpression(["Observation"], reference, ["Patient"], reversed: true),
                    SearchParamTableExpressionKind.Chain,
                    chainLevel: 1),
            ],
            []);

        // Act & Assert
        Assert.Throws<InvalidOperationException>(() => _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions));
    }
}
