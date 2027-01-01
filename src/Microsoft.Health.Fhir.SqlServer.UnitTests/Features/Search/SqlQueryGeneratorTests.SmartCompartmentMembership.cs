// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions;
using Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators;
using Microsoft.Health.Fhir.ValueSets;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search;

/// <summary>
/// SMART compartment membership contexts created by <see cref="SmartCompartmentMembershipContextFactory"/>.
/// </summary>
public partial class SqlQueryGeneratorTests
{
    [Fact]
    public void GivenObservationCompartmentDefinition_WhenMembershipCreated_ThenFocusIsNotAMembershipParameter()
    {
        // Arrange
        var subject = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"),
            null,
            "Observation.subject",
            ["Patient"]);
        var focus = new SearchParameterInfo(
            "focus",
            "focus",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Observation-focus"),
            null,
            "Observation.focus",
            ["Patient"]);
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "Observation",
            ["subject"],
            new Dictionary<string, SearchParameterInfo>
            {
                ["subject"] = subject,
                ["focus"] = focus,
            });

        // Act
        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            Expression.SmartCompartmentSearch("Patient", "patient-a", "Observation"),
            rewriter,
            CreateSmartRewriter());

        // Assert
        SmartCompartmentMembershipRule rule = Assert.Single(membership.MembershipRules);
        Assert.Equal("Observation", rule.ResourceType);
        Assert.Equal(subject.Url, Assert.Single(rule.SearchParameterUrls));
        Assert.DoesNotContain(focus.Url, rule.SearchParameterUrls);
    }

    [Fact]
    public void GivenACompartmentParameterWithASiblingReferenceParameter_WhenMembershipCreated_ThenOnlyTheFormalParameterIsUsed()
    {
        // Arrange - Condition-subject is a supported reference parameter targeting Patient, but the Patient
        // CompartmentDefinition nominates only `patient` for Condition. Membership must follow the formal
        // definition and must not absorb sibling parameters, which would widen the compartment.
        var clinicalPatient = new SearchParameterInfo(
            "patient",
            "patient",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/clinical-patient"),
            null,
            "Condition.subject.where(resolve() is Patient)",
            ["Patient"]);
        var subject = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Condition-subject"),
            null,
            "Condition.subject",
            ["Patient"]);
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "Condition",
            ["patient"],
            new Dictionary<string, SearchParameterInfo>
            {
                ["patient"] = clinicalPatient,
                ["subject"] = subject,
            });

        // Act
        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            Expression.SmartCompartmentSearch("Patient", "patient-a", "Condition"),
            rewriter,
            CreateSmartRewriter());

        // Assert
        SmartCompartmentMembershipRule rule = Assert.Single(membership.MembershipRules);
        Assert.Equal(clinicalPatient.Url, Assert.Single(rule.SearchParameterUrls));
        Assert.DoesNotContain(subject.Url, rule.SearchParameterUrls);
    }

    [Fact]
    public void GivenClinicalPatientParameter_WhenMembershipCreated_ThenFormalParameterIsUsed()
    {
        // Arrange
        var clinicalPatient = new SearchParameterInfo(
            "patient",
            "patient",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/clinical-patient"),
            null,
            "AllergyIntolerance.patient",
            ["Patient"]);
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "AllergyIntolerance",
            ["patient"],
            new Dictionary<string, SearchParameterInfo>
            {
                ["patient"] = clinicalPatient,
            });

        // Act
        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            Expression.SmartCompartmentSearch("Patient", "patient-a", "AllergyIntolerance"),
            rewriter,
            CreateSmartRewriter());

        // Assert
        SmartCompartmentMembershipRule rule = Assert.Single(membership.MembershipRules);
        Assert.Equal(clinicalPatient.Url, Assert.Single(rule.SearchParameterUrls));
    }

    [Fact]
    public void GivenPractitionerCompartmentEncounter_WhenMembershipCreated_ThenOnlyTheFormalParameterIsUsed()
    {
        // Arrange - Encounter-participant is a supported reference parameter targeting Practitioner, but the
        // Practitioner CompartmentDefinition nominates only `practitioner` for Encounter. Membership must
        // follow the formal definition; absorbing `participant` would also admit RelatedPerson-keyed rows.
        var practitioner = new SearchParameterInfo(
            "practitioner",
            "practitioner",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Encounter-practitioner"),
            null,
            "Encounter.participant.individual.where(resolve() is Practitioner)",
            ["Practitioner"]);
        var participant = new SearchParameterInfo(
            "participant",
            "participant",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Encounter-participant"),
            null,
            "Encounter.participant.individual",
            ["Practitioner", "RelatedPerson"]);
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "Encounter",
            ["practitioner"],
            new Dictionary<string, SearchParameterInfo>
            {
                ["practitioner"] = practitioner,
                ["participant"] = participant,
            },
            CompartmentType.Practitioner);

        // Act
        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            Expression.SmartCompartmentSearch("Practitioner", "practitioner-a", "Encounter"),
            rewriter,
            CreateSmartRewriter());

        // Assert
        SmartCompartmentMembershipRule rule = Assert.Single(membership.MembershipRules);
        Assert.Equal("Encounter", rule.ResourceType);
        Assert.Equal(practitioner.Url, Assert.Single(rule.SearchParameterUrls));
        Assert.DoesNotContain(participant.Url, rule.SearchParameterUrls);
    }

    [Fact]
    public void GivenEpisodeOfCareCareManager_WhenPractitionerMembershipCreated_ThenFormalParameterIsUsed()
    {
        // Arrange - EpisodeOfCare-care-manager is the sole Practitioner compartment parameter for
        // EpisodeOfCare. It is resolve()-based, which the indexer evaluates via
        // LightweightReferenceToElementResolver, so it is materialized like any other reference parameter.
        var careManager = new SearchParameterInfo(
            "care-manager",
            "care-manager",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/EpisodeOfCare-care-manager"),
            null,
            "EpisodeOfCare.careManager.where(resolve() is Practitioner)",
            ["Practitioner"]);
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "EpisodeOfCare",
            ["care-manager"],
            new Dictionary<string, SearchParameterInfo>
            {
                ["care-manager"] = careManager,
            },
            CompartmentType.Practitioner);

        // Act
        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            Expression.SmartCompartmentSearch("Practitioner", "practitioner-a", "EpisodeOfCare"),
            rewriter,
            CreateSmartRewriter());

        // Assert
        SmartCompartmentMembershipRule rule = Assert.Single(membership.MembershipRules);
        Assert.Equal(careManager.Url, Assert.Single(rule.SearchParameterUrls));
    }

    [Fact]
    public void GivenSmartCompartmentExpressionInsideAndTree_WhenMembershipCreatedAndSqlGenerated_ThenIncludeCandidatePredicateIsEmitted()
    {
        // Canary for the SMART include enforcement chain. SqlServerSearchService derives the membership
        // context by locating the SmartCompartmentSearchExpression inside the core expression tree and
        // attaching the result to the SqlRootExpression; the query generator emits the candidate
        // authorization predicate only when that context is present. If any link breaks — the compartment
        // expression gets wrapped in a node the factory cannot traverse, a rewriter drops the attached
        // context, or the generator stops honoring it — include CTEs silently revert to the pre-fix
        // cross-compartment leak. This test exercises the factory -> attach -> generate chain end to end
        // with the same tree shape SearchOptionsFactory produces (smart node as a child of the top-level And).
        var includeParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject");
        var membershipParameterUrl = new Uri("http://hl7.org/fhir/SearchParameter/DiagnosticReport-subject");
        var membershipParameter = new SearchParameterInfo(
            "subject",
            "subject",
            SearchParamType.Reference,
            membershipParameterUrl,
            null,
            "DiagnosticReport.subject",
            ["Patient"]);
        SqlCompartmentSearchRewriter rewriter = CreateCompartmentRewriter(
            "DiagnosticReport",
            ["subject"],
            new Dictionary<string, SearchParameterInfo>
            {
                ["subject"] = membershipParameter,
            });

        Expression coreExpression = Expression.And(
            new SearchParameterExpression(new SearchParameterInfo("_type", "_type"), new StringExpression(StringOperator.Equals, FieldName.String, null, "Observation", false)),
            Expression.SmartCompartmentSearch("Patient", "patient-a", "Observation"));

        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(coreExpression, rewriter, CreateSmartRewriter());

        Assert.NotNull(membership);
        Assert.Equal("Patient", membership.CompartmentResourceType);
        Assert.Equal("patient-a", membership.CompartmentResourceId);
        SmartCompartmentMembershipRule rule = Assert.Single(membership.MembershipRules);
        Assert.Equal("DiagnosticReport", rule.ResourceType);
        Assert.Equal(membershipParameterUrl, Assert.Single(rule.SearchParameterUrls));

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
            false,
            false);
        SqlRootExpression sqlExpression = new SqlRootExpression(
            [
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.All),
                new SearchParamTableExpression(IncludeQueryGenerator.Instance, includeExpression, SearchParamTableExpressionKind.Include),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeLimit),
                new SearchParamTableExpression(null, null, SearchParamTableExpressionKind.IncludeUnionAll),
            ],
            []).WithSmartCompartmentMembership(membership);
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

        _queryGenerator.VisitSqlRoot(sqlExpression, searchOptions);

        string generatedSql = _strBuilder.ToString();
        Assert.Contains("smartCompartmentMembership.ResourceTypeId = refTarget.ResourceTypeId", generatedSql);
        Assert.Contains("smartCompartmentMembership.ResourceSurrogateId = refTarget.ResourceSurrogateId", generatedSql);
        Assert.Contains("smartCompartmentMembership.BaseUri IS NULL", generatedSql);
        _fhirModel.Received(1).GetSearchParamId(membershipParameterUrl);
    }

    [Fact]
    public void GivenTheDeviceRestrictionCannotBeEnforced_WhenMembershipCreated_ThenDeviceAuthorizesNothing()
    {
        // Fail-closed canary for the SQL include/revinclude path. When Device.patient is unavailable the
        // "unassigned device" leg cannot be trusted, so GetConditionalCompartmentRules emits a Never rule.
        // Never must be dropped from ConditionalRules (keeping ConditionalRules clean alongside
        // SmartCompartmentPredicateSqlWriter's defense-in-depth guard, which ignores unknown visibilities
        // instead of falling through to EXISTS) while still being counted when subtracting conditionally visible types from the shared types.
        // Dropping the rule outright instead would put Device back in SharedResourceTypes — universally
        // visible, the opposite of fail closed.
        SqlCompartmentSearchRewriter compartmentRewriter = CreateCompartmentRewriter(
            "DiagnosticReport",
            ["subject"],
            new Dictionary<string, SearchParameterInfo>(StringComparer.Ordinal));

        Expression coreExpression = Expression.SmartCompartmentSearch("Patient", "patient-a", "DomainResource");

        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            coreExpression,
            compartmentRewriter,
            CreateDeviceRestrictedSmartRewriter(devicePatientParameterIsSearchable: false));

        Assert.NotNull(membership);
        Assert.Empty(membership.ConditionalRules);
        Assert.DoesNotContain("Device", membership.SharedResourceTypes, StringComparer.Ordinal);
    }

    [Fact]
    public void GivenTheDeviceRestrictionIsEnforceable_WhenMembershipCreated_ThenDeviceIsAuthorizedOnlyConditionally()
    {
        SqlCompartmentSearchRewriter compartmentRewriter = CreateCompartmentRewriter(
            "DiagnosticReport",
            ["subject"],
            new Dictionary<string, SearchParameterInfo>(StringComparer.Ordinal));

        Expression coreExpression = Expression.SmartCompartmentSearch("Patient", "patient-a", "DomainResource");

        SmartCompartmentMembershipContext membership = SmartCompartmentMembershipContextFactory.Create(
            coreExpression,
            compartmentRewriter,
            CreateDeviceRestrictedSmartRewriter(devicePatientParameterIsSearchable: true));

        Assert.NotNull(membership);
        Assert.DoesNotContain("Device", membership.SharedResourceTypes, StringComparer.Ordinal);
        Assert.All(membership.ConditionalRules, rule => Assert.Equal("Device", rule.ResourceType));
        Assert.Contains(membership.ConditionalRules, rule => rule.Visibility == SmartCompartmentConditionalVisibility.HasNoReference);
        Assert.Contains(membership.ConditionalRules, rule => rule.Visibility == SmartCompartmentConditionalVisibility.ReferencesCompartmentRoot);
    }

    // Production always supplies a SmartCompartmentSearchRewriter to the factory, so the parameter is
    // required. The SMART Device conditional-visibility rules are exercised end to end in
    // SmartCompartmentSearchRewriterTests; these membership tests assert only formal compartment
    // membership parameters, so the Device restriction is disabled here to keep the conditional-rule
    // set empty (preserving each test's original configuration and expectations).
    private static SmartCompartmentSearchRewriter CreateSmartRewriter()
    {
        ISearchParameterDefinitionManager searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
        ICompartmentDefinitionManager compartmentDefinitionManager = Substitute.For<ICompartmentDefinitionManager>();

        var compartmentRewriter = new SqlCompartmentSearchRewriter(
            new Lazy<ICompartmentDefinitionManager>(() => compartmentDefinitionManager),
            new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager));

        return new SmartCompartmentSearchRewriter(
            compartmentRewriter,
            new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager),
            Options.Create(new CoreFeatureConfiguration { EnableSmartCompartmentDeviceRestriction = false }));
    }

    private static SmartCompartmentSearchRewriter CreateDeviceRestrictedSmartRewriter(bool devicePatientParameterIsSearchable)
    {
        var devicePatientParameter = new SearchParameterInfo(
            "patient",
            "patient",
            SearchParamType.Reference,
            new Uri("http://hl7.org/fhir/SearchParameter/Device-patient"),
            null,
            "Device.patient",
            ["Patient"])
        {
            IsSearchable = devicePatientParameterIsSearchable,
        };

        ISearchParameterDefinitionManager searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
        searchParameterDefinitionManager.TryGetSearchParameter("Device", "patient", out Arg.Any<SearchParameterInfo>())
            .Returns(call =>
            {
                call[2] = devicePatientParameter;
                return true;
            });

        ICompartmentDefinitionManager compartmentDefinitionManager = Substitute.For<ICompartmentDefinitionManager>();

        var compartmentRewriter = new SqlCompartmentSearchRewriter(
            new Lazy<ICompartmentDefinitionManager>(() => compartmentDefinitionManager),
            new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager));

        return new SmartCompartmentSearchRewriter(
            compartmentRewriter,
            new Lazy<ISearchParameterDefinitionManager>(() => searchParameterDefinitionManager),
            Options.Create(new CoreFeatureConfiguration { EnableSmartCompartmentDeviceRestriction = true }));
    }
}
