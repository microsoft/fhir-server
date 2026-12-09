// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using Hl7.Fhir.Rest;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Access;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions.Parsers;
using Microsoft.Health.Fhir.Core.Features.Security;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Features.Context;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using Expression = Microsoft.Health.Fhir.Core.Features.Search.Expressions.Expression;
using SortOrder = Microsoft.Health.Fhir.Core.Features.Search.SortOrder;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Search
{
    /// <summary>
    /// Verifies that SMART clinical scope constraints fail closed when the search parameter they depend on is
    /// unavailable. Dropping such a constraint silently widens the caller's effective scope, so the request must
    /// be denied rather than answered with a superset of the permitted data.
    /// </summary>
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class SearchOptionsFactorySmartScopeTests
    {
        private const string UnavailableParameterCode = "patient";
        private const string AvailableParameterCode = "code";
        private const string ConcreteOnlyParameterCode = "status";
        private const string ObservationOnlyParameterCode = "value-quantity";
        private const string ReferenceParameterCode = "subject";
        private const string LocalReferenceA = "(Param subject (And (MissingField ReferenceBaseUri) (StringEquals ReferenceResourceType 'Patient') (StringEquals ReferenceResourceId 'A')))";
        private const string AnyBaseReferenceA = "(Param subject (And (StringEquals ReferenceResourceType 'Patient') (StringEquals ReferenceResourceId 'A')))";
        private const string TagParameterCode = "_tag";
        private const string SemanticParameterCode = "semantic-text";
        private const string DateParameterCode = "onset-date";
        private const string TokenParameterCode = "token-code";

        [Fact]
        public void GivenResourceSpecificScopeWithUnavailableParameter_WhenCreated_ThenRequestIsDenied()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((UnavailableParameterCode, "patient-B"))));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false));

            Assert.Contains(UnavailableParameterCode, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenResourceSpecificScopeWithUnavailableParameterAndStrictHandling_WhenCreated_ThenRequestIsDenied()
        {
            // The denial is an authorization decision, so it must not depend on the caller's Prefer header.
            SearchOptionsFactory factory = CreateFactory(
                strictHandling: true,
                scopeRestrictions: new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((UnavailableParameterCode, "patient-B"))));

            Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false));
        }

        [Fact]
        public void GivenWildcardScopeWithUnavailableParameter_WhenCreated_ThenRequestIsDenied()
        {
            // A wildcard scope constraint is merged into the caller's query, where an unavailable parameter is
            // normally demoted to a warning. That leniency may not apply to an authorization predicate.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((UnavailableParameterCode, "patient-B"))));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false));

            Assert.Contains(UnavailableParameterCode, exception.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void GivenAnUnenforceableScopeAndAnUnrestrictedScopeForTheSameType_WhenCreated_ThenTheUnrestrictedScopeStillAuthorizes(bool unenforceableScopeFirst)
        {
            // Scopes are alternatives. The unrestricted scope already grants every Observation, so withdrawing the
            // unenforceable one loses nothing and the request must not be denied — regardless of scope order.
            var unenforceable = new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((UnavailableParameterCode, "patient-B")));
            var unrestricted = new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient");

            SearchOptionsFactory factory = unenforceableScopeFirst
                ? CreateFactory(unenforceable, unrestricted)
                : CreateFactory(unrestricted, unenforceable);

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.DoesNotContain($"{UnavailableParameterCode}=", expression, StringComparison.Ordinal);
            Assert.Contains(KnownResourceTypes.Observation, expression, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenAnUnenforceableScopeAndAnEnforceableScopeForTheSameType_WhenCreated_ThenOnlyTheEnforceableScopeIsApplied()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((UnavailableParameterCode, "patient-B"))),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((AvailableParameterCode, "loinc-1"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.Contains($"{AvailableParameterCode}=loinc-1", expression, StringComparison.Ordinal);
            Assert.DoesNotContain($"{UnavailableParameterCode}=", expression, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(AvailableParameterCode + ":not", "loinc-2")]
        [InlineData(AvailableParameterCode + ":missing", "true")]
        public void GivenANegatedScopeAndAnotherScopeForTheSameType_WhenCreated_ThenOnlyTheOtherScopeIsApplied(string negatedCode, string negatedValue)
        {
            // SQL does not apply a negation inside a scope union leg, so the negated scope is withdrawn.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((negatedCode, negatedValue))),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((AvailableParameterCode, "loinc-1"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.Contains($"{AvailableParameterCode}=loinc-1", expression, StringComparison.Ordinal);
            Assert.DoesNotContain(negatedCode, expression, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(AvailableParameterCode + ":not", "loinc-2")]
        [InlineData(AvailableParameterCode + ":missing", "true")]
        public void GivenOnlyANegatedScope_WhenCreated_ThenRequestIsDenied(string negatedCode, string negatedValue)
        {
            // Even as the only union leg, SQL would drop the negation and return the resources it should exclude.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((negatedCode, negatedValue))));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false));

            Assert.Contains(negatedCode, exception.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(TagParameterCode + ":not", "secret")]
        [InlineData(TagParameterCode + ":missing", "true")]
        public void GivenANegatedWildcardScopeAndScopesForEachIncludedType_WhenCreatedWithInclude_ThenTheOtherScopesStillAuthorize(string negatedCode, string negatedValue)
        {
            // The withdrawn wildcard scope covered Observation and Patient, and each still has its own scope.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((negatedCode, negatedValue))),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "system"),
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "system"));

            SearchOptions options = factory.Create(
                KnownResourceTypes.Observation,
                new[] { Tuple.Create("_include", "Observation:subject:Patient") },
                onlyIds: false,
                isIncludesOperation: false);

            Assert.DoesNotContain(negatedCode, options.Expression.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void GivenANegatedWildcardScopeAndAScopeForOnlyOneIncludedType_WhenCreatedWithInclude_ThenRequestIsDenied()
        {
            // Patient was authorized only by the withdrawn wildcard scope.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((TagParameterCode + ":not", "secret"))),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "system"));

            Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(
                    KnownResourceTypes.Observation,
                    new[] { Tuple.Create("_include", "Observation:subject:Patient") },
                    onlyIds: false,
                    isIncludesOperation: false));
        }

        [Theory]
        [InlineData(AvailableParameterCode + ":not", "loinc-2")]
        [InlineData(AvailableParameterCode + ":missing", "true")]
        public void GivenASystemLevelSearchAndATypeWhoseOnlyScopeIsNegated_WhenCreated_ThenRequestIsDenied(string negatedCode, string negatedValue)
        {
            // Every type's scope is unioned, so the negated scope is withdrawn and Observation has nothing left.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((negatedCode, negatedValue))),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams((AvailableParameterCode, "loinc-1"))));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(resourceType: null, queryParameters: null, onlyIds: false, isIncludesOperation: false));

            Assert.Contains(negatedCode, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenSeveralNegatedScopesForTheSameType_WhenCreated_ThenRequestIsDenied()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((AvailableParameterCode + ":not", "loinc-2"))),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((AvailableParameterCode + ":missing", "true"))));

            Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false));
        }

        [Fact]
        public void GivenAnUnenforceableScopeOnlyForAnUnrequestedType_WhenCreated_ThenTheRequestIsNotDenied()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams((UnavailableParameterCode, "patient-B"))),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient"));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            Assert.NotNull(options.Expression);
        }

        [Fact]
        public void GivenASystemLevelSearchAndATypeWhoseOnlyScopeIsUnenforceable_WhenCreated_ThenRequestIsDenied()
        {
            // A system-level search requests every scoped type, so Observation is requested and has nothing left
            // that authorizes it. Returning the Condition results alone would be a silently partial answer.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((UnavailableParameterCode, "patient-B"))),
                new ScopeRestriction("Condition", DataActions.Read, "patient"));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(resourceType: null, queryParameters: null, onlyIds: false, isIncludesOperation: false));

            Assert.Contains(UnavailableParameterCode, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenResourceSpecificScopeWithAvailableParameter_WhenCreated_ThenScopePredicateIsApplied()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((AvailableParameterCode, "loinc-1"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            Assert.Contains($"{AvailableParameterCode}=loinc-1", options.Expression.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void GivenWildcardScopeWithAvailableParameter_WhenCreated_ThenScopePredicateIsApplied()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((AvailableParameterCode, "loinc-1"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            Assert.Contains($"{AvailableParameterCode}=loinc-1", options.Expression.ToString(), StringComparison.Ordinal);
            Assert.Empty(options.UnsupportedSearchParams);
        }

        [Theory]
        [InlineData("_include", "DiagnosticReport:result", false)]
        [InlineData("_revinclude", "Observation:subject", true)]
        public void GivenWildcardScopeWithAvailableParameterAndInclude_WhenCreated_ThenSmartScopeUnionIsApplied(
            string includeParameterName,
            string includeValue,
            bool reversed)
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams(("_tag", "allowed"))));

            SearchOptions options = factory.Create(
                reversed ? KnownResourceTypes.Patient : KnownResourceTypes.DiagnosticReport,
                new[] { Tuple.Create(includeParameterName, includeValue) },
                onlyIds: false,
                isIncludesOperation: false);

            var multiary = Assert.IsType<MultiaryExpression>(options.Expression);
            UnionExpression smartUnion = Assert.Single(multiary.Expressions.OfType<UnionExpression>());
            Assert.True(smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters);
            Assert.Contains("_tag=allowed", smartUnion.ToString(), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void GivenSeveralFilteredWildcardScopes_WhenCreated_ThenTheirConstraintsAreUnioned(bool alphaFirst)
        {
            // Scopes are alternatives: a resource matching either wildcard scope is granted, regardless of scope order.
            var alpha = new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((TagParameterCode, "alpha")));
            var beta = new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((TagParameterCode, "beta")));
            SearchOptionsFactory factory = alphaFirst ? CreateFactory(alpha, beta) : CreateFactory(beta, alpha);

            SearchOptions options = factory.Create(
                KnownResourceTypes.Observation,
                new[] { Tuple.Create(SearchParameterNames.Id, "o1") },
                onlyIds: false,
                isIncludesOperation: false);

            var multiary = Assert.IsType<MultiaryExpression>(options.Expression);
            UnionExpression smartUnion = Assert.Single(multiary.Expressions.OfType<UnionExpression>());
            Assert.True(smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters);
            Assert.Equal(2, smartUnion.Expressions.Count);
            Assert.Contains(smartUnion.Expressions, leg => leg.ToString().Contains($"{TagParameterCode}=alpha", StringComparison.Ordinal));
            Assert.Contains(smartUnion.Expressions, leg => leg.ToString().Contains($"{TagParameterCode}=beta", StringComparison.Ordinal));
            Assert.DoesNotContain(multiary.Expressions.Except(new Expression[] { smartUnion }), e => e.ToString().Contains(TagParameterCode, StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void GivenAFilteredAndAnUnfilteredWildcardScope_WhenCreated_ThenNoScopeConstraintIsApplied(bool filteredFirst)
        {
            // The unfiltered wildcard scope already grants every resource, regardless of scope order.
            var filtered = new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((TagParameterCode, "alpha")));
            var unfiltered = new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system");
            SearchOptionsFactory factory = filteredFirst ? CreateFactory(filtered, unfiltered) : CreateFactory(unfiltered, filtered);

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            Assert.DoesNotContain(TagParameterCode, options.Expression.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void GivenIdenticalFilteredWildcardScopes_WhenCreated_ThenTheConstraintIsMergedOnce()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((TagParameterCode, "alpha"))),
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "user", CreateSearchParams((TagParameterCode, "alpha"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            Assert.Empty(options.Expression is MultiaryExpression multiary ? multiary.Expressions.OfType<UnionExpression>() : Enumerable.Empty<UnionExpression>());
            Assert.Contains($"{TagParameterCode}=alpha", options.Expression.ToString(), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void GivenSeveralFilteredWildcardScopesWhereOneIsUnavailable_WhenCreated_ThenOnlyTheUsableScopeApplies(bool unavailableFirst)
        {
            // Scopes are alternatives, so a scope that cannot be enforced is withdrawn rather than denying the request.
            var unavailable = new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((UnavailableParameterCode, "patient-B")));
            var available = new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((TagParameterCode, "alpha")));
            SearchOptionsFactory factory = unavailableFirst ? CreateFactory(unavailable, available) : CreateFactory(available, unavailable);

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.Contains($"{TagParameterCode}=alpha", expression, StringComparison.Ordinal);
            Assert.DoesNotContain(UnavailableParameterCode, expression, StringComparison.Ordinal);
            Assert.Empty(options.Expression is MultiaryExpression multiary ? multiary.Expressions.OfType<UnionExpression>() : Enumerable.Empty<UnionExpression>());
        }

        [Theory]
        [InlineData(TagParameterCode + ":not", "beta")]
        [InlineData(TagParameterCode + ":missing", "true")]
        public void GivenSeveralFilteredWildcardScopesWhereOneIsNegated_WhenCreated_ThenOnlyTheUsableScopeApplies(string negatedCode, string negatedValue)
        {
            // SQL does not apply a negation inside a scope union leg, so that scope is withdrawn.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((TagParameterCode, "alpha"))),
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((negatedCode, negatedValue))));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.Contains($"{TagParameterCode}=alpha", expression, StringComparison.Ordinal);
            Assert.DoesNotContain(negatedCode, expression, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenSeveralFilteredWildcardScopesWhereOneOfThreeIsUnavailable_WhenCreated_ThenTheRemainingScopesAreUnioned()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((TagParameterCode, "alpha"))),
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((TagParameterCode, "beta"))),
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((UnavailableParameterCode, "patient-B"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            UnionExpression smartUnion = Assert.Single(Assert.IsType<MultiaryExpression>(options.Expression).Expressions.OfType<UnionExpression>());
            Assert.Equal(2, smartUnion.Expressions.Count);
            Assert.DoesNotContain(UnavailableParameterCode, options.Expression.ToString(), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void GivenAnUnavailableFilteredWildcardScopeAndAnUnrestrictedTypedScope_WhenCreated_ThenTheTypedScopeAuthorizes(int duplicateCount)
        {
            // The same unusable wildcard scope, granted once or twice, must not shadow the typed grant.
            var scopes = Enumerable.Range(0, duplicateCount)
                .Select(_ => new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((UnavailableParameterCode, "patient-B"))))
                .Append(new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "system"))
                .ToArray();
            SearchOptionsFactory factory = CreateFactory(scopes);

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            Assert.DoesNotContain(UnavailableParameterCode, options.Expression.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void GivenOnlyUnusableFilteredWildcardScopesAndATypedScope_WhenCreated_ThenTheTypedScopeAuthorizes()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((UnavailableParameterCode, "patient-B"))),
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((TagParameterCode + ":not", "beta"))),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "system"));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.DoesNotContain(UnavailableParameterCode, expression, StringComparison.Ordinal);
            Assert.DoesNotContain(TagParameterCode, expression, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenOnlyUnusableFilteredWildcardScopes_WhenCreated_ThenRequestIsDenied()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((UnavailableParameterCode, "patient-B"))),
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((TagParameterCode + ":not", "beta"))));

            Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false));
        }

        [Fact]
        public void GivenSeveralFilteredWildcardScopesWithMissingFalse_WhenCreated_ThenTheirConstraintsAreUnioned()
        {
            // :missing=false only requires the parameter to be present, so it is a positive constraint.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((TagParameterCode, "alpha"))),
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system", CreateSearchParams((TagParameterCode + ":missing", "false"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            UnionExpression smartUnion = Assert.Single(Assert.IsType<MultiaryExpression>(options.Expression).Expressions.OfType<UnionExpression>());
            Assert.Equal(2, smartUnion.Expressions.Count);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void GivenAFilteredWildcardScopeAndASemanticWildcardScope_WhenCreated_ThenOnlyTheFilteredConstraintApplies(bool semanticFirst)
        {
            var semantic = new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "user", CreateSearchParams((SemanticParameterCode, "fracture")));
            var filtered = new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "user", CreateSearchParams((TagParameterCode, "alpha")));
            SearchOptionsFactory factory = semanticFirst ? CreateFactory(semantic, filtered) : CreateFactory(filtered, semantic);

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.DoesNotContain(SemanticParameterCode, expression, StringComparison.Ordinal);
            Assert.Contains($"{TagParameterCode}=alpha", expression, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenWildcardScopeWithUnavailableParameterAndRevInclude_WhenCreated_ThenRequestIsDenied()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((UnavailableParameterCode, "patient-B"))));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(
                    KnownResourceTypes.Patient,
                    new[] { Tuple.Create("_revinclude", "Observation:subject") },
                    onlyIds: false,
                    isIncludesOperation: false));

            Assert.Contains(UnavailableParameterCode, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenWildcardScopeWithParameterUnsupportedOnDomainResourceButSupportedOnConcreteTypes_WhenCreatedWithInclude_ThenConcreteTypeFallbackSucceeds()
        {
            // Clinical search parameters (such as "status") are defined on concrete resource types rather than
            // DomainResource. Parsing against DomainResource fails first, and the concrete-type fallback builds a
            // typed union leg for each required resource type (DiagnosticReport and Observation).
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((ConcreteOnlyParameterCode, "final"))));

            SearchOptions options = factory.Create(
                KnownResourceTypes.DiagnosticReport,
                new[] { Tuple.Create("_include", "DiagnosticReport:result") },
                onlyIds: false,
                isIncludesOperation: false);

            var multiary = Assert.IsType<MultiaryExpression>(options.Expression);
            UnionExpression smartUnion = Assert.Single(multiary.Expressions.OfType<UnionExpression>());
            Assert.True(smartUnion.IsSmartV2UnionExpressionForScopesSearchParameters);
            Assert.Equal(2, smartUnion.Expressions.Count);
            string unionText = smartUnion.ToString();
            Assert.Contains(KnownResourceTypes.DiagnosticReport, unionText, StringComparison.Ordinal);
            Assert.Contains(KnownResourceTypes.Observation, unionText, StringComparison.Ordinal);
            Assert.Contains($"{ConcreteOnlyParameterCode}=final", unionText, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenWildcardScopeWithParameterSupportedOnOnlyOneRequiredType_WhenOtherTypeHasNoFallbackScope_ThenRequestIsDenied()
        {
            // Observation?_include=Observation:subject requires both Observation and Patient. When the wildcard
            // scope parameter is only valid on Observation and no other scope grants Patient, the request must be denied.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((ObservationOnlyParameterCode, "5"))));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(
                    KnownResourceTypes.Observation,
                    new[] { Tuple.Create("_include", "Observation:subject") },
                    onlyIds: false,
                    isIncludesOperation: false));

            Assert.Contains(ObservationOnlyParameterCode, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenWildcardScopeWithParameterSupportedOnOnlyOneRequiredType_WhenOtherTypeHasExplicitScope_ThenRequestSucceeds()
        {
            // When the wildcard scope fallback covers Observation and a separate Patient scope covers Patient,
            // every required resource type is authorized.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((ObservationOnlyParameterCode, "5"))),
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"));

            SearchOptions options = factory.Create(
                KnownResourceTypes.Observation,
                new[] { Tuple.Create("_include", "Observation:subject") },
                onlyIds: false,
                isIncludesOperation: false);

            var multiary = Assert.IsType<MultiaryExpression>(options.Expression);
            UnionExpression smartUnion = Assert.Single(multiary.Expressions.OfType<UnionExpression>());
            Assert.Equal(2, smartUnion.Expressions.Count);
            string unionText = smartUnion.ToString();
            Assert.Contains($"{ObservationOnlyParameterCode}=5", unionText, StringComparison.Ordinal);
            Assert.Contains(KnownResourceTypes.Patient, unionText, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenMultiParameterScopeWhereLaterParameterFails_WhenCreated_ThenPartiallyParsedScopeDoesNotSurvive()
        {
            // If an earlier parameter in a scope succeeds ("code=loinc-1") and a later parameter in the same scope
            // fails ("patient=patient-B"), the entire scope must be withdrawn rather than surviving with only the
            // first parameter applied.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(
                    KnownResourceTypes.All,
                    DataActions.Read,
                    "patient",
                    CreateSearchParams((AvailableParameterCode, "loinc-1"), (UnavailableParameterCode, "patient-B"))),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient"),
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"));

            SearchOptions options = factory.Create(
                KnownResourceTypes.Patient,
                new[] { Tuple.Create("_revinclude", "Observation:subject") },
                onlyIds: false,
                isIncludesOperation: false);

            Assert.DoesNotContain($"{AvailableParameterCode}=loinc-1", options.Expression.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void GivenCallerSuppliedUnavailableParameter_WhenCreated_ThenOrdinaryLenientHandlingIsPreserved()
        {
            // Only the scope's own predicates fail closed. An unsupported parameter the caller typed keeps the
            // existing lenient behavior of being reported back rather than failing the request.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((AvailableParameterCode, "loinc-1"))));

            SearchOptions options = factory.Create(
                KnownResourceTypes.Observation,
                new[] { Tuple.Create(UnavailableParameterCode, "patient-B") },
                onlyIds: false,
                isIncludesOperation: false);

            Assert.Contains(options.UnsupportedSearchParams, p => p.Item1 == UnavailableParameterCode);
        }

        [Fact]
        public void GivenCallerSuppliedParameterSharingTheScopeParameterName_WhenCreated_ThenOnlyTheScopeConstraintFailsClosed()
        {
            // The dropped-constraint check matches the exact name/value pair the scope injected, so a different
            // value of the same parameter typed by the caller is not mistaken for the scope's predicate.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((AvailableParameterCode, "loinc-1"))));

            SearchOptions options = factory.Create(
                KnownResourceTypes.Observation,
                new[] { Tuple.Create(UnavailableParameterCode, "some-other-value") },
                onlyIds: false,
                isIncludesOperation: false);

            Assert.Contains(options.UnsupportedSearchParams, p => p.Item2 == "some-other-value");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenResourceSpecificScopeWithSemanticParameter_WhenCreated_ThenRequestIsDenied(bool strictHandling)
        {
            // A semantic predicate is a request-level relevance query that is evaluated once over the primary matches.
            // It cannot be re-evaluated for resources reached through _include/_revinclude, so a scope constrained by
            // one cannot be enforced and must fail closed regardless of the caller's Prefer header.
            SearchOptionsFactory factory = CreateFactory(
                strictHandling,
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "user", CreateSearchParams((SemanticParameterCode, "fracture"), (ConcreteOnlyParameterCode, "final"))));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false));

            Assert.Contains(SemanticParameterCode, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenSemanticScopeForAnIncludedTypeAndRevInclude_WhenCreated_ThenRequestIsDenied()
        {
            // Patient is authorized outright, but Observation, reached through _revinclude, is only authorized by a
            // scope whose semantic constraint cannot be applied to included resources.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "user"),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "user", CreateSearchParams((SemanticParameterCode, "fracture"), (ConcreteOnlyParameterCode, "final"))));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(
                    KnownResourceTypes.Patient,
                    new[] { Tuple.Create("_revinclude", "Observation:subject") },
                    onlyIds: false,
                    isIncludesOperation: false));

            Assert.Contains(SemanticParameterCode, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenWildcardScopeWithSemanticParameterAndRevInclude_WhenCreated_ThenRequestIsDenied()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "user", CreateSearchParams((SemanticParameterCode, "fracture"))));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(
                    KnownResourceTypes.Patient,
                    new[] { Tuple.Create("_revinclude", "Observation:subject") },
                    onlyIds: false,
                    isIncludesOperation: false));

            Assert.Contains(SemanticParameterCode, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenWildcardScopeWithSemanticParameter_WhenCreated_ThenRequestIsDenied()
        {
            // Without _include/_revinclude a wildcard scope constraint is merged into the caller's query. It must not
            // become a semantic query, which ranks and thresholds rather than authorizing.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "user", CreateSearchParams((SemanticParameterCode, "fracture"))));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false));

            Assert.Contains(SemanticParameterCode, exception.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void GivenASemanticScopeAndAnUnrestrictedScopeForTheSameType_WhenCreated_ThenTheUnrestrictedScopeStillAuthorizes(bool semanticScopeFirst)
        {
            // Scopes are alternatives. The unrestricted scope already grants every Observation, so withdrawing the
            // semantic one loses nothing and the request must not be denied, regardless of scope order.
            var semantic = new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "user", CreateSearchParams((SemanticParameterCode, "fracture")));
            var unrestricted = new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "user");

            SearchOptionsFactory factory = semanticScopeFirst
                ? CreateFactory(semantic, unrestricted)
                : CreateFactory(unrestricted, semantic);

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.DoesNotContain(SemanticParameterCode, expression, StringComparison.Ordinal);
            Assert.Contains(KnownResourceTypes.Observation, expression, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void GivenAWildcardSemanticScopeAndAnUnrestrictedTypedScope_WhenCreated_ThenTheTypedScopeStillAuthorizes(bool wildcardScopeFirst)
        {
            // A semantic scope constraint authorizes nothing on its own, but scopes are alternatives. The typed scope
            // already grants every Observation, so withdrawing the wildcard one loses nothing and the request must not
            // be denied, regardless of scope order.
            var wildcard = new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "user", CreateSearchParams((SemanticParameterCode, "fracture")));
            var typed = new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "user");

            SearchOptionsFactory factory = wildcardScopeFirst
                ? CreateFactory(wildcard, typed)
                : CreateFactory(typed, wildcard);

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.DoesNotContain(SemanticParameterCode, expression, StringComparison.Ordinal);
            Assert.Contains(KnownResourceTypes.Observation, expression, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenAWildcardSemanticScopeAndATypedScopeWithAnOrdinaryConstraint_WhenCreated_ThenOnlyTheTypedConstraintApplies()
        {
            // The typed scope's own constraint still limits what the caller sees; the unenforceable wildcard constraint
            // is withdrawn rather than widening or replacing it.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "user", CreateSearchParams((SemanticParameterCode, "fracture"))),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "user", CreateSearchParams((ConcreteOnlyParameterCode, "final"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.DoesNotContain(SemanticParameterCode, expression, StringComparison.Ordinal);
            Assert.Contains($"{ConcreteOnlyParameterCode}=final", expression, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenAWildcardSemanticScopeAndATypedScopeForAnotherType_WhenCreated_ThenTheRequestIsDenied()
        {
            // The typed scope does not cover the requested type and the wildcard scope's semantic constraint cannot be
            // enforced, so nothing authorizes the request.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "user", CreateSearchParams((SemanticParameterCode, "fracture"))),
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "user"));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false));

            Assert.Contains(SemanticParameterCode, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenAWildcardSemanticScopeAndATypedScope_WhenCreatedAtSystemLevel_ThenTheRequestIsDenied()
        {
            // A system-level search reaches every type, so the wildcard scope's semantic constraint would have to be
            // enforced for all of them.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "user", CreateSearchParams((SemanticParameterCode, "fracture"))),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "user"));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(resourceType: null, queryParameters: null, onlyIds: false, isIncludesOperation: false));

            Assert.Contains(SemanticParameterCode, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenASemanticScopeOnlyForAnUnrequestedType_WhenCreated_ThenTheRequestIsNotDenied()
        {
            // A semantic scope constraint only matters for the types a request reaches. One granted for a type that
            // is not requested must not deny a request that the other scopes fully authorize.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction("Condition", DataActions.Read, "user", CreateSearchParams((SemanticParameterCode, "fracture"))),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "user"));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.DoesNotContain(SemanticParameterCode, expression, StringComparison.Ordinal);
            Assert.Contains(KnownResourceTypes.Observation, expression, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(KnownResourceTypes.Observation)]
        [InlineData(KnownResourceTypes.All)]
        public void GivenARequestLevelSemanticParameterAndAnOrdinaryScopeConstraint_WhenCreated_ThenBothArePartOfTheQuery(string scopeResource)
        {
            // Only a semantic predicate used as a scope constraint is unenforceable. One the caller supplies is an
            // ordinary request parameter and must keep working alongside the scope's own predicates.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(scopeResource, DataActions.Read, "user", CreateSearchParams((AvailableParameterCode, "loinc-1"))));

            SearchOptions options = factory.Create(
                KnownResourceTypes.Observation,
                new[] { Tuple.Create(SemanticParameterCode, "fracture") },
                onlyIds: false,
                isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.Contains($"{AvailableParameterCode}=loinc-1", expression, StringComparison.Ordinal);
            Assert.Contains(SemanticParameterCode, expression, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(KnownResourceTypes.Observation, KnownResourceTypes.Observation, null)]
        [InlineData(KnownResourceTypes.All, KnownResourceTypes.Observation, null)]
        [InlineData(KnownResourceTypes.All, KnownResourceTypes.Patient, "Observation:subject")]
        public void GivenScopeWithRelativeReference_WhenCreated_ThenScopeMatchesOnlyLocalReferences(
            string scopeResourceType,
            string searchResourceType,
            string revInclude)
        {
            // Covers the three ways a scope constraint reaches the query: a resource-specific scope, a wildcard scope
            // merged into the caller's query, and a wildcard scope built as a union leg because of _revinclude.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(scopeResourceType, DataActions.Read, "system", CreateSearchParams((ReferenceParameterCode, "Patient/A"))));

            SearchOptions options = factory.Create(
                searchResourceType,
                revInclude == null ? null : new[] { Tuple.Create("_revinclude", revInclude) },
                onlyIds: false,
                isIncludesOperation: false);

            Assert.Contains(LocalReferenceA, options.Expression.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(AnyBaseReferenceA, options.Expression.ToString(), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(KnownResourceTypes.Observation, false)]
        [InlineData(KnownResourceTypes.All, false)]
        [InlineData(KnownResourceTypes.All, true)]
        public void GivenCallerSuppliedRelativeReference_WhenCreatedInASmartRequest_ThenItMatchesOnlyLocalReferences(string scopeResourceType, bool scopeHasReferenceConstraint)
        {
            // In a SMART request, Patient/B in the caller's query names the local Patient B, with or without a scope constraint.
            SearchOptionsFactory factory = CreateFactory(
                scopeHasReferenceConstraint
                    ? new ScopeRestriction(scopeResourceType, DataActions.Read, "system", CreateSearchParams((ReferenceParameterCode, "Patient/A")))
                    : new ScopeRestriction(scopeResourceType, DataActions.Read, "system"));

            SearchOptions options = factory.Create(
                KnownResourceTypes.Observation,
                new[] { Tuple.Create(ReferenceParameterCode, "Patient/B") },
                onlyIds: false,
                isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.Contains(
                "(Param subject (And (MissingField ReferenceBaseUri) (StringEquals ReferenceResourceType 'Patient') (StringEquals ReferenceResourceId 'B')))",
                expression,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "(Param subject (And (StringEquals ReferenceResourceType 'Patient') (StringEquals ReferenceResourceId 'B')))",
                expression,
                StringComparison.Ordinal);
        }

        [Fact]
        public void GivenCallerSuppliedRelativeReference_WhenCreatedInARequestWithoutSmartScopes_ThenItStillMatchesAnyBase()
        {
            SearchOptionsFactory factory = CreateFactory(strictHandling: false, isBackgroundTask: false, smartRequest: false);

            SearchOptions options = factory.Create(
                KnownResourceTypes.Observation,
                new[] { Tuple.Create(ReferenceParameterCode, "Patient/B") },
                onlyIds: false,
                isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.Contains(
                "(Param subject (And (StringEquals ReferenceResourceType 'Patient') (StringEquals ReferenceResourceId 'B')))",
                expression,
                StringComparison.Ordinal);
            Assert.DoesNotContain(nameof(FieldName.ReferenceBaseUri), expression, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(KnownQueryParameterNames.StartSurrogateId, false)]
        [InlineData(KnownQueryParameterNames.EndSurrogateId, false)]
        [InlineData(KnownQueryParameterNames.GlobalEndSurrogateId, false)]
        [InlineData("_STARTSURROGATEID", false)]
        [InlineData(KnownQueryParameterNames.StartSurrogateId, true)]
        public void GivenATagScopedRequestWithASurrogateIdRangeParameter_WhenCreated_ThenRequestIsRejected(string parameterName, bool strictHandling)
        {
            // Range hints route SQL searches to a raw surrogate id range read that skips the scope's _tag predicate.
            SearchOptionsFactory factory = CreateFactory(
                strictHandling,
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read | DataActions.Search, "user", CreateSearchParams((TagParameterCode, "http://example.org|allowed"))));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Observation, CreateRangeQuery(parameterName), onlyIds: false, isIncludesOperation: false));

            Assert.Contains(parameterName, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenASystemLevelRequestWithASurrogateIdRangeParameter_WhenCreated_ThenRequestIsRejected()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read | DataActions.Search, "user", CreateSearchParams((TagParameterCode, "http://example.org|allowed"))));

            Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(resourceType: null, CreateRangeQuery(KnownQueryParameterNames.StartSurrogateId), onlyIds: false, isIncludesOperation: false));
        }

        [Fact]
        public void GivenACompartmentRequestWithASurrogateIdRangeParameter_WhenCreated_ThenRequestIsRejected()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read | DataActions.Search, "user", CreateSearchParams((TagParameterCode, "http://example.org|allowed"))));

            Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Patient, "patient-A", KnownResourceTypes.Observation, CreateRangeQuery(KnownQueryParameterNames.StartSurrogateId)));
        }

        [Fact]
        public void GivenABackgroundTaskWithSurrogateIdRangeParameters_WhenCreated_ThenQueryHintsArePopulated()
        {
            // Export and bulk update jobs run as background tasks and depend on the range hints.
            SearchOptionsFactory factory = CreateFactory(
                strictHandling: false,
                isBackgroundTask: true,
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "system"));

            SearchOptions options = factory.Create(
                KnownResourceTypes.Observation,
                CreateRangeQuery(KnownQueryParameterNames.GlobalEndSurrogateId, KnownQueryParameterNames.EndSurrogateId, KnownQueryParameterNames.StartSurrogateId),
                onlyIds: false,
                isIncludesOperation: false);

            Assert.NotNull(options.QueryHints);
            Assert.Contains(options.QueryHints, h => h.Param == KnownQueryParameterNames.StartSurrogateId && h.Value == "1");
            Assert.Contains(options.QueryHints, h => h.Param == KnownQueryParameterNames.EndSurrogateId && h.Value == "100");
            Assert.Contains(options.QueryHints, h => h.Param == KnownQueryParameterNames.GlobalEndSurrogateId && h.Value == "200");
        }

        [Theory]
        [InlineData(KnownResourceTypes.Patient, "_has:Condition:subject:code", "Condition", "category", "encounter-diagnosis", "code=x", true)]
        [InlineData(KnownResourceTypes.Observation, "subject:Patient.name", KnownResourceTypes.Patient, "gender", "male", "name=x", false)]
        public void GivenAFilteredScopeForTheFarSideOfAChain_WhenCreated_ThenTheScopeFilterIsAppliedInsideTheChain(
            string baseType,
            string key,
            string farType,
            string filterParameter,
            string filterValue,
            string expectedChainCriteria,
            bool reversed)
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(baseType, DataActions.Read, "patient"),
                new ScopeRestriction(farType, DataActions.Read, "patient", CreateSearchParams((filterParameter, filterValue))));

            SearchOptions options = factory.Create(baseType, new List<Tuple<string, string>> { Tuple.Create(key, "x") }, onlyIds: false, isIncludesOperation: false);

            ChainedExpression chain = FindChain(options.Expression);
            Assert.NotNull(chain);
            Assert.Equal(reversed, chain.Reversed);
            var inner = Assert.IsType<MultiaryExpression>(chain.Expression);
            Assert.Equal(MultiaryOperator.And, inner.MultiaryOperation);
            Assert.Contains(inner.Expressions, e => e.ToString() == expectedChainCriteria);
            Assert.Contains(inner.Expressions, e => e.ToString() == $"{filterParameter}={filterValue}");
        }

        [Fact]
        public void GivenAnUnfilteredScopeAlsoGrantsTheFarSideType_WhenCreatedWithAChain_ThenTheChainIsUnchanged()
        {
            // Scopes are alternatives: the unfiltered Condition scope already permits every Condition.
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams(("category", "encounter-diagnosis"))),
                new ScopeRestriction("Condition", DataActions.Read, "patient"));

            SearchOptions options = factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false);

            Assert.Equal("code=x", FindChain(options.Expression).Expression.ToString());
        }

        [Fact]
        public void GivenANonSmartRequest_WhenCreatedWithAChain_ThenTheChainIsUnchanged()
        {
            SearchOptionsFactory factory = CreateFactory(
                strictHandling: false,
                isBackgroundTask: false,
                smartRequest: false,
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams(("category", "encounter-diagnosis"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false);

            Assert.Equal("code=x", FindChain(options.Expression).Expression.ToString());
        }

        [Fact]
        public void GivenSeveralFilteredScopesOnTheSameParameter_WhenCreatedWithAChain_ThenTheirValuesAreCombinedInsideTheChain()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams(("category", "encounter-diagnosis"))),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams(("category", "problem-list-item"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false);

            var inner = Assert.IsType<MultiaryExpression>(FindChain(options.Expression).Expression);
            Assert.Contains(inner.Expressions, e => e.ToString() == "code=x");
            Assert.Contains(inner.Expressions, e => e.ToString() == "category=encounter-diagnosis,problem-list-item");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenAFilteredWildcardScopeAndAnUnfilteredTypedScope_WhenCreatedWithAChain_ThenTheWildcardFilterIsStillApplied(bool wildcardFirst)
        {
            // ADR-2609: a wildcard scope filter is mandatory, so an unfiltered typed grant must not bypass it.
            var wildcard = new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((AvailableParameterCode, "loinc-1")));
            var typed = new ScopeRestriction("Condition", DataActions.Read, "patient");

            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                wildcardFirst ? wildcard : typed,
                wildcardFirst ? typed : wildcard);

            SearchOptions options = factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false);

            Assert.Contains($"{AvailableParameterCode}=loinc-1", FindChain(options.Expression).Expression.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void GivenAnUnavailableWildcardScopeFilterAndAnUnfilteredTypedScope_WhenCreatedWithAChain_ThenRequestIsDenied()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient"),
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((UnavailableParameterCode, "patient-B"))));

            InvalidSearchOperationException exception = Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false));
            Assert.Contains(UnavailableParameterCode, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenAFilteredWildcardScopeAndAFilteredTypedScope_WhenCreatedWithAChain_ThenOnlyTheWildcardFilterIsApplied()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams(("category", "encounter-diagnosis"))),
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((AvailableParameterCode, "loinc-1"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false);

            string chainCriteria = FindChain(options.Expression).Expression.ToString();
            Assert.Contains($"{AvailableParameterCode}=loinc-1", chainCriteria, StringComparison.Ordinal);
            Assert.DoesNotContain("category=", chainCriteria, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("category", "code")]
        [InlineData(DateParameterCode, DateParameterCode, "ge2020-01-01", "lt2010-01-01")]
        [InlineData("category", "category", "encounter-diagnosis\\", "problem-list-item")]
        public void GivenSeveralFilteredScopesThatCannotBeCombinedInAChain_WhenCreated_ThenRequestIsDenied(string firstCode, string secondCode, string firstValue = "encounter-diagnosis", string secondValue = "problem-list-item")
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams((firstCode, firstValue))),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams((secondCode, secondValue))));

            Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenIdenticalFilteredScopesThatCouldNotBeCombined_WhenCreatedWithAChain_ThenTheFilterIsAppliedOnce(bool comparator)
        {
            (string Name, string Value)[] filter = comparator
                ? new[] { (DateParameterCode, "ge2020-01-01") }
                : new[] { ("category", "encounter-diagnosis"), (AvailableParameterCode, "y") };

            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams(filter)),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams(filter)));

            SearchOptions options = factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false);

            var inner = Assert.IsType<MultiaryExpression>(FindChain(options.Expression).Expression);
            Assert.Equal(1 + filter.Length, inner.Expressions.Count);
            foreach ((string name, string value) in filter)
            {
                Assert.Contains(inner.Expressions, e => e.ToString() == $"{name}={value}");
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenDistinctFilteredScopesWhoseJoinedFiltersLookIdentical_WhenCreatedWithAChain_ThenBothAreKeptAndRequestIsDenied(bool singleParameterFirst)
        {
            // A decoded value containing '&' and '=' must not make one grant look like a different multi-parameter grant.
            var singleParameter = new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams(("category", $"encounter-diagnosis&{AvailableParameterCode}=y")));
            var twoParameters = new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams(("category", "encounter-diagnosis"), (AvailableParameterCode, "y")));

            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                singleParameterFirst ? singleParameter : twoParameters,
                singleParameterFirst ? twoParameters : singleParameter);

            Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false));
        }

        [Fact]
        public void GivenAnUnavailableFilteredScopeAndAUsableAlternative_WhenCreatedWithAChain_ThenTheUnavailableScopeIsWithdrawn()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams(("category", "encounter-diagnosis"))),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams((UnavailableParameterCode, "patient-B"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false);

            string chainCriteria = FindChain(options.Expression).Expression.ToString();
            Assert.Contains("category=encounter-diagnosis", chainCriteria, StringComparison.Ordinal);
            Assert.DoesNotContain($"{UnavailableParameterCode}=", chainCriteria, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenSeveralFilteredScopesOnTheSameDateParameterWithoutComparators_WhenCreatedWithAChain_ThenTheirValuesAreCombinedInsideTheChain()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams((DateParameterCode, "2020-01-01"))),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams((DateParameterCode, "2010-01-01"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false);

            var inner = Assert.IsType<MultiaryExpression>(FindChain(options.Expression).Expression);
            Assert.Contains(inner.Expressions, e => e.ToString() == $"{DateParameterCode}=2020-01-01,2010-01-01");
        }

        [Theory]
        [InlineData("category:not")]
        [InlineData("category:missing")]
        [InlineData("subject:Patient.name")]
        public void GivenASingleFilteredScopeWithAModifierOrChain_WhenCreatedWithAChain_ThenRequestIsDenied(string code)
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams((code, "encounter-diagnosis"))));

            Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false));
        }

        [Theory]
        [InlineData(UnavailableParameterCode, "patient-B")]
        [InlineData(SemanticParameterCode, "heart")]
        [InlineData("_id", "c1")]
        public void GivenAFarSideScopeFilterThatCannotBeEnforcedInAChain_WhenCreated_ThenRequestIsDenied(string code, string value)
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams((code, value))));

            Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false));
        }

        [Fact]
        public void GivenAFilteredScopeOnALinkFollowedByANestedChain_WhenCreated_ThenRequestIsDenied()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams(("category", "encounter-diagnosis"))));

            Assert.Throws<InvalidSearchOperationException>(
                () => factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:_has:Observation:subject:code", "x") }, onlyIds: false, isIncludesOperation: false));
        }

        [Fact]
        public void GivenAFilteredScopeOnTheInnermostLinkOfANestedChain_WhenCreated_ThenTheFilterIsAppliedToThatLink()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient"),
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((AvailableParameterCode, "loinc-1"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:_has:Observation:subject:status", "x") }, onlyIds: false, isIncludesOperation: false);

            ChainedExpression outer = FindChain(options.Expression);
            ChainedExpression innerChain = Assert.IsType<ChainedExpression>(outer.Expression);
            Assert.Contains($"{AvailableParameterCode}=loinc-1", innerChain.Expression.ToString(), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(KnownResourceTypes.Observation, "頭暈")]
        [InlineData(KnownResourceTypes.Observation, "abc頭")]
        [InlineData(KnownResourceTypes.All, "頭暈")]
        [InlineData(KnownResourceTypes.All, "Ω")]
        [InlineData(KnownResourceTypes.All, "😀")]
        [InlineData(KnownResourceTypes.All, "??")]
        [InlineData(KnownResourceTypes.Observation, "a?b")]
        public void GivenAScopeTokenCodeOutsideWindows1252_WhenCreated_ThenRequestIsRejected(string scopeResourceType, string code)
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(scopeResourceType, DataActions.Read, "patient", CreateSearchParams((TokenParameterCode, code))));

            BadRequestException exception = Assert.Throws<BadRequestException>(
                () => factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false));

            Assert.Contains($"'{TokenParameterCode}'", exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void GivenAWildcardScopeTokenCodeOutsideWindows1252AndRevInclude_WhenCreated_ThenRequestIsRejected()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.All, DataActions.Read, "patient", CreateSearchParams((TokenParameterCode, "頭暈"))));

            Assert.Throws<BadRequestException>(
                () => factory.Create(
                    KnownResourceTypes.Patient,
                    new[] { Tuple.Create("_revinclude", "Observation:subject") },
                    onlyIds: false,
                    isIncludesOperation: false));
        }

        [Fact]
        public void GivenAFarSideScopeTokenCodeOutsideWindows1252_WhenCreatedWithAChain_ThenRequestIsRejected()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Patient, DataActions.Read, "patient"),
                new ScopeRestriction("Condition", DataActions.Read, "patient", CreateSearchParams((TokenParameterCode, "頭暈"))));

            Assert.Throws<BadRequestException>(
                () => factory.Create(KnownResourceTypes.Patient, new List<Tuple<string, string>> { Tuple.Create("_has:Condition:subject:code", "x") }, onlyIds: false, isIncludesOperation: false));
        }

        [Theory]
        [InlineData(KnownResourceTypes.Observation, "8867-4")]
        [InlineData(KnownResourceTypes.Observation, "café")]
        [InlineData(KnownResourceTypes.All, "€™")]
        public void GivenAScopeTokenCodeWithinWindows1252_WhenCreated_ThenScopePredicateIsApplied(string scopeResourceType, string code)
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(scopeResourceType, DataActions.Read, "patient", CreateSearchParams((TokenParameterCode, code))));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            Assert.Contains($"'{code}'", options.Expression.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void GivenACallerSuppliedTokenCodeOutsideWindows1252_WhenCreatedInASmartRequest_ThenRequestIsNotRejected()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient"));

            SearchOptions options = factory.Create(
                KnownResourceTypes.Observation,
                new List<Tuple<string, string>> { Tuple.Create(TokenParameterCode, "頭暈") },
                onlyIds: false,
                isIncludesOperation: false);

            Assert.Contains("'頭暈'", options.Expression.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void GivenAScopeTokenCode_WhenCreated_ThenScopePredicateRequiresBinaryMatch()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient", CreateSearchParams((TokenParameterCode, "ss"))));

            SearchOptions options = factory.Create(KnownResourceTypes.Observation, queryParameters: null, onlyIds: false, isIncludesOperation: false);

            Assert.Contains("(StringEqualsBinary TokenCode 'ss')", options.Expression.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void GivenACallerSuppliedTokenCode_WhenCreatedInASmartRequest_ThenPredicateDoesNotRequireBinaryMatch()
        {
            SearchOptionsFactory factory = CreateFactory(
                new ScopeRestriction(KnownResourceTypes.Observation, DataActions.Read, "patient"));

            SearchOptions options = factory.Create(
                KnownResourceTypes.Observation,
                new List<Tuple<string, string>> { Tuple.Create(TokenParameterCode, "ss") },
                onlyIds: false,
                isIncludesOperation: false);

            string expression = options.Expression.ToString();
            Assert.Contains("(StringEquals TokenCode 'ss')", expression, StringComparison.Ordinal);
            Assert.DoesNotContain("Binary", expression, StringComparison.Ordinal);
        }

        private static List<Tuple<string, string>> CreateRangeQuery(params string[] parameterNames)
        {
            var query = new List<Tuple<string, string>> { Tuple.Create(KnownQueryParameterNames.Type, KnownResourceTypes.Observation) };

            foreach (string name in parameterNames)
            {
                string value = name.ToUpperInvariant() switch
                {
                    "_GLOBALENDSURROGATEID" => "200",
                    "_ENDSURROGATEID" => "100",
                    _ => "1",
                };

                query.Add(Tuple.Create(name, value));
            }

            return query;
        }

        private static SearchParams CreateSearchParams(params (string Name, string Value)[] parameters)
        {
            var searchParams = new SearchParams();

            foreach ((string name, string value) in parameters)
            {
                searchParams.Add(name, value);
            }

            return searchParams;
        }

        private static SearchOptionsFactory CreateFactory(params ScopeRestriction[] scopeRestrictions)
        {
            return CreateFactory(strictHandling: false, scopeRestrictions);
        }

        private static SearchOptionsFactory CreateFactory(bool strictHandling, params ScopeRestriction[] scopeRestrictions)
        {
            return CreateFactory(strictHandling, isBackgroundTask: false, scopeRestrictions);
        }

        private static SearchOptionsFactory CreateFactory(bool strictHandling, bool isBackgroundTask, params ScopeRestriction[] scopeRestrictions)
        {
            return CreateFactory(strictHandling, isBackgroundTask, smartRequest: true, scopeRestrictions);
        }

        private static SearchOptionsFactory CreateFactory(bool strictHandling, bool isBackgroundTask, bool smartRequest, params ScopeRestriction[] scopeRestrictions)
        {
            // The expression parser resolves through the searchable definition manager, so a disabled, pending
            // delete, or reindexing parameter surfaces here as SearchParameterNotSupportedException.
            var expressionParser = Substitute.For<IExpressionParser>();
            expressionParser.Parse(Arg.Any<string[]>(), Arg.Any<string>(), Arg.Any<string>())
                .Returns(callInfo =>
                {
                    string targetType = callInfo.ArgAt<string[]>(0).First();
                    string code = callInfo.ArgAt<string>(1);

                    if (ExpressionParser.ContainsChainOrReverseParameter(code))
                    {
                        return CreateChainExpression(targetType, code, callInfo.ArgAt<string>(2));
                    }

                    if (string.Equals(code, SearchParameterNames.Id, StringComparison.Ordinal))
                    {
                        return Expression.SearchParameter(
                            new SearchParameterInfo(SearchParameterNames.Id, SearchParameterNames.Id, ValueSets.SearchParamType.Token),
                            Expression.StringEquals(FieldName.TokenCode, null, callInfo.ArgAt<string>(2), false));
                    }

                    if (string.Equals(code, TokenParameterCode, StringComparison.Ordinal))
                    {
                        return Expression.SearchParameter(
                            new SearchParameterInfo(TokenParameterCode, TokenParameterCode, ValueSets.SearchParamType.Token),
                            Expression.StringEquals(FieldName.TokenCode, null, callInfo.ArgAt<string>(2), false));
                    }

                    if (string.Equals(code, UnavailableParameterCode, StringComparison.Ordinal))
                    {
                        throw new SearchParameterNotSupportedException(targetType, code);
                    }

                    if (string.Equals(code, ConcreteOnlyParameterCode, StringComparison.Ordinal) &&
                        string.Equals(targetType, KnownResourceTypes.DomainResource, StringComparison.Ordinal))
                    {
                        throw new SearchParameterNotSupportedException(targetType, code);
                    }

                    if (string.Equals(code, ObservationOnlyParameterCode, StringComparison.Ordinal) &&
                        !string.Equals(targetType, KnownResourceTypes.Observation, StringComparison.Ordinal))
                    {
                        throw new SearchParameterNotSupportedException(targetType, code);
                    }

                    if (string.Equals(code, SemanticParameterCode, StringComparison.Ordinal))
                    {
                        return new VectorSearchExpression(
                            new SearchParameterInfo(SemanticParameterCode, SemanticParameterCode, ValueSets.SearchParamType.Special),
                            callInfo.ArgAt<string>(2));
                    }

                    if (string.Equals(code, ReferenceParameterCode, StringComparison.Ordinal))
                    {
                        // Same shape as the production parser for a relative reference such as Patient/A.
                        string[] reference = callInfo.ArgAt<string>(2).Split('/');
                        return Expression.SearchParameter(
                            new SearchParameterInfo(ReferenceParameterCode, ReferenceParameterCode, ValueSets.SearchParamType.Reference, new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject")),
                            Expression.And(
                                Expression.StringEquals(FieldName.ReferenceResourceType, null, reference[0], false),
                                Expression.StringEquals(FieldName.ReferenceResourceId, null, reference[1], false)));
                    }

                    if (code.EndsWith(":not", StringComparison.Ordinal))
                    {
                        return Expression.Not(new TestExpression($"{code}={callInfo.ArgAt<string>(2)}"));
                    }

                    if (code.EndsWith(":missing", StringComparison.Ordinal))
                    {
                        return Expression.MissingSearchParameter(
                            new SearchParameterInfo(code, code, ValueSets.SearchParamType.Token),
                            bool.Parse(callInfo.ArgAt<string>(2)));
                    }

                    return new TestExpression($"{code}={callInfo.ArgAt<string>(2)}");
                });

            expressionParser.ParseInclude(Arg.Any<string[]>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IReadOnlyCollection<string>>())
                .Returns(callInfo =>
                {
                    string includeQuery = callInfo.ArgAt<string>(1);
                    string sourceType = includeQuery.Split(':')[0];
                    bool isReversed = callInfo.ArgAt<bool>(2);
                    bool isIterate = callInfo.ArgAt<bool>(3);
                    var allowedTypes = callInfo.ArgAt<IReadOnlyCollection<string>>(4);
                    string targetType = isReversed || string.Equals(sourceType, KnownResourceTypes.Observation, StringComparison.Ordinal)
                        ? KnownResourceTypes.Patient
                        : KnownResourceTypes.Observation;
                    var referenceParam = new SearchParameterInfo(
                        "subject",
                        "subject",
                        ValueSets.SearchParamType.Reference,
                        new Uri("http://hl7.org/fhir/SearchParameter/Observation-subject"),
                        targetResourceTypes: new[] { targetType });
                    return new IncludeExpression(
                        callInfo.ArgAt<string[]>(0),
                        referenceParam,
                        sourceType,
                        targetType,
                        referencedTypes: null,
                        wildCard: false,
                        reversed: isReversed,
                        iterate: isIterate,
                        allowedResourceTypesByScope: allowedTypes);
                });

            var searchParameterDefinitionManager = Substitute.For<ISearchParameterDefinitionManager>();
            searchParameterDefinitionManager.GetSearchParameter(Arg.Any<string>(), Arg.Any<string>())
                .Returns(new SearchParameterInfo(SearchParameterNames.ResourceType, SearchParameterNames.ResourceType, ValueSets.SearchParamType.Token, SearchParameterNames.ResourceTypeUri));
            searchParameterDefinitionManager.TryGetSearchParameter(Arg.Any<string>(), DateParameterCode, out Arg.Any<SearchParameterInfo>())
                .Returns(callInfo =>
                {
                    callInfo[2] = new SearchParameterInfo(DateParameterCode, DateParameterCode, ValueSets.SearchParamType.Date);
                    return true;
                });

            var requestContext = new DefaultFhirRequestContext
            {
                IsBackgroundTask = isBackgroundTask,
                AccessControlContext = new AccessControlContext
                {
                    ApplyFineGrainedAccessControl = smartRequest,
                    ApplyFineGrainedAccessControlWithSearchParameters = smartRequest,
                },
            };

            if (strictHandling)
            {
                requestContext.RequestHeaders = new Dictionary<string, StringValues>
                {
                    { KnownHeaders.Prefer, new StringValues("handling=strict") },
                };
            }

            foreach (ScopeRestriction restriction in scopeRestrictions)
            {
                requestContext.AccessControlContext.AllowedResourceActions.Add(restriction);
            }

            RequestContextAccessor<IFhirRequestContext> contextAccessor = requestContext.SetupAccessor();

            var sortingValidator = Substitute.For<ISortingValidator>();
            sortingValidator.ValidateSorting(Arg.Any<IReadOnlyList<(SearchParameterInfo, SortOrder)>>(), out Arg.Any<IReadOnlyList<string>>())
                .Returns(true);

            return new SearchOptionsFactory(
                expressionParser,
                () => searchParameterDefinitionManager,
                new OptionsWrapper<CoreFeatureConfiguration>(new CoreFeatureConfiguration()),
                contextAccessor,
                sortingValidator,
                new ExpressionAccessControl(contextAccessor),
                NullLogger<SearchOptionsFactory>.Instance);
        }

        /// <summary>
        /// Builds the chain shape the production parser produces for "_has:Far:ref:rest" (reversed) and
        /// "ref:Target.rest" (forward) keys; the innermost parameter becomes a <see cref="TestExpression"/>.
        /// </summary>
        private static Expression CreateChainExpression(string resourceType, string key, string value)
        {
            var reference = new SearchParameterInfo(
                ReferenceParameterCode,
                ReferenceParameterCode,
                ValueSets.SearchParamType.Reference,
                new Uri("http://hl7.org/fhir/SearchParameter/clinical-subject"));

            if (key.StartsWith("_has:", StringComparison.Ordinal))
            {
                string[] parts = key.Split(':', 4);
                string farType = parts[1];
                return new ChainedExpression(
                    new[] { farType },
                    reference,
                    new[] { resourceType },
                    reversed: true,
                    ParseChainRemainder(farType, parts[3], value));
            }

            int dot = key.IndexOf('.', StringComparison.Ordinal);
            string targetType = key.Substring(0, dot).Split(':')[1];
            return new ChainedExpression(
                new[] { resourceType },
                reference,
                new[] { targetType },
                reversed: false,
                ParseChainRemainder(targetType, key.Substring(dot + 1), value));
        }

        private static Expression ParseChainRemainder(string resourceType, string remainder, string value)
        {
            return ExpressionParser.ContainsChainOrReverseParameter(remainder)
                ? CreateChainExpression(resourceType, remainder, value)
                : new TestExpression($"{remainder}={value}");
        }

        private static ChainedExpression FindChain(Expression expression)
        {
            return expression switch
            {
                ChainedExpression chained => chained,
                MultiaryExpression multiary => multiary.Expressions.Select(FindChain).FirstOrDefault(c => c != null),
                _ => null,
            };
        }

        private sealed class TestExpression : Expression
        {
            private readonly string _description;

            public TestExpression(string description)
            {
                _description = description;
            }

            public override string ToString() => _description;

            public override void AddValueInsensitiveHashCode(ref HashCode hashCode) => hashCode.Add(_description);

            public override bool ValueInsensitiveEquals(Expression other) =>
                other is TestExpression expression && string.Equals(expression._description, _description, StringComparison.Ordinal);

            public override TOutput AcceptVisitor<TContext, TOutput>(IExpressionVisitor<TContext, TOutput> visitor, TContext context) =>
                this is TOutput self ? self : default;
        }
    }
}
