// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using DotLiquid.Util;
using Hl7.Fhir.Model;
using Hl7.Fhir.Rest;
using Hl7.Fhir.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Core.Features.Security.Authorization;
using Microsoft.Health.Fhir.Api.Features.Smart;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Definition;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Resources.Patch;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Search.Converters;
using Microsoft.Health.Fhir.Core.Features.Search.Expressions;
using Microsoft.Health.Fhir.Core.Features.Search.Parameters;
using Microsoft.Health.Fhir.Core.Features.Search.Registry;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;
using Microsoft.Health.Fhir.Core.Features.Security;
using Microsoft.Health.Fhir.Core.Features.Validation.FhirPrimitiveTypes;
using Microsoft.Health.Fhir.Core.Messages.Create;
using Microsoft.Health.Fhir.Core.Messages.Get;
using Microsoft.Health.Fhir.Core.Messages.Patch;
using Microsoft.Health.Fhir.Core.Messages.Upsert;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Extensions;
using Microsoft.Health.Fhir.Scoping;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Fhir.Tests.Common.FixtureParameters;
using Microsoft.Health.Fhir.Tests.Integration.Persistence;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using Claim = System.Security.Claims.Claim;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Tests.Integration.Features.Smart
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.SmartOnFhir)]
    [FhirStorageTestsFixtureArgumentSets(DataStore.All)]

    public class SmartSearchTests : IClassFixture<SmartSearchSharedFixture>
    {
        private readonly SmartSearchSharedFixture _smartFixture;
        private readonly FhirStorageTestsFixture _fixture;

        private IScoped<ISearchService> _searchService;

        private RequestContextAccessor<IFhirRequestContext> _contextAccessor;

        public SmartSearchTests(SmartSearchSharedFixture smartFixture)
        {
            _smartFixture = smartFixture;

            if (ModelInfoProvider.Instance.Version == FhirSpecification.R4 ||
                ModelInfoProvider.Instance.Version == FhirSpecification.R4B)
            {
                _fixture = _smartFixture.Fixture;
                _contextAccessor = _fixture.FhirRequestContextAccessor;
                _searchService = _fixture.SearchService.CreateMockScope();
            }
        }

        [Theory]
        [InlineData("patient.all.read", "Patient", "smart-patient-A", "smart-patient-B")]
        [InlineData("patient/*.rs", "Patient", "smart-patient-A", "smart-patient-B")]
        [InlineData("patient.all.read", "Observation", "smart-observation-A1", "smart-observation-B1")]
        [InlineData("patient/*.rs", "Observation", "smart-observation-A1", "smart-observation-B1")]
        public async Task GivenPractitionerIdentityAndPatientScope_WhenSearchingAndReading_ThenOnlySelectedPatientResourcesAreAccessible(
            string scope, string resourceType, string selectedResourceId, string otherResourceId)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var securityConfiguration = new SecurityConfiguration { Enabled = true };
            securityConfiguration.Authorization.Enabled = true;
            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("scp", scope),
                new Claim("fhirUser", "Practitioner/smart-practitioner-A"),
                new Claim("patient", "smart-patient-A"),
            }));
            _contextAccessor.RequestContext = new FhirRequestContext(
                method: "GET",
                uriString: $"https://localhost/{resourceType}",
                baseUriString: "https://localhost/",
                correlationId: Guid.NewGuid().ToString(),
                requestHeaders: new HeaderDictionary(),
                responseHeaders: new HeaderDictionary())
            {
                Principal = principal,
                ResourceType = resourceType,
            };
            var authorizationService = Substitute.For<IAuthorizationService<DataActions>>();
            authorizationService.CheckAccess(DataActions.Smart, Arg.Any<CancellationToken>()).Returns(DataActions.Smart);
            var middleware = new SmartClinicalScopesMiddleware(
                _ => Task.CompletedTask, NullLogger<SmartClinicalScopesMiddleware>.Instance, ResourceIdPolicy.Standard);
            var query = new List<Tuple<string, string>>
            {
                Tuple.Create("_id", $"{selectedResourceId},{otherResourceId}"),
            };

            await middleware.Invoke(new DefaultHttpContext { User = principal }, _contextAccessor, Options.Create(securityConfiguration), authorizationService);
            var results = await _searchService.Value.SearchAsync(resourceType, query, CancellationToken.None);
            var selectedResource = await _fixture.GetResourceHandler.HandleAsync(
                new GetResourceRequest(new ResourceKey(resourceType, selectedResourceId), bundleResourceContext: null), CancellationToken.None);

            Assert.Equal(selectedResourceId, Assert.Single(results.Results).Resource.ResourceId);
            Assert.Equal(selectedResourceId, selectedResource.Resource.Id);
            await Assert.ThrowsAsync<ResourceNotFoundException>(() => _fixture.GetResourceHandler.HandleAsync(
                new GetResourceRequest(new ResourceKey(resourceType, otherResourceId), bundleResourceContext: null), CancellationToken.None));
        }

#if R4 || R4B
        [Theory]
        [InlineData(KnownResourceTypes.Observation, "")]
        [InlineData(KnownResourceTypes.Observation, "https://external.fhir.invalid/")]
        [InlineData(KnownResourceTypes.Observation, "http://localhost/other-fhir/")]
        [InlineData(KnownResourceTypes.Device, "")]
        [InlineData(KnownResourceTypes.Device, "https://external.fhir.invalid/")]
        [InlineData(KnownResourceTypes.Device, "http://localhost/other-fhir/")]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenPatientIdCollision_WhenSearchingAndReading_ThenOnlyLocalReferencesAuthorizeAccess(string resourceType, string referenceBase)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            string patientId = Guid.NewGuid().ToString("N");
            string resourceId = Guid.NewGuid().ToString("N");
            var patientReference = new ResourceReference($"{referenceBase}Patient/{patientId}");
            Resource resource = resourceType == KnownResourceTypes.Observation
                ? new Observation { Id = resourceId, Status = ObservationStatus.Final, Code = new CodeableConcept("http://loinc.org", "1234-5"), Subject = patientReference }
                : new Device { Id = resourceId, Patient = patientReference };
            await _smartFixture.UpsertResource(resource);

            try
            {
                ConfigureFhirRequestContext(_contextAccessor, new[] { new ScopeRestriction(resourceType, Core.Features.Security.DataActions.Read, "patient") });
                _contextAccessor.RequestContext.AccessControlContext.CompartmentId = patientId;
                _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = KnownResourceTypes.Patient;

                var queries = new[]
                {
                    new List<Tuple<string, string>> { Tuple.Create("_count", "1000") },
                    new List<Tuple<string, string>> { Tuple.Create("_id", resourceId) },
                    new List<Tuple<string, string>> { Tuple.Create("patient", $"Patient/{patientId}") },
                };

                foreach (List<Tuple<string, string>> query in queries)
                {
                    SearchResult results = await _searchService.Value.SearchAsync(resourceType, query, CancellationToken.None);

                    Assert.True(
                        string.IsNullOrEmpty(referenceBase) == results.Results.Any(entry => entry.Resource.ResourceId == resourceId),
                        $"Unexpected compartment membership for {resourceType} with base '{referenceBase}' and query '{string.Join("&", query.Select(parameter => $"{parameter.Item1}={parameter.Item2}"))}'.");
                }

                var request = new GetResourceRequest(new ResourceKey(resourceType, resourceId), bundleResourceContext: null);
                if (string.IsNullOrEmpty(referenceBase))
                {
                    var result = await _fixture.GetResourceHandler.HandleAsync(request, CancellationToken.None);
                    Assert.Equal(resourceId, result.Resource.Id);
                }
                else
                {
                    await Assert.ThrowsAsync<ResourceNotFoundException>(() => _fixture.GetResourceHandler.HandleAsync(request, CancellationToken.None));
                }
            }
            finally
            {
                await _fixture.DataStore.HardDeleteAsync(new ResourceKey(resourceType, resourceId), keepCurrentVersion: false, allowPartialSuccess: false, CancellationToken.None);
            }
        }

        [Theory]
        [InlineData(KnownResourceTypes.Observation, false)]
        [InlineData(KnownResourceTypes.Observation, true)]
        [InlineData(KnownResourceTypes.All, false)]
        [InlineData(KnownResourceTypes.All, true)]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenReferenceScopeAndPatientIdCollision_WhenSearchingAndReading_ThenOnlyLocalReferencesAuthorizeAccess(string scopeResourceType, bool idOnlyScopeValue)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            string patientA = Guid.NewGuid().ToString("N");
            string patientB = Guid.NewGuid().ToString("N");
            (string localA, string externalA, string otherServerA, string localB) = await CreatePatientIdCollisionObservationsAsync(patientA, patientB);
            string[] observationIds = { localA, externalA, otherServerA, localB };

            try
            {
                // A relative scope value (subject=Patient/A or subject=A) names the local Patient A only.
                ConfigureFhirRequestContext(
                    _contextAccessor,
                    new[] { new ScopeRestriction(scopeResourceType, Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("subject", idOnlyScopeValue ? patientA : $"Patient/{patientA}"))) },
                    applyFineGrainedAccessControlWithSearchParameters: true);

                SearchResult scopedResults = await _searchService.Value.SearchAsync(
                    KnownResourceTypes.Observation,
                    new List<Tuple<string, string>> { Tuple.Create("_count", "1000") },
                    CancellationToken.None);

                Assert.Equal(localA, Assert.Single(scopedResults.Results).Resource.ResourceId);

                foreach (string id in observationIds)
                {
                    var request = new GetResourceRequest(new ResourceKey(KnownResourceTypes.Observation, id), bundleResourceContext: null);
                    if (id == localA)
                    {
                        Assert.Equal(localA, (await _fixture.GetResourceHandler.HandleAsync(request, CancellationToken.None)).Resource.Id);
                    }
                    else
                    {
                        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _fixture.GetResourceHandler.HandleAsync(request, CancellationToken.None));
                    }
                }

                // A caller's own relative reference also names the local Patient A in a SMART request (scope without
                // search parameters). Requests without SMART scopes keep matching Patient A on any server.
                foreach (bool smartRequest in new[] { true, false })
                {
                    ConfigureFhirRequestContext(
                        _contextAccessor,
                        new[] { new ScopeRestriction(scopeResourceType, Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search, "system") },
                        applyFineGrainedAccessControlWithSearchParameters: true);
                    _contextAccessor.RequestContext.AccessControlContext.ApplyFineGrainedAccessControl = smartRequest;

                    SearchResult callerResults = await _searchService.Value.SearchAsync(
                        KnownResourceTypes.Observation,
                        new List<Tuple<string, string>> { Tuple.Create("subject", $"Patient/{patientA}") },
                        CancellationToken.None);

                    Assert.Equal(
                        (smartRequest ? new[] { localA } : new[] { localA, externalA, otherServerA }).Order(StringComparer.Ordinal),
                        callerResults.Results.Select(entry => entry.Resource.ResourceId).Order(StringComparer.Ordinal));
                }
            }
            finally
            {
                await DeleteObservationsAsync(observationIds);
            }
        }

        [Theory]
        [InlineData(KnownResourceTypes.Observation)]
        [InlineData(KnownResourceTypes.All)]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenScopeForAnExternalReference_WhenSearchingAndReading_ThenOnlyThatServersReferencesAuthorizeAccess(string scopeResourceType)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            string patientA = Guid.NewGuid().ToString("N");
            string patientB = Guid.NewGuid().ToString("N");
            (string localA, string externalA, string otherServerA, string localB) = await CreatePatientIdCollisionObservationsAsync(patientA, patientB);
            string[] observationIds = { localA, externalA, otherServerA, localB };

            try
            {
                // An absolute scope value names Patient A on that server only. The base URL was already part of
                // this predicate before the fix, so the external patient's Observation stays readable.
                ConfigureFhirRequestContext(
                    _contextAccessor,
                    new[] { new ScopeRestriction(scopeResourceType, Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("subject", $"https://external.fhir.invalid/r4/Patient/{patientA}"))) },
                    applyFineGrainedAccessControlWithSearchParameters: true);

                // The caller's own subject parameter is ANDed with the scope. An absolute reference to the same server
                // matches, while a relative Patient/A names the local patient and a third server matches nothing.
                var expectedResults = new (string Parameter, string Value, string ExpectedId)[]
                {
                    ("_count", "1000", externalA),
                    ("subject", $"https://external.fhir.invalid/r4/Patient/{patientA}", externalA),
                    ("subject", $"Patient/{patientA}", null),
                    ("subject", $"http://localhost/other-fhir/Patient/{patientA}", null),
                };

                foreach ((string parameter, string value, string expectedId) in expectedResults)
                {
                    SearchResult results = await _searchService.Value.SearchAsync(
                        KnownResourceTypes.Observation,
                        new List<Tuple<string, string>> { Tuple.Create(parameter, value) },
                        CancellationToken.None);

                    Assert.Equal(
                        expectedId == null ? Array.Empty<string>() : new[] { expectedId },
                        results.Results.Select(entry => entry.Resource.ResourceId).ToArray());
                }

                foreach (string id in observationIds)
                {
                    var request = new GetResourceRequest(new ResourceKey(KnownResourceTypes.Observation, id), bundleResourceContext: null);
                    if (id == externalA)
                    {
                        Assert.Equal(externalA, (await _fixture.GetResourceHandler.HandleAsync(request, CancellationToken.None)).Resource.Id);
                    }
                    else
                    {
                        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _fixture.GetResourceHandler.HandleAsync(request, CancellationToken.None));
                    }
                }
            }
            finally
            {
                await DeleteObservationsAsync(observationIds);
            }
        }

        [Fact]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenSmartV2ScopeUnionAndSplitNumericChainScope_WhenRevChainedSearchWithId_ThenOnlyTheRequestedPatientIsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Two Patient scopes produce a union; the ge RiskAssessment scope is split into two numeric branches on the chain target.
            // Both patients satisfy every scope and the _has value, so only the _id restriction separates them.
            string method = Guid.NewGuid().ToString("N");
            string[] patientIds = { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") };
            string[] riskAssessmentIds = { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") };

            for (int i = 0; i < patientIds.Length; i++)
            {
                await _smartFixture.UpsertResource(new Patient { Id = patientIds[i], Gender = AdministrativeGender.Male });
                await _smartFixture.UpsertResource(new RiskAssessment
                {
                    Id = riskAssessmentIds[i],
                    Status = ObservationStatus.Final,
                    Subject = new ResourceReference($"Patient/{patientIds[i]}"),
                    Method = new CodeableConcept("http://example.org/method", method),
                    Prediction = new List<RiskAssessment.PredictionComponent> { new RiskAssessment.PredictionComponent { Probability = new FhirDecimal(0.7m) } },
                });
            }

            try
            {
                ConfigureFhirRequestContext(
                    _contextAccessor,
                    new List<ScopeRestriction>
                    {
                        new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("gender", "male"))),
                        new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("gender", "female"))),
                        new ScopeRestriction("RiskAssessment", Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("probability", "ge0.5"))),
                    },
                    applyFineGrainedAccessControlWithSearchParameters: true);

                var query = new List<Tuple<string, string>>
                {
                    Tuple.Create("_id", patientIds[0]),
                    Tuple.Create("_has:RiskAssessment:subject:method", method),
                };

                SearchResult results = await _searchService.Value.SearchAsync(KnownResourceTypes.Patient, query, CancellationToken.None);

                Assert.Equal(new[] { patientIds[0] }, results.Results.Select(r => r.Resource.ResourceId).ToArray());
            }
            finally
            {
                foreach (string id in riskAssessmentIds)
                {
                    await _fixture.DataStore.HardDeleteAsync(new ResourceKey(KnownResourceTypes.RiskAssessment, id), keepCurrentVersion: false, allowPartialSuccess: false, CancellationToken.None);
                }

                foreach (string id in patientIds)
                {
                    await _fixture.DataStore.HardDeleteAsync(new ResourceKey(KnownResourceTypes.Patient, id), keepCurrentVersion: false, allowPartialSuccess: false, CancellationToken.None);
                }
            }
        }

        [Theory]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        [InlineData(null, 10)]
        [InlineData("_lastUpdated", 10)]
        [InlineData("-_lastUpdated", 10)]
        [InlineData("date", 10)]
        [InlineData("-date", 10)]
        [InlineData("date", 1)]
        [InlineData("-date", 1)]
        public async Task GivenMultipleFilteredWildcardScopes_WhenSearching_ThenEachMatchingResourceIsReturnedOnceAndOthersAreExcluded(string sort, int pageSize)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Two filtered wildcard scopes must combine as a union: a resource matching either scope is returned exactly once,
            // and a resource matching neither is excluded. The alpha scope also filters on date while the beta scope admits a
            // resource without a date, so a date sort cannot assume every result has a date and must still return the
            // undated resource in the right position across pages.
            string tagSystem = $"http://example.org/smart-wildcard-union/{Guid.NewGuid():N}";
            string alphaId = CreateSmartV2TestResourceId("wildcard-alpha");
            string betaId = CreateSmartV2TestResourceId("wildcard-beta");
            string bothId = CreateSmartV2TestResourceId("wildcard-both");
            string alphaLateId = CreateSmartV2TestResourceId("wildcard-alpha-late");
            string neitherId = CreateSmartV2TestResourceId("wildcard-neither");

            await _smartFixture.UpsertResource(CreateWildcardUnionObservation(alphaId, "2024-01-01", new Coding(tagSystem, "alpha")));
            await _smartFixture.UpsertResource(CreateWildcardUnionObservation(betaId, effectiveDate: null, new Coding(tagSystem, "beta")));
            await _smartFixture.UpsertResource(CreateWildcardUnionObservation(bothId, "2024-02-01", new Coding(tagSystem, "alpha"), new Coding(tagSystem, "beta")));
            await _smartFixture.UpsertResource(CreateWildcardUnionObservation(alphaLateId, "2024-04-01", new Coding(tagSystem, "alpha")));
            await _smartFixture.UpsertResource(CreateWildcardUnionObservation(neitherId, "2024-02-01", new Coding(tagSystem, "gamma")));

            try
            {
                ConfigureFhirRequestContext(
                    _contextAccessor,
                    new List<ScopeRestriction>
                    {
                        new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("_tag", $"{tagSystem}|alpha"), ("date", "lt2024-02-15"))),
                        new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("_tag", $"{tagSystem}|beta"))),
                    },
                    applyFineGrainedAccessControlWithSearchParameters: true);

                var returnedIds = new List<string>();
                string continuationToken = null;
                int pages = 0;

                do
                {
                    var query = new List<Tuple<string, string>>
                    {
                        Tuple.Create("_id", string.Join(",", alphaId, betaId, bothId, alphaLateId, neitherId)),
                        Tuple.Create(KnownQueryParameterNames.Count, pageSize.ToString(CultureInfo.InvariantCulture)),
                    };

                    if (sort != null)
                    {
                        query.Add(Tuple.Create(KnownQueryParameterNames.Sort, sort));
                    }

                    if (continuationToken != null)
                    {
                        query.Add(Tuple.Create(KnownQueryParameterNames.ContinuationToken, ContinuationTokenEncoder.Encode(continuationToken)));
                    }

                    SearchResult results = await _searchService.Value.SearchAsync(KnownResourceTypes.Observation, query, CancellationToken.None);

                    Assert.True(results.Results.Count() <= pageSize);
                    returnedIds.AddRange(results.Results.Select(r => r.Resource.ResourceId));
                    continuationToken = results.ContinuationToken;
                    Assert.True(++pages <= 10, "Paging did not terminate.");
                }
                while (continuationToken != null);

                // Missing sort values sort lowest: first ascending, last descending.
                string[] expectedOrder = sort switch
                {
                    "_lastUpdated" => new[] { alphaId, betaId, bothId },
                    "-_lastUpdated" => new[] { bothId, betaId, alphaId },
                    "date" => new[] { betaId, alphaId, bothId },
                    "-date" => new[] { bothId, alphaId, betaId },
                    _ => null,
                };

                if (expectedOrder != null)
                {
                    Assert.Equal(expectedOrder, returnedIds);
                }
                else
                {
                    Assert.Equal(new[] { alphaId, betaId, bothId }.OrderBy(id => id), returnedIds.OrderBy(id => id));
                }

                Assert.DoesNotContain(alphaLateId, returnedIds);
                Assert.DoesNotContain(neitherId, returnedIds);
            }
            finally
            {
                await DeleteObservationsAsync(new[] { alphaId, betaId, bothId, alphaLateId, neitherId });
            }
        }

        [Fact]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenMultipleFilteredWildcardScopesAndNoOtherPredicate_WhenSearchingAtSystemLevel_ThenEachMatchingResourceIsReturnedOnceAndOthersAreExcluded()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Arrange: the scope union is the only predicate of the query; the unique tag system isolates this run's resources.
            string tagSystem = $"http://example.org/smart-wildcard-union-system/{Guid.NewGuid():N}";
            string alphaId = CreateSmartV2TestResourceId("system-union-alpha");
            string betaId = CreateSmartV2TestResourceId("system-union-beta");
            string bothId = CreateSmartV2TestResourceId("system-union-both");
            string neitherId = CreateSmartV2TestResourceId("system-union-neither");

            await _smartFixture.UpsertResource(CreateWildcardUnionObservation(alphaId, effectiveDate: null, new Coding(tagSystem, "alpha")));
            await _smartFixture.UpsertResource(CreateWildcardUnionObservation(betaId, effectiveDate: null, new Coding(tagSystem, "beta")));
            await _smartFixture.UpsertResource(CreateWildcardUnionObservation(bothId, effectiveDate: null, new Coding(tagSystem, "alpha"), new Coding(tagSystem, "beta")));
            await _smartFixture.UpsertResource(CreateWildcardUnionObservation(neitherId, effectiveDate: null, new Coding(tagSystem, "gamma")));

            try
            {
                ConfigureFhirRequestContext(
                    _contextAccessor,
                    new List<ScopeRestriction>
                    {
                        new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("_tag", $"{tagSystem}|alpha"))),
                        new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("_tag", $"{tagSystem}|beta"))),
                    },
                    applyFineGrainedAccessControlWithSearchParameters: true);

                // Act
                SearchResult results = await _searchService.Value.SearchAsync(null, null, CancellationToken.None);

                // Assert
                string[] returnedIds = results.Results.Select(r => r.Resource.ResourceId).ToArray();
                Assert.Null(results.ContinuationToken);
                Assert.Equal(new[] { alphaId, betaId, bothId }.OrderBy(id => id), returnedIds.OrderBy(id => id));
                Assert.DoesNotContain(neitherId, returnedIds);
            }
            finally
            {
                await DeleteObservationsAsync(new[] { alphaId, betaId, bothId, neitherId });
            }
        }

        [Theory]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        [InlineData("_tag:not", "alpha")]
        [InlineData("date:missing", "true")]
        public async Task GivenOnlyANegatedScopeForTheRequestedType_WhenSearching_ThenTheSearchIsDenied(string parameter, string value)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Arrange
            string tagSystem = $"http://example.org/smart-negated-scope/{Guid.NewGuid():N}";
            string scopeValue = parameter.StartsWith("_tag", StringComparison.Ordinal) ? $"{tagSystem}|{value}" : value;
            ConfigureFhirRequestContext(
                _contextAccessor,
                new List<ScopeRestriction>
                {
                    new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Search, "system", CreateSearchParams((parameter, scopeValue))),
                },
                applyFineGrainedAccessControlWithSearchParameters: true);

            // Act
            InvalidSearchOperationException exception = await Assert.ThrowsAsync<InvalidSearchOperationException>(
                () => _searchService.Value.SearchAsync(KnownResourceTypes.Observation, null, CancellationToken.None));

            // Assert
            Assert.Contains(parameter, exception.Message, StringComparison.Ordinal);
        }

        [Theory]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        [InlineData("_tag:not", "alpha")]
        [InlineData("date:missing", "true")]
        public async Task GivenANegatedScopeAlongsideAPositiveScope_WhenSearching_ThenOnlyThePositiveScopeResourcesAreReturned(string parameter, string value)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Arrange: "excluded" is the resource the negated scope must exclude (tagged alpha, and dated). "negationOnly"
            // matches only the negated scope, which cannot be enforced inside the union and is withdrawn (fail-closed).
            string tagSystem = $"http://example.org/smart-negated-scope/{Guid.NewGuid():N}";
            string positiveId = CreateSmartV2TestResourceId("negated-positive");
            string excludedId = CreateSmartV2TestResourceId("negated-excluded");
            string negationOnlyId = CreateSmartV2TestResourceId("negated-only");

            await _smartFixture.UpsertResource(CreateWildcardUnionObservation(positiveId, "2024-01-01", new Coding(tagSystem, "beta")));
            await _smartFixture.UpsertResource(CreateWildcardUnionObservation(excludedId, "2024-01-01", new Coding(tagSystem, "alpha")));
            await _smartFixture.UpsertResource(CreateWildcardUnionObservation(negationOnlyId, effectiveDate: null, new Coding(tagSystem, "gamma")));

            string scopeValue = parameter.StartsWith("_tag", StringComparison.Ordinal) ? $"{tagSystem}|{value}" : value;

            try
            {
                ConfigureFhirRequestContext(
                    _contextAccessor,
                    new List<ScopeRestriction>
                    {
                        new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Search, "system", CreateSearchParams((parameter, scopeValue))),
                        new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("_tag", $"{tagSystem}|beta"))),
                    },
                    applyFineGrainedAccessControlWithSearchParameters: true);

                var query = new List<Tuple<string, string>> { Tuple.Create("_id", string.Join(",", positiveId, excludedId, negationOnlyId)) };

                // Act
                SearchResult results = await _searchService.Value.SearchAsync(KnownResourceTypes.Observation, query, CancellationToken.None);

                // Assert
                string[] returnedIds = results.Results.Select(r => r.Resource.ResourceId).ToArray();
                Assert.Equal(new[] { positiveId }, returnedIds);
                Assert.DoesNotContain(excludedId, returnedIds);
            }
            finally
            {
                await DeleteObservationsAsync(new[] { positiveId, excludedId, negationOnlyId });
            }
        }

        [Theory]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GivenMultipleFilteredWildcardScopesAndAQuantitySearch_WhenSearching_ThenEveryScopeFilterIsEnforced(bool codeInScope)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Arrange: each union leg combines several scope parameters with a quantity search parameter; every scope
            // parameter of a leg must still restrict that leg.
            string labFinalId = CreateSmartV2TestResourceId("quantity-lab-final");
            string vitalId = CreateSmartV2TestResourceId("quantity-vital");
            string labOtherStatusId = CreateSmartV2TestResourceId("quantity-lab-other-status");
            string otherCategoryId = CreateSmartV2TestResourceId("quantity-other-category");
            string[] ids = { labFinalId, vitalId, labOtherStatusId, otherCategoryId };

            await _smartFixture.UpsertResource(CreateQuantityObservation(labFinalId, "laboratory", ObservationStatus.Final));
            await _smartFixture.UpsertResource(CreateQuantityObservation(vitalId, "vital-signs", ObservationStatus.Final));
            await _smartFixture.UpsertResource(CreateQuantityObservation(labOtherStatusId, "laboratory", ObservationStatus.EnteredInError));
            await _smartFixture.UpsertResource(CreateQuantityObservation(otherCategoryId, "therapy", ObservationStatus.Final));

            var firstScopeParameters = new List<(string, string)> { ("category", "laboratory"), ("status", "final") };
            var query = new List<Tuple<string, string>>
            {
                Tuple.Create("_id", string.Join(",", ids)),
                Tuple.Create("value-quantity", "gt0"),
            };

            if (codeInScope)
            {
                firstScopeParameters.Add(("code", "1234-5"));
            }
            else
            {
                query.Add(Tuple.Create("code", "1234-5"));
            }

            try
            {
                ConfigureFhirRequestContext(
                    _contextAccessor,
                    new List<ScopeRestriction>
                    {
                        new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Search, "system", CreateSearchParams(firstScopeParameters.ToArray())),
                        new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("category", "vital-signs"))),
                    },
                    applyFineGrainedAccessControlWithSearchParameters: true);

                // Act
                SearchResult results = await _searchService.Value.SearchAsync(KnownResourceTypes.Observation, query, CancellationToken.None);

                // Assert
                string[] returnedIds = results.Results.Select(r => r.Resource.ResourceId).ToArray();
                Assert.Equal(new[] { labFinalId, vitalId }.OrderBy(id => id), returnedIds.OrderBy(id => id));
            }
            finally
            {
                await DeleteObservationsAsync(ids);
            }
        }

        [Fact]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenAQuantityPredicateInsideASmartScopeLeg_WhenSearchingWithMoreFilters_ThenEveryScopeAndQueryFilterIsEnforced()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Arrange: the first scope leg has a quantity predicate, which the numeric range rewriter splits in two; the
            // query filters that follow the scope union must still restrict the union result.
            string labHighId = CreateSmartV2TestResourceId("scope-quantity-lab-high");
            string labLowId = CreateSmartV2TestResourceId("scope-quantity-lab-low");
            string vitalId = CreateSmartV2TestResourceId("scope-quantity-vital");
            string labHighOtherStatusId = CreateSmartV2TestResourceId("scope-quantity-lab-high-other-status");
            string otherCategoryId = CreateSmartV2TestResourceId("scope-quantity-other-category");
            string[] ids = { labHighId, labLowId, vitalId, labHighOtherStatusId, otherCategoryId };

            await _smartFixture.UpsertResource(CreateQuantityObservation(labHighId, "laboratory", ObservationStatus.Final));
            await _smartFixture.UpsertResource(CreateQuantityObservation(labLowId, "laboratory", ObservationStatus.Final, value: 1));
            await _smartFixture.UpsertResource(CreateQuantityObservation(vitalId, "vital-signs", ObservationStatus.Final, value: 1));
            await _smartFixture.UpsertResource(CreateQuantityObservation(labHighOtherStatusId, "laboratory", ObservationStatus.EnteredInError));
            await _smartFixture.UpsertResource(CreateQuantityObservation(otherCategoryId, "therapy", ObservationStatus.Final));

            var query = new List<Tuple<string, string>>
            {
                Tuple.Create("_id", string.Join(",", ids)),
                Tuple.Create("status", "final"),
                Tuple.Create("code", "1234-5"),
            };

            try
            {
                ConfigureFhirRequestContext(
                    _contextAccessor,
                    new List<ScopeRestriction>
                    {
                        new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("category", "laboratory"), ("value-quantity", "gt3"))),
                        new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("category", "vital-signs"))),
                    },
                    applyFineGrainedAccessControlWithSearchParameters: true);

                // Act
                SearchResult results = await _searchService.Value.SearchAsync(KnownResourceTypes.Observation, query, CancellationToken.None);

                // Assert
                string[] returnedIds = results.Results.Select(r => r.Resource.ResourceId).ToArray();
                Assert.Equal(new[] { labHighId, vitalId }.OrderBy(id => id), returnedIds.OrderBy(id => id));
            }
            finally
            {
                await DeleteObservationsAsync(ids);
            }
        }

        private static Observation CreateQuantityObservation(string id, string category, ObservationStatus status, decimal value = 5)
        {
            return new Observation
            {
                Id = id,
                Status = status,
                Category = new List<CodeableConcept> { new CodeableConcept("http://terminology.hl7.org/CodeSystem/observation-category", category) },
                Code = new CodeableConcept("http://loinc.org", "1234-5"),
                Value = new Quantity(value, "mg"),
            };
        }

        private static Observation CreateWildcardUnionObservation(string id, string effectiveDate, params Coding[] tags)
        {
            return new Observation
            {
                Id = id,
                Status = ObservationStatus.Final,
                Code = new CodeableConcept("http://loinc.org", "8867-4"),
                Effective = effectiveDate == null ? null : new FhirDateTime(effectiveDate),
                Meta = new Meta { Tag = tags.ToList() },
            };
        }

        [Fact]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenScopeTokenCodes_WhenSearching_ThenOnlyExactWindows1252CodesAuthorizeAccess()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // The default SQL collation treats "ß" and "ss" as equal, so these codes collide for normal search.
            string prefix = Guid.NewGuid().ToString("N");
            string sharpSCode = $"{prefix}ß";
            string doubleSCode = $"{prefix}ss";
            string sharpSId = Guid.NewGuid().ToString("N");
            string doubleSId = Guid.NewGuid().ToString("N");
            string trailingSpaceId = Guid.NewGuid().ToString("N");
            string[] patientIds = { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") };

            foreach (string patientId in patientIds)
            {
                await _smartFixture.UpsertResource(new Patient { Id = patientId });
            }

            await _smartFixture.UpsertResource(new Observation { Id = sharpSId, Status = ObservationStatus.Final, Code = new CodeableConcept("http://example.org/codes", sharpSCode), Subject = new ResourceReference($"Patient/{patientIds[0]}") });
            await _smartFixture.UpsertResource(new Observation { Id = doubleSId, Status = ObservationStatus.Final, Code = new CodeableConcept("http://example.org/codes", doubleSCode), Subject = new ResourceReference($"Patient/{patientIds[1]}") });

            // SQL pads trailing spaces when comparing, so this code would otherwise match the "ss" scope code.
            await _smartFixture.UpsertResource(new Observation { Id = trailingSpaceId, Status = ObservationStatus.Final, Code = new CodeableConcept("http://example.org/codes", doubleSCode + " "), Subject = new ResourceReference($"Patient/{patientIds[2]}") });

            try
            {
                foreach ((string scopeCode, string expectedId) in new[] { (doubleSCode, doubleSId), (sharpSCode, sharpSId) })
                {
                    ConfigureFhirRequestContext(
                        _contextAccessor,
                        new[] { new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("code", scopeCode))) },
                        applyFineGrainedAccessControlWithSearchParameters: true);

                    SearchResult scopedResults = await _searchService.Value.SearchAsync(KnownResourceTypes.Observation, new List<Tuple<string, string>>(), CancellationToken.None);

                    Assert.Equal(expectedId, Assert.Single(scopedResults.Results).Resource.ResourceId);
                }

                // Scope codes that the token code column cannot store, or that contain its '?' substitute, are rejected rather than matching other codes.
                foreach (string unsupportedCode in new[] { $"{prefix}日本", $"{prefix}??" })
                {
                    ConfigureFhirRequestContext(
                        _contextAccessor,
                        new[] { new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("code", unsupportedCode))) },
                        applyFineGrainedAccessControlWithSearchParameters: true);

                    await Assert.ThrowsAsync<BadRequestException>(() => _searchService.Value.SearchAsync(KnownResourceTypes.Observation, new List<Tuple<string, string>>(), CancellationToken.None));
                }

                // A filtered wildcard scope on a direct search is a single token filter, which would otherwise use dbo.GetResourcesByTokens.
                ConfigureFhirRequestContext(
                    _contextAccessor,
                    new[] { new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("code", doubleSCode))) },
                    applyFineGrainedAccessControlWithSearchParameters: true);

                SearchResult wildcardResults = await _searchService.Value.SearchAsync(KnownResourceTypes.Observation, new List<Tuple<string, string>>(), CancellationToken.None);

                Assert.Equal(doubleSId, Assert.Single(wildcardResults.Results).Resource.ResourceId);

                // A scope on the _has target applies the same exact match.
                ConfigureFhirRequestContext(
                    _contextAccessor,
                    new[]
                    {
                        new ScopeRestriction(KnownResourceTypes.Patient, Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search, "system"),
                        new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("code", doubleSCode))),
                    },
                    applyFineGrainedAccessControlWithSearchParameters: true);

                SearchResult hasResults = await _searchService.Value.SearchAsync(
                    KnownResourceTypes.Patient,
                    new List<Tuple<string, string>>
                    {
                        Tuple.Create("_id", string.Join(",", patientIds)),
                        Tuple.Create("_has:Observation:subject:status", "final"),
                    },
                    CancellationToken.None);

                Assert.Equal(patientIds[1], Assert.Single(hasResults.Results).Resource.ResourceId);

                // A caller's own code keeps normal search behavior in a SMART request.
                ConfigureFhirRequestContext(
                    _contextAccessor,
                    new[] { new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search, "system") },
                    applyFineGrainedAccessControlWithSearchParameters: true);

                SearchResult callerResults = await _searchService.Value.SearchAsync(
                    KnownResourceTypes.Observation,
                    new List<Tuple<string, string>> { Tuple.Create("code", doubleSCode) },
                    CancellationToken.None);

                Assert.Equal(
                    new[] { sharpSId, doubleSId, trailingSpaceId }.Order(StringComparer.Ordinal),
                    callerResults.Results.Select(entry => entry.Resource.ResourceId).Order(StringComparer.Ordinal));
            }
            finally
            {
                await DeleteObservationsAsync(new[] { sharpSId, doubleSId, trailingSpaceId });

                foreach (string patientId in patientIds)
                {
                    await _fixture.DataStore.HardDeleteAsync(new ResourceKey(KnownResourceTypes.Patient, patientId), keepCurrentVersion: false, allowPartialSuccess: false, CancellationToken.None);
                }
            }
        }

        private async Task<(string LocalA, string ExternalA, string OtherServerA, string LocalB)> CreatePatientIdCollisionObservationsAsync(string patientA, string patientB)
        {
            // Three Observations about "Patient A" on different servers, and one about the local Patient B.
            (string Id, string Subject)[] observations =
            {
                (Guid.NewGuid().ToString("N"), $"Patient/{patientA}"),
                (Guid.NewGuid().ToString("N"), $"https://external.fhir.invalid/r4/Patient/{patientA}"),
                (Guid.NewGuid().ToString("N"), $"http://localhost/other-fhir/Patient/{patientA}"),
                (Guid.NewGuid().ToString("N"), $"Patient/{patientB}"),
            };

            foreach ((string id, string subject) in observations)
            {
                await _smartFixture.UpsertResource(new Observation { Id = id, Status = ObservationStatus.Final, Code = new CodeableConcept("http://loinc.org", "1234-5"), Subject = new ResourceReference(subject) });
            }

            return (observations[0].Id, observations[1].Id, observations[2].Id, observations[3].Id);
        }

        private async Task DeleteObservationsAsync(IEnumerable<string> observationIds)
        {
            foreach (string id in observationIds)
            {
                await _fixture.DataStore.HardDeleteAsync(new ResourceKey(KnownResourceTypes.Observation, id), keepCurrentVersion: false, allowPartialSuccess: false, CancellationToken.None);
            }
        }
#endif

        [Theory]
        [InlineData(254, false)]
        [InlineData(255, true)]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenAnIdentifierScopeWithASystemOfAGivenLength_WhenSearching_ThenMatchesAreUnchangedAndAWarningIsReturnedExactlyAtTheIndexedLength(int systemLength, bool expectWarning)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            const string prefix = "urn:truncated-scope:";
            const string code = "TRUNCATED-SCOPE-CODE";
            string system = prefix + new string('s', systemLength - prefix.Length);
            string allowedId = Guid.NewGuid().ToString("N");
            string otherId = Guid.NewGuid().ToString("N");

            await _smartFixture.UpsertResource(new Observation { Id = allowedId, Status = ObservationStatus.Final, Code = new CodeableConcept("http://loinc.org", "1234-5"), Identifier = new List<Identifier> { new Identifier(system, code) } });
            await _smartFixture.UpsertResource(new Observation { Id = otherId, Status = ObservationStatus.Final, Code = new CodeableConcept("http://loinc.org", "1234-5"), Identifier = new List<Identifier> { new Identifier(prefix + "unrelated", code) } });

            try
            {
                ConfigureFhirRequestContext(
                    _contextAccessor,
                    new[] { new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search, "system", CreateSearchParams(("identifier", $"{system}|{code}"))) },
                    applyFineGrainedAccessControlWithSearchParameters: true);
                var bundleIssues = new List<OperationOutcomeIssue>();
                _contextAccessor.RequestContext.BundleIssues.Returns(bundleIssues);

                SearchResult results = await _searchService.Value.SearchAsync(
                    KnownResourceTypes.Observation,
                    new List<Tuple<string, string>> { Tuple.Create("_count", "1000") },
                    CancellationToken.None);

                Assert.Equal(allowedId, Assert.Single(results.Results).Resource.ResourceId);
                if (expectWarning)
                {
                    OperationOutcomeIssue issue = Assert.Single(bundleIssues);
                    Assert.Equal(OperationOutcomeConstants.IssueSeverity.Warning, issue.Severity);
                    Assert.StartsWith("Truncated search value for parameter 'identifier'", issue.Diagnostics, StringComparison.Ordinal);
                    Assert.DoesNotContain(system, issue.Diagnostics, StringComparison.Ordinal);
                }
                else
                {
                    Assert.Empty(bundleIssues);
                }
            }
            finally
            {
                foreach (string id in new[] { allowedId, otherId })
                {
                    await _fixture.DataStore.HardDeleteAsync(new ResourceKey(KnownResourceTypes.Observation, id), keepCurrentVersion: false, allowPartialSuccess: false, CancellationToken.None);
                }
            }
        }

        [Fact]
        public async Task GivenScopesWithReadForAllResources_WhenRevIncludeObservations_PatientAndObservationReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // try to query both the Patient resource and the Observation resource using revinclude
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-patient-A"));
            query.Add(new Tuple<string, string>("_revinclude", "Observation:subject"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // assert that only the patient and Observations are returned
            Assert.Collection<SearchResultEntry>(
                results.Results,
                e => Assert.Equal("Patient", e.Resource.ResourceTypeName),
                e2 => Assert.Equal("Observation", e2.Resource.ResourceTypeName),
                e3 => Assert.Equal("Observation", e3.Resource.ResourceTypeName));
        }

        [Fact]
        public async Task GivenScopesForPatientAndObservation_WhenRevIncludeObservations_PatientAndObservationReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // try to query both the Patient resource and the Observation resource using revinclude
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-patient-A"));
            query.Add(new Tuple<string, string>("_revinclude", "Observation:subject"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.Patient, Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // assert that only the patient and Observations are returned
            Assert.Collection<SearchResultEntry>(
                results.Results,
                e => Assert.Equal("Patient", e.Resource.ResourceTypeName),
                e2 => Assert.Equal("Observation", e2.Resource.ResourceTypeName),
                e3 => Assert.Equal("Observation", e3.Resource.ResourceTypeName));
        }

        [Fact]
        public async Task GivenScopesWithReadForPatient_WhenRevIncludeObservationsAndEncounter_OnlyPatientObservationsAndEncounterResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // try to query both the Patient resource and the Observation resource using revinclude
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-patient-A"));
            query.Add(new Tuple<string, string>("_revinclude", "Observation:subject"));
            query.Add(new Tuple<string, string>("_revinclude", "Encounter:subject"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.Patient, Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // assert that only Patient, Observations and Encounter are returned
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Encounter");
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Appointment");
        }

        [Fact]
        public async Task GivenScopesWithReadForPatient_WhenRevIncludeObservations_OnlyPatientResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // try to query both the Patient resource and the Observation resource using revinclude
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-patient-A"));
            query.Add(new Tuple<string, string>("_revinclude", "Observation:subject"));

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // assert that only the patient is returned
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Observation");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient");
        }

        [Fact]
        public async Task GivenScopesWithReadForAllResource_WhenRevincludeWithWildCardRequest_ReturnsAllResourcesThatReferenceThePatient()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>() { new Tuple<string, string>("_revinclude", "*:*"), new Tuple<string, string>("_id", "smart-patient-A") };
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // assert that different resources are returned
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Encounter");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Appointment");
        }

        [Fact]
        public async Task GivenScopesForPatientAndObservation_WhenRevincludeWithWildCardRequest_ReturnsOnlyPatientAndObservation()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>() { new Tuple<string, string>("_revinclude", "*:*"), new Tuple<string, string>("_id", "smart-patient-A") };
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // assert that only the patient and Observation is returned
            Assert.True(results.Results.Count() == 3);
            Assert.Collection<SearchResultEntry>(
                results.Results,
                e => Assert.Equal("Patient", e.Resource.ResourceTypeName),
                e2 => Assert.Equal("Observation", e2.Resource.ResourceTypeName),
                e3 => Assert.Equal("Observation", e3.Resource.ResourceTypeName));
        }

        [Fact]
        public async Task GivenScopesForPatientAndObservation_WhenRevIncludeObservations_PatientAndObservationReturned1()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // try to query both the Patient resource and the Observation resource using revinclude
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-patient-A"));
            query.Add(new Tuple<string, string>("_revinclude", "Observation:subject"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.Patient, Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // assert that only the patient is returned
            Assert.Collection<SearchResultEntry>(
                results.Results,
                e => Assert.Equal("Patient", e.Resource.ResourceTypeName),
                e2 => Assert.Equal("Observation", e2.Resource.ResourceTypeName),
                e3 => Assert.Equal("Observation", e3.Resource.ResourceTypeName));
        }

        [Fact]
        public async Task GivenScopesForPatientAndObservation_WhenIncludeObservations_PatientAndObservationReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // try to query both the Patient resource and the Observation resource using revinclude
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-observation-A1"));
            query.Add(new Tuple<string, string>("_include", "Observation:subject"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.Patient, Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // assert that only the patient is returned
            Assert.Collection<SearchResultEntry>(
                results.Results,
                e => Assert.Equal("Observation", e.Resource.ResourceTypeName),
                e2 => Assert.Equal("Patient", e2.Resource.ResourceTypeName));
        }

        [Fact]
        public async Task GivenScopesForObservation_WhenIncludePatient_OnlyObservationResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // try to query both the Patient resource and the Observation resource using revinclude
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-observation-A1"));
            query.Add(new Tuple<string, string>("_include", "Observation:subject"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction(KnownResourceTypes.Medication, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // assert that only the Observation is returned
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Patient");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation");
        }

        [Fact]
        public async Task GivenScopesWithReadForAllResource_WhenIncludeWithWildCardRequest_ReturnsCorrectResources()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>() { new Tuple<string, string>("_include", "*:*"), new Tuple<string, string>("_id", "smart-observation-A1") };
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // assert that Patient, Observation and Practitioner resources are returned
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Practitioner");
        }

        [Fact]
        public async Task GivenScopesForPatientAndObservation_WhenIncludeWithWildCardRequest_ReturnsOnlyPatientAndObservation()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>() { new Tuple<string, string>("_include", "*:*"), new Tuple<string, string>("_id", "smart-observation-A1") };
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // assert that Patient, and Observation resources are returned and Practitioner is not returned
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation");
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Practitioner");
        }

        [Fact]
        public async Task GivenPatientScopeReadAll_WhenIncludeReferencesResourceOutsideCompartment_ThenOutOfCompartmentResourceIsNotReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Compartment leak reproduction: _include must not cross the compartment boundary.
            // The caller is a SMART patient-scoped user (patient/*.read) confined to Patient/smart-leak-child.
            // Coverage/smart-leak-coverage is inside the child's compartment (beneficiary = smart-leak-child),
            // but its subscriber references Patient/smart-leak-parent, a DIFFERENT patient that is outside the
            // caller's compartment. Expanding _include=Coverage:subscriber must NOT disclose the parent patient,
            // because include authorization currently only checks the produced resource type, not the compartment.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-coverage"));
            query.Add(new Tuple<string, string>("_include", "Coverage:subscriber"));

            // Request a page larger than the entire cross-compartment fixture (16 resources in
            // SmartCompartmentLeak.json) so the whole result set fits on a single page. This guarantees the
            // compartment filtering below is what excludes the parent Patient, not paging: a non-null primary
            // ContinuationToken would mean results were truncated and the assertions could pass vacuously.
            query.Add(new Tuple<string, string>("_count", "50"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Coverage", query, CancellationToken.None);

            // The single page holds every match, so no primary continuation token should be produced.
            Assert.Null(results.ContinuationToken);

            // The in-compartment primary match should still be returned.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Coverage" && x.Resource.ResourceId == "smart-leak-coverage");

            // The out-of-compartment patient pulled in via _include must NOT be disclosed.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-parent");
        }

        [Fact]
        public async Task GivenPatientScopeReadAll_WhenRevIncludeReturnsResourceOutsideCompartment_ThenOutOfCompartmentResourceIsNotReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Compartment leak reproduction: _revinclude must not cross the compartment boundary.
            // The caller is a SMART patient-scoped user (patient/*.read) confined to Patient/smart-leak-child.
            // Observation/smart-leak-child-obs is inside the child's compartment (subject = smart-leak-child).
            // DiagnosticReport/smart-leak-parent-report belongs to Patient/smart-leak-parent (subject = parent),
            // so it is OUTSIDE the caller's compartment, yet its result references the child's observation.
            // Expanding _revinclude=DiagnosticReport:result must NOT disclose the parent's DiagnosticReport.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-child-obs"));
            query.Add(new Tuple<string, string>("_revinclude", "DiagnosticReport:result"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // The in-compartment primary match should still be returned.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs");

            // The out-of-compartment DiagnosticReport pulled in via _revinclude must NOT be disclosed.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "DiagnosticReport" && x.Resource.ResourceId == "smart-leak-parent-report");
        }

        // -----------------------------------------------------------------------
        // Observation.focus cross-compartment leak regression tests
        //
        // Data layout (see SmartCompartmentLeak.json):
        //   smart-leak-parent   = Patient B  (the subscriber / subject owner)
        //   smart-leak-child    = Patient A  (the beneficiary / focus target)
        //   smart-leak-focus-obs           subject=Parent, focus=[Child]
        //   smart-leak-child-obs-with-outside-focus  subject=Child, focus=[Parent]
        //   smart-leak-child-procedure     subject=Child
        // -----------------------------------------------------------------------

        [Fact]
        public async Task GivenPatientBScopeReadAll_WhenObservationSubjectPatientBFocusPatientA_ThenPatientANotExposedViaFocusInclude()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ caller is patient-scoped to Patient B (smart-leak-parent).
            // smart-leak-focus-obs lives in Patient B's compartment (subject = Parent) and
            // carries a focus reference pointing to Patient A (smart-leak-child), who is
            // outside Patient B's compartment.
            // Expanding _include=Observation:focus must NOT disclose Patient A.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-focus-obs"));
            query.Add(new Tuple<string, string>("_include", "Observation:focus"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-parent";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // Assert ─ the in-compartment primary Observation must still be returned.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-focus-obs");

            // The out-of-compartment Patient A reached via Observation.focus must NOT be disclosed.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-child");
        }

        [Fact]
        public async Task GivenPatientAScopeReadAll_WhenObservationOnlyReferencesPatientAThroughFocus_ThenObservationIsNotReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Arrange
            var query = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("_id", "smart-leak-focus-obs"),
            };
            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // Assert
            Assert.DoesNotContain(results.Results, result => result.Resource.ResourceId == "smart-leak-focus-obs");
        }

        [Fact]
        public async Task GivenPatientAScopeReadAll_WhenRevIncludeObservationFocusForPatientA_ThenOutOfCompartmentObservationNotReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ caller is patient-scoped to Patient A (smart-leak-child).
            // smart-leak-focus-obs has focus = Patient A, but its subject = Patient B, so it
            // lives OUTSIDE Patient A's compartment.  Expanding _revinclude=Observation:focus
            // on Patient A must NOT surface smart-leak-focus-obs.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-child"));
            query.Add(new Tuple<string, string>("_revinclude", "Observation:focus"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // Assert ─ Patient A itself is the primary match and must be returned.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-child");

            // The Observation (focus = Patient A but subject = Patient B) is OUTSIDE Patient A's
            // compartment and must NOT be disclosed via _revinclude=Observation:focus.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-focus-obs");
        }

        [Fact]
        public async Task GivenPatientAScopeReadAll_WhenIncludeObservationFocusOnInCompartmentObs_ThenOutOfCompartmentPatientNotReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ caller is patient-scoped to Patient A (smart-leak-child).
            // smart-leak-child-obs-with-outside-focus is in Patient A's compartment (subject = Child)
            // but its focus points to Patient B (smart-leak-parent), who is OUTSIDE the compartment.
            // Following _include=Observation:focus must NOT disclose Patient B.
            //
            // This is DISTINCT from the Coverage:subscriber leak test
            // (GivenPatientScopeReadAll_WhenIncludeReferencesResourceOutsideCompartment...): there the
            // out-of-compartment target is reached through Coverage:subscriber, a parameter the Patient
            // CompartmentDefinition DOES nominate as Coverage membership, so the leak is about not letting a
            // formal membership parameter expand the compartment across its boundary. Here the reference is
            // Observation.focus, which is NOT nominated as Observation membership by the Patient
            // CompartmentDefinition, so this guards that an arbitrary Patient-targeting reference cannot confer
            // membership or leak its target. Both scenarios are required and must be kept.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-child-obs-with-outside-focus"));
            query.Add(new Tuple<string, string>("_include", "Observation:focus"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // Assert ─ the in-compartment Observation is the primary match and must be returned.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs-with-outside-focus");

            // Patient B (the focus target) must NOT be disclosed because it is outside Patient A's compartment.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-parent");
        }

        [Fact]
        public async Task GivenPatientAScopeReadAll_WhenRevIncludeSubjectMappings_ThenEncounterConditionImagingStudyAllReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Arrange ─ caller is patient-scoped to smart-patient-A (Patient A).
            // Verify that legitimate subject-based compartment members (Encounter, Condition,
            // ImagingStudy) remain fully visible after the focus-leak fixture data is loaded.
            // Existing fixture resources used: smart-encounter-A1, smart-condition-A1,
            // smart-imagingstudy-A1 (all in SmartPatientA.json, all subject = smart-patient-A).
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-patient-A"));
            query.Add(new Tuple<string, string>("_revinclude", "Encounter:subject"));
            query.Add(new Tuple<string, string>("_revinclude", "Condition:subject"));
            query.Add(new Tuple<string, string>("_revinclude", "ImagingStudy:subject"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // Assert ─ the patient plus each legitimate subject-mapped type must be present.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-patient-A");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Encounter" && x.Resource.ResourceId == "smart-encounter-A1");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Condition" && x.Resource.ResourceId == "smart-condition-A1");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "ImagingStudy" && x.Resource.ResourceId == "smart-imagingstudy-A1");

            // The focus-based leak Observations must NOT appear: their subjects are NOT smart-patient-A.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceId == "smart-leak-focus-obs");
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceId == "smart-leak-child-obs-with-outside-focus");

            // Exact size proves nothing extra leaks in: the Patient plus exactly one Encounter, one Condition
            // and one ImagingStudy (the only smart-patient-A subject members of those types in the fixture).
            Assert.Equal(4, results.Results.Count());
        }

        [Fact]
        public async Task GivenPatientAScopeReadAll_WhenRevIncludeProcedureSubject_ThenProcedureIsVisibleAndFocusObsIsNot()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Arrange ─ caller is patient-scoped to smart-leak-child (Patient A).
            // smart-leak-child-procedure has subject = Patient A → in-compartment.
            // smart-leak-focus-obs has subject = Patient B → NOT in Patient A's compartment,
            // so it must not surface even when doing a broad _revinclude.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-child"));
            query.Add(new Tuple<string, string>("_revinclude", "Procedure:subject"));
            query.Add(new Tuple<string, string>("_revinclude", "Observation:subject"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // Assert ─ the patient and in-compartment resources must be present.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-child");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Procedure" && x.Resource.ResourceId == "smart-leak-child-procedure");

            // Observations with subject = Patient A (child) are in-compartment.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs-with-outside-focus");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs-outside-device");

            // The Observation whose subject is Patient B must NOT appear (out-of-compartment).
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-focus-obs");

            // Exact size proves nothing extra leaks in: the Patient, its one Procedure, and exactly the three
            // Observations whose subject is smart-leak-child (child-obs, child-obs-with-outside-focus and
            // child-obs-outside-device). No out-of-compartment resource is present.
            Assert.Equal(5, results.Results.Count());
        }

        // Every chain and _has link must land on a resource inside the caller's compartment (or a shared type);
        // otherwise that link does not match. Each negative case has a positive control that follows the same
        // path but stays inside the compartment. Cases cover: a forward chain, _has, _has from a shared type
        // (Practitioner), nested _has, and a two-hop chain whose first or second hop leaves the compartment.
        [Theory]
        [InlineData("smart-leak-parent", "Observation", "focus:Patient.name", "SMARTLeakChild", null)]
        [InlineData("smart-leak-parent", "Observation", "focus:Patient.name", "SMARTLeakParent", "smart-leak-root-focus-obs")]
        [InlineData("smart-leak-child", "Patient", "_has:Observation:focus:code", "http://loinc.org|4548-4", null)]
        [InlineData("smart-leak-child", "Patient", "_has:Observation:subject:code", "http://loinc.org|8867-4", "smart-leak-child")]
        [InlineData("smart-leak-child", "Practitioner", "_has:Observation:performer:code", "http://loinc.org|4548-4", null)]
        [InlineData("smart-leak-parent", "Practitioner", "_has:Observation:performer:code", "http://loinc.org|4548-4", "smart-practitioner-A")]
        [InlineData("smart-leak-child", "Patient", "_has:Observation:subject:_has:DiagnosticReport:result:_id", "smart-leak-parent-report", null)]
        [InlineData("smart-leak-child", "Patient", "_has:Observation:subject:_has:DiagnosticReport:result:_id", "smart-leak-child-report", "smart-leak-child")]
        [InlineData("smart-leak-child", "DiagnosticReport", "result:Observation.focus:Patient.name", "SMARTLeakParent", null)]
        [InlineData("smart-leak-child", "DiagnosticReport", "result:Observation.subject:Patient.name", "SMARTLeakChild", "smart-leak-child-report")]
        [InlineData("smart-leak-parent", "DiagnosticReport", "result:Observation.focus:Patient.name", "SMARTLeakParent", null)]
        public async Task GivenPatientScopedCaller_WhenAnyChainOrHasLinkLeavesCompartment_ThenThatLinkDoesNotMatch(
            string compartmentId,
            string resourceType,
            string parameter,
            string value,
            string expectedResourceId)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange
            var query = new List<Tuple<string, string>>
            {
                new(parameter, value),
            };
            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = compartmentId;
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync(resourceType, query, CancellationToken.None);

            // Assert
            if (expectedResourceId == null)
            {
                Assert.Empty(results.Results);
            }
            else
            {
                Assert.Single(results.Results, x => x.Resource.ResourceTypeName == resourceType && x.Resource.ResourceId == expectedResourceId);
                Assert.Single(results.Results);
            }
        }

        [Fact]
        public async Task GivenPatientBScopeReadAll_WhenIncludesPagingCrossesUnauthorizedFocusTarget_ThenAllAuthorizedTargetsAreReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange. Target surrogate IDs put the unauthorized child Patient between the
            // authorized shared Practitioner and authorized parent Patient.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_tag", "testTag|smart-leak"));
            query.Add(new Tuple<string, string>("_include", "Observation:focus"));
            query.Add(new Tuple<string, string>("_includesCount", "1"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-parent";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var firstPage = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotNull(firstPage.IncludesContinuationToken);

            var nextQuery = new List<Tuple<string, string>>(query)
            {
                new Tuple<string, string>(
                    KnownQueryParameterNames.IncludesContinuationToken,
                    ContinuationTokenEncoder.Encode(firstPage.IncludesContinuationToken)),
            };
            var secondPage = await _searchService.Value.SearchAsync(
                "Observation",
                nextQuery,
                CancellationToken.None,
                isIncludesOperation: true);

            // Assert
            var includedResources = firstPage.Results
                .Concat(secondPage.Results)
                .Where(result => result.SearchEntryMode == Microsoft.Health.Fhir.ValueSets.SearchEntryMode.Include)
                .ToList();
            Assert.Contains(includedResources, result => result.Resource.ResourceId == "smart-practitioner-A");
            Assert.Contains(includedResources, result => result.Resource.ResourceId == "smart-leak-parent");
            Assert.DoesNotContain(includedResources, result => result.Resource.ResourceId == "smart-leak-child");
        }

        [Theory]
        [InlineData("Observation:patient:Patient", 10)]
        [InlineData("Observation:patient", 10)]
        [InlineData("Observation:patient:Patient", 1)]
        [InlineData("Observation:patient", 1)]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenPatientAndObservationScopes_WhenTypedOrUntypedRevIncludeIsPaged_ThenOnlyObservationsAreIncluded(
            string revInclude,
            int includesCount)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var patientId = $"smart-revinclude-{Guid.NewGuid():N}";
            var observationIds = new[]
            {
                $"{patientId}-observation-a",
                $"{patientId}-observation-b",
            };

            await _smartFixture.UpsertResource(new Patient { Id = patientId });
            foreach (string observationId in observationIds)
            {
                await _smartFixture.UpsertResource(new Observation
                {
                    Id = observationId,
                    Status = ObservationStatus.Final,
                    Subject = new ResourceReference($"Patient/{patientId}"),
                });
            }

            await _smartFixture.UpsertResource(new Procedure
            {
                Id = $"{patientId}-procedure",
                Status = EventStatus.Completed,
                Subject = new ResourceReference($"Patient/{patientId}"),
            });

            var patientScope = new ScopeRestriction(
                KnownResourceTypes.Patient,
                Core.Features.Security.DataActions.Read,
                "patient");
            var observationScope = new ScopeRestriction(
                KnownResourceTypes.Observation,
                Core.Features.Security.DataActions.Read,
                "patient");
            ConfigureFhirRequestContext(_contextAccessor, new[] { patientScope, observationScope });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = patientId;
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = KnownResourceTypes.Patient;

            var query = new List<Tuple<string, string>>
            {
                Tuple.Create("_id", patientId),
                Tuple.Create("_revinclude", revInclude),
                Tuple.Create("_includesCount", includesCount.ToString()),
            };

            var page = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Equal(includesCount == 1, page.IncludesContinuationToken != null);

            var includedResources = page.Results
                .Where(result => result.SearchEntryMode == Microsoft.Health.Fhir.ValueSets.SearchEntryMode.Include)
                .ToList();
            while (page.IncludesContinuationToken != null)
            {
                var continuationQuery = new List<Tuple<string, string>>(query)
                {
                    Tuple.Create(
                        KnownQueryParameterNames.IncludesContinuationToken,
                        ContinuationTokenEncoder.Encode(page.IncludesContinuationToken)),
                };
                page = await _searchService.Value.SearchAsync(
                    "Patient",
                    continuationQuery,
                    CancellationToken.None,
                    isIncludesOperation: true);
                includedResources.AddRange(page.Results
                    .Where(result => result.SearchEntryMode == Microsoft.Health.Fhir.ValueSets.SearchEntryMode.Include));
            }

            Assert.DoesNotContain(includedResources, result => result.Resource.ResourceTypeName == "Procedure");
            Assert.Equal(
                observationIds.OrderBy(id => id, StringComparer.Ordinal),
                includedResources
                    .Where(result => result.Resource.ResourceTypeName == KnownResourceTypes.Observation)
                    .Select(result => result.Resource.ResourceId)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(id => id, StringComparer.Ordinal));
        }

        [Theory]
        [InlineData("Observation:subject:Patient", 10)]
        [InlineData("Observation:subject", 10)]
        [InlineData("Observation:subject:Patient", 1)]
        [InlineData("Observation:subject", 1)]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenPatientAndObservationScopes_WhenTypedOrUntypedIncludeIsPaged_ThenOnlyPatientsAreIncluded(
            string include,
            int includesCount)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var patientIds = new[]
            {
                $"smart-include-{Guid.NewGuid():N}-a",
                $"smart-include-{Guid.NewGuid():N}-b",
            };
            var groupId = $"smart-include-{Guid.NewGuid():N}-group";
            var observationIds = new[]
            {
                $"smart-include-{Guid.NewGuid():N}-observation-a",
                $"smart-include-{Guid.NewGuid():N}-observation-b",
                $"smart-include-{Guid.NewGuid():N}-observation-group",
            };

            foreach (string patientId in patientIds)
            {
                await _smartFixture.UpsertResource(new Patient { Id = patientId });
            }

            await _smartFixture.UpsertResource(new Group { Id = groupId, Type = Group.GroupType.Person });
            for (int i = 0; i < observationIds.Length; i++)
            {
                string subjectReference = i < patientIds.Length
                    ? $"Patient/{patientIds[i]}"
                    : $"Group/{groupId}";
                await _smartFixture.UpsertResource(new Observation
                {
                    Id = observationIds[i],
                    Status = ObservationStatus.Final,
                    Subject = new ResourceReference(subjectReference),
                });
            }

            var patientScope = new ScopeRestriction(
                KnownResourceTypes.Patient,
                Core.Features.Security.DataActions.Read,
                "system");
            var observationScope = new ScopeRestriction(
                KnownResourceTypes.Observation,
                Core.Features.Security.DataActions.Read,
                "system");
            ConfigureFhirRequestContext(_contextAccessor, new[] { patientScope, observationScope });

            var query = new List<Tuple<string, string>>
            {
                Tuple.Create("_id", string.Join(",", observationIds)),
                Tuple.Create("_include", include),
                Tuple.Create("_includesCount", includesCount.ToString()),
            };

            var page = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.Equal(includesCount == 1, page.IncludesContinuationToken != null);

            var includedResources = page.Results
                .Where(result => result.SearchEntryMode == Microsoft.Health.Fhir.ValueSets.SearchEntryMode.Include)
                .ToList();
            while (page.IncludesContinuationToken != null)
            {
                var continuationQuery = new List<Tuple<string, string>>(query)
                {
                    Tuple.Create(
                        KnownQueryParameterNames.IncludesContinuationToken,
                        ContinuationTokenEncoder.Encode(page.IncludesContinuationToken)),
                };
                page = await _searchService.Value.SearchAsync(
                    "Observation",
                    continuationQuery,
                    CancellationToken.None,
                    isIncludesOperation: true);
                includedResources.AddRange(page.Results
                    .Where(result => result.SearchEntryMode == Microsoft.Health.Fhir.ValueSets.SearchEntryMode.Include));
            }

            Assert.DoesNotContain(includedResources, result => result.Resource.ResourceTypeName == KnownResourceTypes.Group);
            Assert.Equal(
                patientIds.OrderBy(id => id, StringComparer.Ordinal),
                includedResources
                    .Where(result => result.Resource.ResourceTypeName == KnownResourceTypes.Patient)
                    .Select(result => result.Resource.ResourceId)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(id => id, StringComparer.Ordinal));
        }

        [Fact]
        public async Task GivenIncludesContinuationTokenFromOneCompartment_WhenConsumedUnderDifferentCompartment_ThenAuthorizationIsReapplied()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // An includes continuation token encodes only a scan position (the matched surrogate-id window and
            // the last included surrogate id) — never any authorization. Compartment authorization is derived
            // from the CURRENT request context every time the token is consumed. This test mints a token under
            // Patient B (smart-leak-parent) and replays that SAME token under Patient A (smart-leak-child) to
            // prove authorization is reapplied for whichever compartment consumes it, not baked into the token.
            //
            // Determinism: _include=Observation:device targets two Devices of the SAME resource type, so the
            // include order depends on surrogate id alone — independent of the per-deployment ResourceTypeId
            // order. smart-leak-parent-device-early is seeded immediately before smart-leak-parent-device, so
            // with _includesCount=1 the early Device is ALWAYS page one under Patient B and
            // smart-leak-parent-device is ALWAYS on the continuation page. This guarantees the unauthorized
            // target is reached via a continuation token (never the base page). Both Devices are assigned to
            // Patient B, so both are authorized under Patient B; smart-leak-parent-device is genuinely reachable
            // under Patient A because the in-window smart-leak-child-obs-with-outside-focus (subject = Child)
            // also references it — yet it is out of Patient A's compartment and must be excluded there.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_tag", "testTag|smart-leak"));
            query.Add(new Tuple<string, string>("_include", "Observation:device"));
            query.Add(new Tuple<string, string>("_includesCount", "1"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-parent";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Page one under Patient B is deterministically the lower-surrogate early Device (authorized under
            // Patient B), and smart-leak-parent-device is deferred to the continuation page.
            var firstPage = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            var firstPageIncludes = firstPage.Results
                .Where(result => result.SearchEntryMode == Microsoft.Health.Fhir.ValueSets.SearchEntryMode.Include)
                .ToList();
            Assert.Contains(firstPageIncludes, result => result.Resource.ResourceId == "smart-leak-parent-device-early");
            Assert.DoesNotContain(firstPageIncludes, result => result.Resource.ResourceId == "smart-leak-parent-device");
            Assert.NotNull(firstPage.IncludesContinuationToken);

            var continuationQuery = new List<Tuple<string, string>>(query)
            {
                new Tuple<string, string>(
                    KnownQueryParameterNames.IncludesContinuationToken,
                    ContinuationTokenEncoder.Encode(firstPage.IncludesContinuationToken)),
            };

            // Consume the continuation token under its minting context (Patient B): smart-leak-parent-device is
            // the next authorized Device, so it is legitimately disclosed here. This proves the token
            // deterministically reaches the parent-assigned Device — the resource the cross-context read below
            // must NOT disclose — and guards against a vacuous cross-context assertion.
            var sameContextPage = await _searchService.Value.SearchAsync(
                "Observation",
                continuationQuery,
                CancellationToken.None,
                isIncludesOperation: true);
            var sameContextIncludes = sameContextPage.Results
                .Where(result => result.SearchEntryMode == Microsoft.Health.Fhir.ValueSets.SearchEntryMode.Include)
                .ToList();
            Assert.Contains(sameContextIncludes, result => result.Resource.ResourceId == "smart-leak-parent-device");

            // Replay the IDENTICAL continuation token under a DIFFERENT compartment context (Patient A,
            // smart-leak-child). smart-leak-parent-device remains a reachable include candidate in the reused
            // match window via smart-leak-child-obs-with-outside-focus (subject = Child, device = parent Device),
            // but compartment authorization is re-derived for Patient A and must exclude it.
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var crossContextPage = await _searchService.Value.SearchAsync(
                "Observation",
                continuationQuery,
                CancellationToken.None,
                isIncludesOperation: true);
            var crossContextIncludes = crossContextPage.Results
                .Where(result => result.SearchEntryMode == Microsoft.Health.Fhir.ValueSets.SearchEntryMode.Include)
                .ToList();

            // The parent-assigned Device, authorized only under the token's minting context, must NOT leak into
            // Patient A's context. Every included resource returned must be authorized to Patient A.
            Assert.DoesNotContain(crossContextIncludes, result => result.Resource.ResourceId == "smart-leak-parent-device");
            Assert.All(crossContextIncludes, result => Assert.NotEqual("smart-leak-parent-device", result.Resource.ResourceId));
        }

        [Fact]
        public async Task GivenPatientScopeReadAll_WhenIterativeIncludeCrossesCompartment_ThenOutOfCompartmentResourceIsNotReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ caller is patient-scoped to Patient A (smart-leak-child). Two-hop chain:
            // DiagnosticReport/smart-leak-child-report (subject = Child, in-compartment)
            //   --result--> Observation/smart-leak-child-obs-with-outside-focus (subject = Child, in-compartment)
            //   --focus--> Patient/smart-leak-parent (OUTSIDE the compartment).
            // The iterative include hop must be compartment-checked just like the first hop.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-child-report"));
            query.Add(new Tuple<string, string>("_include", "DiagnosticReport:result"));
            query.Add(new Tuple<string, string>("_include:iterate", "Observation:focus"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("DiagnosticReport", query, CancellationToken.None);

            // Assert ─ the in-compartment report and its in-compartment result Observation are returned.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "DiagnosticReport" && x.Resource.ResourceId == "smart-leak-child-report");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs-with-outside-focus");

            // The out-of-compartment Patient reached on the second (iterate) hop must NOT be disclosed.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-parent");
        }

        [Fact]
        public async Task GivenPatientScopeReadAll_WhenIterativeRevIncludeCrossesCompartment_ThenOutOfCompartmentResourceIsNotReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ caller is patient-scoped to Patient A (smart-leak-child). Two-hop reverse chain:
            // _revinclude=Observation:subject pulls the child's Observations (in-compartment), then
            // _revinclude:iterate=DiagnosticReport:result pulls reports referencing those Observations:
            //   DiagnosticReport/smart-leak-child-report  (subject = Child)  → in-compartment, returned
            //   DiagnosticReport/smart-leak-parent-report (subject = Parent) → OUTSIDE, must not be disclosed.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-child"));
            query.Add(new Tuple<string, string>("_revinclude", "Observation:subject"));
            query.Add(new Tuple<string, string>("_revinclude:iterate", "DiagnosticReport:result"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // Assert ─ the patient, their Observations, and the in-compartment report are returned.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-child");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs-with-outside-focus");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "DiagnosticReport" && x.Resource.ResourceId == "smart-leak-child-report");

            // The parent's report references the child's Observation but is outside the compartment.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "DiagnosticReport" && x.Resource.ResourceId == "smart-leak-parent-report");
        }

        [Fact]
        public async Task GivenPatientScopeReadAll_WhenTypedWildcardInclude_ThenOnlyCompartmentResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ same shape as the "_include=*" wildcard test, but using the typed wildcard form
            // "Coverage:*". ExpressionParser.ParseInclude produces a THIRD distinct IncludeExpression for
            // this form: "*" leaves SourceResourceType null, "*:*" sets it to "*", and "Coverage:*" sets it
            // to the concrete type while still setting WildCard. Only the first two forms were covered, so
            // this pins the compartment predicate to the typed-wildcard parse path as well.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-coverage"));
            query.Add(new Tuple<string, string>("_include", "Coverage:*"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Coverage", query, CancellationToken.None);

            // Assert ─ the in-compartment Coverage and the compartment root are returned...
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Coverage" && x.Resource.ResourceId == "smart-leak-coverage");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-child");

            // ...but the subscriber Patient outside the compartment is not.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-parent");
        }

        [Fact]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenPatientScopeReadAll_WhenIncludingDeviceReferencedByInCompartmentResource_ThenOtherPatientsDeviceIsNotReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ Device is the only resource type with CONDITIONAL compartment visibility
            // (GetConditionalCompartmentRules): a Device is visible when it is unassigned, or when
            // Device.patient references the compartment root. Every existing Device test approaches Device
            // as a MATCH (searching /Device) or through _include=Device:patient. This one approaches it as
            // an include CANDIDATE from a different resource type: Observation/smart-leak-child-obs-outside-device
            // is inside the child's compartment but its Observation.device points at smart-leak-parent-device,
            // which belongs to the parent. Following that reference must not disclose the parent's device.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-child-obs-outside-device"));
            query.Add(new Tuple<string, string>("_include", "Observation:device"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // Assert ─ the in-compartment Observation is still a match...
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs-outside-device");

            // ...but the referenced Device assigned to another patient must not be included.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == KnownResourceTypes.Device && x.Resource.ResourceId == "smart-leak-parent-device");
        }

        [Fact]
        public async Task GivenPatientScopeReadAll_WhenWildcardInclude_ThenOnlyCompartmentResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ caller is patient-scoped to Patient A (smart-leak-child). _include=* expands every
            // reference of the in-compartment Coverage: beneficiary/payor = Child (compartment root, allowed),
            // subscriber = Parent (outside the compartment, must not be disclosed).
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-coverage"));
            query.Add(new Tuple<string, string>("_include", "*"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Coverage", query, CancellationToken.None);

            // Assert
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Coverage" && x.Resource.ResourceId == "smart-leak-coverage");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-child");
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-parent");
        }

        [Fact]
        public async Task GivenPatientScopeReadAll_WhenWildcardRevInclude_ThenOnlyCompartmentResourcesReturnedWithoutDuplicates()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ caller is patient-scoped to Patient A (smart-leak-child). _revinclude=* expands every
            // resource referencing the child. Observation/smart-leak-focus-obs references the child only via
            // `focus` (its subject is the Parent), so it is NOT a compartment member and must not be disclosed.
            // Coverage/smart-leak-coverage references the child through BOTH beneficiary and payor and must be
            // returned exactly once.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-child"));
            query.Add(new Tuple<string, string>("_revinclude", "*"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // Assert ─ in-compartment referencing resources are returned.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-child");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs-with-outside-focus");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Procedure" && x.Resource.ResourceId == "smart-leak-child-procedure");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "DiagnosticReport" && x.Resource.ResourceId == "smart-leak-child-report");

            // Multi-parameter membership (beneficiary + payor) must not produce duplicates.
            Assert.Single(results.Results, x => x.Resource.ResourceTypeName == "Coverage" && x.Resource.ResourceId == "smart-leak-coverage");

            // The Observation referencing the child only via `focus` is outside the compartment.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-focus-obs");
        }

        [Fact]
        public async Task GivenSmartV2GranularScopesWithFilters_WhenIncludeReferencesResourceOutsideCompartment_ThenCompartmentIsStillEnforced()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ SMART v2 fine-grained scopes WITH search parameters
            // (patient/Coverage.s?status=active + patient/Patient.s), confined to Patient A (smart-leak-child).
            // This exercises the coexistence of the re-generated v2 scope union and the compartment candidate
            // predicate in the same include statement. The Patient scope grants the Patient TYPE, but the
            // compartment must still exclude the out-of-compartment subscriber (smart-leak-parent).
            var scopeRestrictionCoverage = new ScopeRestriction("Coverage", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("status", "active")));
            var scopeRestrictionPatient = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestrictionCoverage, scopeRestrictionPatient }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-coverage"));
            query.Add(new Tuple<string, string>("_include", "Coverage:subscriber"));
            query.Add(new Tuple<string, string>("_include", "Coverage:beneficiary"));

            // Act
            var results = await _searchService.Value.SearchAsync("Coverage", query, CancellationToken.None);

            // Assert ─ the active in-compartment Coverage and the in-compartment beneficiary are returned.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Coverage" && x.Resource.ResourceId == "smart-leak-coverage");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-child");

            // The subscriber is allowed by TYPE under the Patient scope but is outside the compartment.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-parent");
        }

        [Fact]
        public async Task GivenPatientScopeReadAll_WhenIncludeResolvesToCompartmentRootPatient_ThenPatientIsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Arrange ─ positive path for the compartment-root branch of the candidate predicate:
            // including the subject of the child's own Observation must return the child Patient itself.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-child-obs"));
            query.Add(new Tuple<string, string>("_include", "Observation:subject"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // Assert
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-child");
        }

        [Fact]
        public async Task GivenPatientScopeReadAll_WhenIncludeResolvesToUniversalResourceType_ThenUniversalResourceIsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Arrange ─ positive path for the shared/universal-type branch of the candidate predicate:
            // caller is patient-scoped to Patient B (smart-leak-parent); smart-leak-shared-focus-obs is in
            // B's compartment (subject = Parent) and its focus references a Practitioner, a universal type
            // that every SMART compartment may read.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-shared-focus-obs"));
            query.Add(new Tuple<string, string>("_include", "Observation:focus"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-parent";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // Assert
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-shared-focus-obs");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Practitioner" && x.Resource.ResourceId == "smart-practitioner-A");
        }

        [Fact]
        public async Task GivenPatientScopeReadAll_WhenSortedSearchWithInclude_ThenCompartmentIsEnforcedOnIncludes()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ caller is patient-scoped to Patient A (smart-leak-child). A sorted search emits the
            // includes after the sorted filtered-data split, so the include compartment predicate must hold
            // there too: the subject include resolves to the compartment root (allowed) while the focus include
            // of smart-leak-child-obs-with-outside-focus points at the Parent (denied).
            // NOTE: this test sorts by _lastUpdated. Sorting by a search parameter value (e.g. _sort=date)
            // combined with a SMART compartment returns an empty result set even WITHOUT includes — a
            // pre-existing defect on main in the sort-value/union interplay, unrelated to include
            // authorization. Extend this test to _sort=<param> once that defect is fixed.
            // Tracked by https://github.com/microsoft/fhir-server/issues/5672.
            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-leak-child";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_tag", "testTag|smart-leak"));
            query.Add(new Tuple<string, string>("_sort", "-_lastUpdated"));
            query.Add(new Tuple<string, string>("_include", "Observation:subject"));
            query.Add(new Tuple<string, string>("_include", "Observation:focus"));

            // Act
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // Assert ─ both in-compartment Observations are returned and the subject include resolves to the child.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-child-obs-with-outside-focus");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-child");

            // The Observation whose subject is the Parent must not be a match, and the Parent must not be included.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-focus-obs");
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-parent");
        }

        [Fact]
        public async Task GivenPatientCompartmentDefinition_WhenMaterializedMembershipResolved_ThenEveryResolvableCompartmentTypeIsCovered()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Guard for compartment membership resolution in SqlCompartmentSearchRewriter: every Patient
            // compartment resource type whose definition resolves to at least one supported reference search
            // parameter must yield a membership rule. A compartment definition or search parameter change that
            // silently drops a resource type from SMART compartment membership fails here instead of shipping.
            (CompartmentDefinitionManager compartmentDefinitionManager, IReadOnlyDictionary<string, IReadOnlyCollection<SearchParameterInfo>> membership) =
                await ResolveMaterializedMembershipAsync("Patient");

            AssertMaterializedMembershipCoversResolvableTypes(compartmentDefinitionManager, membership, Microsoft.Health.Fhir.ValueSets.CompartmentType.Patient);

            // Types mapped through the combined clinical-patient parameter resolve to that parameter, which the
            // indexer materializes like any other reference parameter.
            foreach (string subjectMappedType in new[] { "Encounter", "Procedure", "ImagingStudy" })
            {
                Assert.Contains(
                    membership[subjectMappedType],
                    parameter => parameter.Code == "patient");
            }

            // Resource-specific compartment parameters resolve to the formal parameter named by the
            // CompartmentDefinition - never to sibling parameters that merely reference the compartment root.
            Assert.Contains(membership["Provenance"], parameter => parameter.Code == "patient");
            Assert.Contains(membership["AuditEvent"], parameter => parameter.Code == "patient");
            Assert.Contains(membership["Person"], parameter => parameter.Code == "patient");

            // Membership must remain the FORMAL compartment definition: Observation is a member via
            // subject/performer only — `focus` merely references the patient and must never be membership.
            Assert.DoesNotContain(membership["Observation"], parameter => parameter.Code == "focus");
        }

        [Fact]
        public async Task GivenPractitionerCompartmentDefinition_WhenMaterializedMembershipResolved_ThenEveryResolvableCompartmentTypeIsCovered()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Same guard as the Patient compartment, for Practitioner (SMART user launch context).
            (CompartmentDefinitionManager compartmentDefinitionManager, IReadOnlyDictionary<string, IReadOnlyCollection<SearchParameterInfo>> membership) =
                await ResolveMaterializedMembershipAsync("Practitioner");

            AssertMaterializedMembershipCoversResolvableTypes(compartmentDefinitionManager, membership, Microsoft.Health.Fhir.ValueSets.CompartmentType.Practitioner);

            // Practitioner compartment parameters resolve to the formal parameters named by the
            // CompartmentDefinition. Encounter-practitioner and Person-practitioner are resolve()-based, which
            // the indexer evaluates via LightweightReferenceToElementResolver, so they are materialized.
            Assert.Contains(membership["Encounter"], parameter => parameter.Code == "practitioner");
            Assert.Contains(membership["Person"], parameter => parameter.Code == "practitioner");

            // EpisodeOfCare is a member via care-manager only.
            Assert.Contains(membership["EpisodeOfCare"], parameter => parameter.Code == "care-manager");

            // Observation is a member of the Practitioner compartment via `performer` only.
            Assert.Contains(membership["Observation"], parameter => parameter.Code == "performer");
            Assert.DoesNotContain(membership["Observation"], parameter => parameter.Code == "focus");
        }

        [Fact]
        public async Task GivenPractitionerScopeReadAll_WhenIncludeReferencesPatientOutsideCompartment_ThenPatientIsNotReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ caller is user-scoped to Practitioner/smart-practitioner-A (SMART user launch).
            // Observation/smart-leak-pract-obs is in the practitioner's compartment (performer = Practitioner A)
            // but its subject is Patient/smart-leak-parent, who has no general-practitioner and is therefore
            // OUTSIDE the practitioner's compartment. Expanding _include=Observation:subject must not disclose them.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-leak-pract-obs"));
            query.Add(new Tuple<string, string>("_include", "Observation:subject"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "user");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-practitioner-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Practitioner";

            // Act
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // Assert ─ the in-compartment Observation (member via performer) is returned.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-pract-obs");

            // The out-of-compartment Patient reached via Observation.subject must NOT be disclosed.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-leak-parent");
        }

        [Fact]
        public async Task GivenPractitionerScopeReadAll_WhenRevIncludeObservations_ThenOnlyPerformerMembersAreReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ caller is user-scoped to Practitioner/smart-practitioner-A.
            // smart-leak-pract-obs references the practitioner via `performer` (a Practitioner-compartment
            // parameter for Observation) and must be returned. smart-leak-shared-focus-obs references the
            // practitioner only via `focus`, which is NOT a compartment parameter, and must NOT be returned.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-practitioner-A"));
            query.Add(new Tuple<string, string>("_revinclude", "Observation:performer"));
            query.Add(new Tuple<string, string>("_revinclude", "Observation:focus"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "user");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-practitioner-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Practitioner";

            // Act
            var results = await _searchService.Value.SearchAsync("Practitioner", query, CancellationToken.None);

            // Assert ─ the practitioner (compartment root) and the performer-member Observation are returned.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Practitioner" && x.Resource.ResourceId == "smart-practitioner-A");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-pract-obs");

            // The Observation referencing the practitioner only via `focus` is outside the compartment.
            Assert.DoesNotContain(results.Results, x => x.Resource.ResourceTypeName == "Observation" && x.Resource.ResourceId == "smart-leak-shared-focus-obs");
        }

        [Fact]
        public async Task GivenPractitionerScopeReadAll_WhenEncounterMemberViaParticipantEquivalent_ThenEncounterAndInCompartmentSubjectAreReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            SkipIfSmartCompartmentEnforcementNotSupported();

            // Arrange ─ caller is user-scoped to Practitioner/smart-practitioner-A.
            // The Practitioner compartment maps Encounter via `practitioner` (Encounter-practitioner), which is
            // resolve()-based and never materialized; membership must resolve through the Encounter-participant
            // equivalent. smart-encounter-A1 has participant.individual = Practitioner A, and its subject
            // (smart-patient-A) is also in the practitioner's compartment via general-practitioner.
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-encounter-A1"));
            query.Add(new Tuple<string, string>("_include", "Encounter:subject"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "user");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-practitioner-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Practitioner";

            // Act
            var results = await _searchService.Value.SearchAsync("Encounter", query, CancellationToken.None);

            // Assert ─ the Encounter is discoverable through the participant equivalent, and the include of its
            // in-compartment subject is returned.
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Encounter" && x.Resource.ResourceId == "smart-encounter-A1");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Patient" && x.Resource.ResourceId == "smart-patient-A");
        }

        private async Task<(CompartmentDefinitionManager CompartmentDefinitionManager, IReadOnlyDictionary<string, IReadOnlyCollection<SearchParameterInfo>> Membership)> ResolveMaterializedMembershipAsync(string compartmentType)
        {
            var compartmentDefinitionManager = new CompartmentDefinitionManager(ModelInfoProvider.Instance);
            await compartmentDefinitionManager.StartAsync(CancellationToken.None);
            var rewriter = new SqlCompartmentSearchRewriter(
                new Lazy<ICompartmentDefinitionManager>(() => compartmentDefinitionManager),
                new Lazy<ISearchParameterDefinitionManager>(() => _fixture.SearchParameterDefinitionManager));

            IReadOnlyDictionary<string, IReadOnlyCollection<SearchParameterInfo>> membership =
                rewriter.GetMaterializedCompartmentSearchParameters(compartmentType, filteredResourceTypes: null);

            return (compartmentDefinitionManager, membership);
        }

        private void AssertMaterializedMembershipCoversResolvableTypes(
            CompartmentDefinitionManager compartmentDefinitionManager,
            IReadOnlyDictionary<string, IReadOnlyCollection<SearchParameterInfo>> membership,
            Microsoft.Health.Fhir.ValueSets.CompartmentType compartmentType)
        {
            Assert.True(compartmentDefinitionManager.TryGetResourceTypes(compartmentType, out HashSet<string> compartmentResourceTypes));

            var uncoveredResourceTypes = new List<string>();
            foreach (string resourceType in compartmentResourceTypes)
            {
                if (!compartmentDefinitionManager.TryGetSearchParams(resourceType, compartmentType, out HashSet<string> parameterCodes))
                {
                    continue;
                }

                bool hasResolvableReferenceParameter = parameterCodes.Any(code =>
                    _fixture.SearchParameterDefinitionManager.TryGetSearchParameter(resourceType, code, out SearchParameterInfo parameter)
                    && parameter.Type == Microsoft.Health.Fhir.ValueSets.SearchParamType.Reference
                    && parameter.IsSupported);

                if (hasResolvableReferenceParameter && !membership.ContainsKey(resourceType))
                {
                    uncoveredResourceTypes.Add(resourceType);
                }
            }

            Assert.True(uncoveredResourceTypes.Count == 0, $"{compartmentType} compartment resource types silently dropped from SMART membership: {string.Join(", ", uncoveredResourceTypes)}");
        }

        [Fact]
        public async Task GivenScopesWithReadForObservation_WhenChainedSearchWithPatientName_ThrowsInvalidSearchException()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Query the Observation resources where they refer to Patients with the name "SMARTGivenName1"
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("subject:Patient.name", "SMARTGivenName1"));

            var scopeRestriction = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            await Assert.ThrowsAsync<InvalidSearchOperationException>(() =>
                _searchService.Value.SearchAsync("Observation", query, CancellationToken.None));
        }

        [Fact]
        public async Task GivenScopesWithReadForObservationAndPatient_WhenChainedSearchWithPatientName_ThenObservationResourceReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Query the Observation resources where they refer to Patients with the name "SMARTGivenName1"
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("subject:Patient.name", "SMARTGivenName1"));

            var scopeRestriction = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var result = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            Assert.Collection(
                result.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r2 => Assert.Equal("smart-observation-A2", r2.Resource.ResourceId));
        }

        [Fact]
        public async Task GivenScopesWithReadForPatient_WhenRevChainedSearchWithObservationCode_ThrowsInvalidSearchException()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Query Patient resources where there are Observations referring to the Patient, which have the code "4548-4"
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_has:Observation:subject:code", "4548-4"));

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            await Assert.ThrowsAsync<InvalidSearchOperationException>(
                () => _searchService.Value.SearchAsync("Patient", query, CancellationToken.None));
        }

        [Fact]
        public async Task GivenScopesWithReadForPatient_WhenRevChainedSearchWithObservationPatientCode_ThrowsInvalidSearchException()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Query Patient resources where there are Observations referring to the Patient, which have the code "4548-4"
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_has:Observation:patient:code", "4548-4"));

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            await Assert.ThrowsAsync<InvalidSearchOperationException>(() =>
                _searchService.Value.SearchAsync("Patient", query, CancellationToken.None));
        }

        [Fact]
        public async Task GivenScopesWithReadForAllResources_WhenRevChainedSearchWithObservationCode_PatientResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Query Patient resources where there are Observations referring to the Patient, which have the code "4548-4"
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_has:Observation:subject:code", "4548-4"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            Assert.Collection(
                results.Results,
                r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));
        }

        [Fact]
        public async Task GivenScopesWithReadForPatient_WhenObservationRequested_NoResultsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            Assert.Empty(results.Results);
        }

        [Fact]
        public async Task GivenFhirUserClaimPatient_WhenPatientInOtherCompartmentRequestedUsingSearch_NoResultsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-patient-B"));

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            Assert.Empty(results.Results);
        }

        [Fact]
        public async Task GivenFhirUserClaimPatient_WhenPatientInOtherCompartmentRequested_NoResultsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            await Assert.ThrowsAsync<ResourceNotFoundException>(() => _fixture.GetResourceHandler.HandleAsync(new GetResourceRequest(new ResourceKey("Patient", "smart-patient-B"), bundleResourceContext: null), CancellationToken.None));
        }

        [Fact]
        public async Task GivenFhirUserClaimPatient_WhenPatientInSameCompartmentRequested_ResourceIsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-patient-A"));

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            Assert.Collection(
                results.Results,
                r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));
        }

        [Fact]
        public async Task GivenFhirUserClaimPractitioner_WhenPatientInSameCompartmentRequested_ResourceIsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-patient-A"));

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "user");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-practitioner-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Practitioner";

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            Assert.Collection(
                results.Results,
                r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));
        }

        [Fact]
        public async Task GivenFhirUserClaimPractitioner_WhenPatientInOtherCompartmentRequested_NoResourceIsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", "smart-patient-C"));

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "user");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-practitioner-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Practitioner";

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            Assert.Empty(results.Results);
        }

        [Fact]
        public async Task GivenFhirUserClaimPractitioner_WhenCareTeamIsRequested_OnlyCareTeamResourcesInTheSameCompartmentReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.CareTeam, Core.Features.Security.DataActions.Read, "user");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-practitioner-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Practitioner";

            var results = await _searchService.Value.SearchAsync("CareTeam", query, CancellationToken.None);

            Assert.Collection(
                            results.Results,
                            r => Assert.True(r.Resource.ResourceId == "smart-careteam-1"));
        }

        [Fact]
        public async Task GivenFhirUserClaimPractitioner_WhenAllResourcesRequested_ResourcesInTheSameComparementAndUniversalResourcesAlsoReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "100"));

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "user");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-practitioner-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Practitioner";

            var results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);

            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Observation);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Patient);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.CareTeam);
            /* As per g10 standards, Resources Organization, Medication, Location and Practitioner are returned from outside of compartment.
            */
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Organization);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Medication);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Location);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Practitioner);

            Assert.Contains(
                           results.Results,
                           r => r.Resource.ResourceId == "smart-careteam-1");

            Assert.Contains(
                           results.Results,
                           r => r.Resource.ResourceId == "smart-organization-A1");

            Assert.Contains(
                           results.Results,
                           r => r.Resource.ResourceId == "smart-patient-B");

            Assert.Contains(
                           results.Results,
                           r => r.Resource.ResourceId == "smart-practitioner-A");

            Assert.Contains(
                           results.Results,
                           r => r.Resource.ResourceId == "smart-practitioner-B");

            /*This is true because we are returning universal Organization resources even when they are not part of compartment of requested Practitioner.*/
            Assert.Contains(
                           results.Results,
                           r => r.Resource.ResourceId == "smart-organization-B1");

            /*This is true because smart-patient-C doesnt belong to the same compartment requested and not part of universal resources that should be returned.*/
            Assert.DoesNotContain(
                           results.Results,
                           r => r.Resource.ResourceId == "smart-patient-C");
        }

        [Fact]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenFhirUserClaimPatient_WhenAllResourcesRequested_UniversalResourcesAlsoReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "100"));

            var scopeRestriction = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);

            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Medication);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Location);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Practitioner);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Device);

            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");

            Assert.Contains(
                results.Results,
                r => r.Resource.ResourceTypeName == KnownResourceTypes.Immunization &&
                    r.Resource.ResourceId == "smart-immunization-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-device-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-device-B1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-device-C1");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-patient-B");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-patient-C");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-patient-D");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-device-B2");

            // This test is SqlServer-only (see the DataStore.SqlServer fixture attribute above). The expected
            // count is the full set of resources a patient-scoped caller may see for smart-patient-A:
            //  - 20 Patient compartment members, every one of which references Patient/smart-patient-A.
            //  - 24 shared/conditional resources: 1 Location, 1 Medication, 7 Organization, 3 Practitioner and
            //    12 Device. The Device restriction (default on) admits only the 9 unassigned devices, the two
            //    other unassigned devices (smart-device-B1, smart-device-C1) and smart-patient-A's own
            //    smart-device-A1 - smart-device-B2 and smart-leak-parent-device stay out of the compartment.
            // Immunization is part of the 20: its Patient compartment parameter is the combined
            // clinical-patient parameter, whose FHIRPath contains resolve()-filtered branches. The fixture
            // indexes with the same resolve() support as the production server (see SmartSearchSharedFixture),
            // so clinical-patient is materialized and the Immunization is correctly in compartment.
            Assert.Equal(44, results.Results.Count());
        }

        [Fact]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenFhirUserClaimPatient_WhenDevicesRequested_ThenOnlyOwnAndUnassignedDevicesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "100"));

            var scopeRestriction = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Device", query, CancellationToken.None);

            // Device assigned to this patient: visible.
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-device-A1");

            // Device with no patient reference: visible (universal).
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-device-B1");

            // Device assigned to a different patient: hidden.
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-device-B2");
        }

#if R4 || R4B
        [Theory]
        [InlineData("system", "smart-patient-B")]
        [InlineData("type", "smart-patient-B")]
        [InlineData("instance", "smart-patient-B")]
        [InlineData("system", "smart-patient-A")]
        [InlineData("type", "smart-patient-A")]
        [InlineData("instance", "smart-patient-A")]
        [InlineData("system", null)]
        [InlineData("type", null)]
        [InlineData("instance", null)]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenVersionedDevice_WhenPatientRequestsHistory_ThenMissingHistoricalIndicesDoNotAuthorizeAccess(string historyLevel, string currentPatient)
        {
            // Arrange
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var device = new Device
            {
                Id = Guid.NewGuid().ToString("N"),
                Patient = new ResourceReference("Patient/smart-patient-B"),
                Status = Device.FHIRDeviceStatus.Active,
            };
            string resourceType = historyLevel == "system" ? null : KnownResourceTypes.Device;
            string resourceId = historyLevel == "instance" ? device.Id : null;

            Task<SearchResult> HistoryAsync() => _searchService.Value.SearchHistoryAsync(
                resourceType, resourceId, null, null, null, 1000, null, null, null, CancellationToken.None);

            try
            {
                var previous = await _smartFixture.UpsertResource(device);
                device.Status = Device.FHIRDeviceStatus.Inactive;
                device.Patient = currentPatient == null ? null : new ResourceReference($"Patient/{currentPatient}");
                var current = await _smartFixture.UpsertResource(device);

                _contextAccessor.RequestContext = new FhirRequestContext(
                    "GET",
                    "https://localhost/Device/_history",
                    "https://localhost/",
                    Guid.NewGuid().ToString(),
                    new HeaderDictionary(),
                    new HeaderDictionary());
                var unrestricted = await HistoryAsync();
                Assert.Equal(2, unrestricted.Results.Count(r => r.Resource.ResourceId == device.Id));

                ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>
                {
                    new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "patient"),
                });
                _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
                _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";
                bool currentVisible = currentPatient != "smart-patient-B";
                var query = new List<Tuple<string, string>> { Tuple.Create("_id", device.Id) };
                var search = await _searchService.Value.SearchAsync(KnownResourceTypes.Device, query, CancellationToken.None);
                Assert.Equal(currentVisible ? 1 : 0, search.Results.Count());
                if (!currentVisible)
                {
                    await Assert.ThrowsAsync<ResourceNotFoundException>(() => _fixture.GetResourceHandler.HandleAsync(
                        new GetResourceRequest(new ResourceKey(KnownResourceTypes.Device, device.Id), bundleResourceContext: null), CancellationToken.None));
                }

                // Act
                var history = await HistoryAsync();

                // Assert
                Assert.DoesNotContain(history.Results, r => r.Resource.ResourceId == device.Id && r.Resource.Version == previous.Wrapper.Version);
                Assert.Equal(
                    currentVisible ? new[] { current.Wrapper.Version } : Array.Empty<string>(),
                    history.Results.Where(r => r.Resource.ResourceId == device.Id).Select(r => r.Resource.Version).ToArray());
            }
            finally
            {
                await _fixture.DataStore.HardDeleteAsync(new ResourceKey(KnownResourceTypes.Device, device.Id), keepCurrentVersion: false, allowPartialSuccess: false, CancellationToken.None);
            }
        }
#endif

        [Fact]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenFhirUserClaimPatient_WhenIncludingDevicePatient_ThenOtherPatientDemographicsAreNotLeaked()
        {
            // Security regression guard for the reported Device compartment bypass. The attack was:
            // GET /Device?_include=Device:patient with a Patient A SMART token. Because a Device assigned
            // to Patient B (smart-device-B2) leaked into the Device match set, _include=Device:patient
            // followed its Device.patient reference and amplified the leak to Patient B's demographics.
            // With the restriction, smart-device-B2 is excluded from the match set, so its patient
            // reference is never followed and Patient B is never included.
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>()
            {
                new Tuple<string, string>("_include", "Device:patient"),
                new Tuple<string, string>("_count", "100"),
            };

            var results = await _searchService.Value.SearchAsync("Device", query, CancellationToken.None);

            // Device assigned to this patient: still a match, and its patient reference resolves to
            // the compartment patient.
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-device-A1" && r.Resource.ResourceTypeName == KnownResourceTypes.Device);

            // Device with no patient reference: still a match (universal), nothing to include.
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-device-B1" && r.Resource.ResourceTypeName == KnownResourceTypes.Device);

            // Device assigned to a different patient must never be a match, so it can never be used to
            // pivot into another patient's data through _include.
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-device-B2");

            // The compartment patient may be included via the own device's patient reference.
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A" && r.Resource.ResourceTypeName == KnownResourceTypes.Patient);

            // The other patient's demographics must NOT leak in through _include=Device:patient.
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-patient-B");
        }

        [Fact]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenFhirUserClaimPractitioner_WhenDevicesRequested_ThenOnlyUnassignedDevicesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "100"));

            var scopeRestriction = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "user");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-practitioner-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Practitioner";

            var results = await _searchService.Value.SearchAsync("Device", query, CancellationToken.None);

            // Devices with no patient reference remain visible in any compartment.
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-device-B1");

            // Devices assigned to any patient are hidden in non-Patient compartments.
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-device-A1");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-device-B2");
        }

#if R4 || R4B
        // Device.patient exists only in STU3/R4/R4B (removed in R5), and the SMART Device restriction is exercised
        // here on R4/R4B only, so this test and its helpers are compiled for those versions only.
        [Fact]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenDevicePatientSearchParameterIsNotEnabled_WhenPatientSearchesDevices_ThenNoDeviceIsVisible()
        {
            // Drives stored Devices through the Device.patient status lifecycle and exercises the formal compartment
            // leg and the conditional Device rules together. Device has no membership parameter in the Patient
            // compartment definition, so the conditional rules are its only route into the compartment; once
            // Device.patient is not searchable they fail closed and no Device is visible. Supported is the
            // important case: the parameter is still IsSupported (indexed, and resolved by the formal compartment
            // leg) but its index is incomplete.
            const string unindexedDeviceId = "smart-device-B3-unindexed";

            Assert.True(_fixture.SearchParameterDefinitionManager.TryGetSearchParameter(KnownResourceTypes.Device, "patient", out SearchParameterInfo devicePatient));
            (bool isSearchable, bool isSupported, SearchParameterStatus status) original =
                (devicePatient.IsSearchable, devicePatient.IsSupported, devicePatient.SearchParameterStatus);

            try
            {
                // A Device assigned to Patient B, written while Device.patient is not indexed, has no index row:
                // it is exactly the Device that would be mistaken for an unassigned one.
                SetSearchParameterStatus(devicePatient, SearchParameterStatus.Disabled);
                await _smartFixture.UpsertResource(new Device
                {
                    Id = unindexedDeviceId,
                    Patient = new ResourceReference("Patient/smart-patient-B"),
                });

                foreach (SearchParameterStatus notEnabled in new[]
                {
                    SearchParameterStatus.Supported,
                    SearchParameterStatus.PendingDisable,
                    SearchParameterStatus.Disabled,
                    SearchParameterStatus.PendingDelete,
                })
                {
                    SetSearchParameterStatus(devicePatient, notEnabled);

                    SearchResult results = await SearchDevicesAsPatientAAsync();

                    Assert.True(results.Results.Count() == 0, $"Expected no Device while Device.patient is {notEnabled}, got: {string.Join(", ", results.Results.Select(r => r.Resource.ResourceId))}");
                }

                // Control: once the (still incomplete) index is trusted as Enabled — as an instance that has not yet
                // observed a status change would — the unindexed Device assigned to Patient B is indistinguishable
                // from an unassigned one. This proves the assertions above are not vacuous.
                SetSearchParameterStatus(devicePatient, SearchParameterStatus.Enabled);

                SearchResult trustedResults = await SearchDevicesAsPatientAAsync();

                Assert.Contains(trustedResults.Results, r => r.Resource.ResourceId == "smart-device-A1");
                Assert.Contains(trustedResults.Results, r => r.Resource.ResourceId == "smart-device-B1");
                Assert.DoesNotContain(trustedResults.Results, r => r.Resource.ResourceId == "smart-device-B2");
                Assert.Contains(trustedResults.Results, r => r.Resource.ResourceId == unindexedDeviceId);
            }
            finally
            {
                devicePatient.IsSearchable = original.isSearchable;
                devicePatient.IsSupported = original.isSupported;
                devicePatient.SearchParameterStatus = original.status;

                await _fixture.DataStore.HardDeleteAsync(new ResourceKey(KnownResourceTypes.Device, unindexedDeviceId), keepCurrentVersion: false, allowPartialSuccess: false, CancellationToken.None);
            }
        }

        private static void SetSearchParameterStatus(SearchParameterInfo parameter, SearchParameterStatus status)
        {
            // Mirrors SearchParameterStatusManager.EvaluateSearchParamStatus.
            parameter.SearchParameterStatus = status;
            parameter.IsSearchable = status == SearchParameterStatus.Enabled;
            parameter.IsSupported = status == SearchParameterStatus.Enabled || status == SearchParameterStatus.Supported;
        }

        private async Task<SearchResult> SearchDevicesAsPatientAAsync()
        {
            var scopeRestriction = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            return await _searchService.Value.SearchAsync(
                KnownResourceTypes.Device,
                new List<Tuple<string, string>> { new Tuple<string, string>("_count", "100") },
                CancellationToken.None);
        }
#endif

        [Fact]
        public async Task GivenFhirUserClaimPatient_WhenRevIncludingAllResourcesAndADeviceReferencesThePatient_ThenTheAssignedDeviceIsRevIncluded()
        {
            // Regression guard for the SMART Device restriction interacting with _revinclude.
            // A Device assigned to the compartment patient must still surface as a rev-included
            // resource (leg A must ADMIT it, not filter it out), while a Device assigned to a
            // different patient must never appear.
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>()
            {
                new Tuple<string, string>("_revinclude", "*:*"),
                new Tuple<string, string>("_id", "smart-patient-A"),
                new Tuple<string, string>("_count", "100"),
            };

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // The compartment patient is the match result.
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A" && r.Resource.ResourceTypeName == KnownResourceTypes.Patient);

            // A Device assigned to this patient references the patient, so it must be rev-included
            // and must not be dropped by the Device restriction.
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-device-A1" && r.Resource.ResourceTypeName == KnownResourceTypes.Device);

            // A Device assigned to a different patient must never leak in.
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-device-B2");
        }

        [Fact]
        public async Task GivenFhirUserClaimPatient_WhenSearchingDevicesWithPatientMissingModifier_ThenOnlyUnassignedDevicesReturned()
        {
            // Regression guard for the :missing modifier coexisting with the Device restriction. A real
            // patient:missing=true expression is rewritten by MissingSearchParamVisitor into a NotExists table
            // expression, while the SMART compartment union in the same query contains the look-alike
            // NotReferencingExpression (leg B). The visitor's Scout must NOT mistake leg B for a :missing
            // expression and corrupt the compartment union - if it did, results would be wrong or the query
            // would fail to generate.
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("patient:missing", "true"));
            query.Add(new Tuple<string, string>("_count", "100"));

            var results = await _searchService.Value.SearchAsync("Device", query, CancellationToken.None);

            // Unassigned device: no patient reference, so it matches patient:missing=true and passes leg B.
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-device-B1");

            // Device assigned to this patient: has a patient reference, so patient:missing=true excludes it.
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-device-A1");

            // Device assigned to a different patient: excluded by both the modifier and the restriction.
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-device-B2");

            // Every returned Device must have no patient reference (modifier honored across the union).
            Assert.All(results.Results, r => Assert.Equal(KnownResourceTypes.Device, r.Resource.ResourceTypeName));
        }

        [Fact]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenSmartV2GranularDeviceScopeWithSearchParameter_WhenSearchingDevices_ThenOnlyOwnAndUnassignedDevicesReturned()
        {
            // Exercises the SMART v2 granular-scope union path (AppendSmartNewSetOfUnionAllTableExpressions)
            // coexisting with the Device restriction legs in the compartment union. The granular scope permits
            // all three seed devices by identifier, so smart-device-B2 being hidden is attributable solely to
            // the Device restriction (not the scope filter) - and both leg A (own device) and leg B (unassigned
            // device) must still return their devices while the smart v2 scope union is joined into the query.
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction = new ScopeRestriction(
                "Device",
                Core.Features.Security.DataActions.Search,
                "patient",
                CreateSearchParams(("identifier", "http://goodcare.org/devices/id|345677,http://goodcare.org/devices/id|345675,http://goodcare.org/devices/id|345678")));

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "100"));

            var results = await _searchService.Value.SearchAsync("Device", query, CancellationToken.None);

            // Device assigned to this patient: visible (leg A) and permitted by the scope.
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-device-A1");

            // Device with no patient reference: visible (leg B) and permitted by the scope.
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-device-B1");

            // Device assigned to a different patient: hidden by the restriction even though the scope permits it.
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-device-B2");
        }

        [Fact]
        public async Task GivenSmartV2GranularPatientScopeOnName_WhenSearchingWithAddressMissingModifier_ThenModifierAndScopeAreBothHonored()
        {
            // Generic double-check: a :missing modifier on one optional property (address, which
            // smart-patient-A lacks) combined with a SMART v2 granular scope on a DIFFERENT property
            // (name). This exercises MissingSearchParamVisitor (address:missing -> NotExists) coexisting
            // with the smart v2 scope union (AppendSmartNewSetOfUnionAllTableExpressions) and the
            // compartment union - all ANDed together - independent of the Device restriction.
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction = new ScopeRestriction(
                "Patient",
                Core.Features.Security.DataActions.Search,
                "patient",
                CreateSearchParams(("name", "SMARTGivenName1")));

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // smart-patient-A has no address, so address:missing=true matches, and its name matches the scope.
            var missingTrueQuery = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("address:missing", "true"),
            };
            var missingTrueResults = await _searchService.Value.SearchAsync("Patient", missingTrueQuery, CancellationToken.None);
            Assert.Contains(missingTrueResults.Results, r => r.Resource.ResourceId == "smart-patient-A");

            // Inverse: address:missing=false must not match smart-patient-A (it has no address).
            var missingFalseQuery = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("address:missing", "false"),
            };
            var missingFalseResults = await _searchService.Value.SearchAsync("Patient", missingFalseQuery, CancellationToken.None);
            Assert.DoesNotContain(missingFalseResults.Results, r => r.Resource.ResourceId == "smart-patient-A");
        }

        [Fact]
        public async Task GivenFhirUserClaimPatient_WhenAllPractitionersRequested_PractitionersReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "100"));

            var scopeRestriction = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Practitioner", query, CancellationToken.None);

            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Practitioner);
            Assert.Equal(3, results.Results.Count());
        }

        [Fact]
        public async Task GivenFhirUserClaimSystem_WhenAllResourcesRequested_ThenAllResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "1000"));

            var scopeRestriction = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "system");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = null;
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = null;

            var results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);

            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Medication);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Location);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Practitioner);
            Assert.True(results.Results.Count() > 89);
        }

        [Fact]
        public async Task GivenReadScopeOnAllResourcesInACompartment_OnSystemLevelWithPreviouslyUpdatedResources_ReturnsResourcesInThePatientCompartment()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Test data - Create more than 10 universal resources or compartment resources which have lower resource type id and update them to create historical versions
            // Also create a patient compartment with some other resources, when runing the search, we should get back the compartment resources
            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-D";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync(null, null, CancellationToken.None);

            Assert.NotEmpty(results.Results);
        }

        [Fact]
        public async Task GivenPatientAccessControlContext_WhenSearchingOwnCompartment_ThenResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Patient smart-patient-A searching their own compartment
            var query = new List<Tuple<string, string>>();

            var scopeRestrictionPatient = new ScopeRestriction(KnownResourceTypes.Patient, Core.Features.Security.DataActions.Read, "patient");
            var scopeRestrictionObservation = new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestrictionPatient, scopeRestrictionObservation });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search the patient's own compartment
            var results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // all resource types
                query,
                CancellationToken.None);

            // Should return resources from smart-patient-A compartment
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == "Observation" && r.Resource.ResourceId.Contains("smart-observation-A"));
        }

        [Fact]
        public async Task GivenPatientAccessControlContext_WhenSearchingOtherPatientCompartment_ThenNoResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Patient smart-patient-A trying to search smart-patient-B's compartment
            var query = new List<Tuple<string, string>>();

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.Patient, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Try to search smart-patient-B's compartment (should be restricted)
            var results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-B",
                null, // all resource types
                query,
                CancellationToken.None);

            // Should return no resources due to compartment restrictions
            Assert.Empty(results.Results);
        }

        [Fact]
        public async Task GivenPractitionerAccessControlContext_WhenSearchingPatientInTheirCompartment_ThenResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Practitioner smart-practitioner-A searching patient compartment within their care
            var query = new List<Tuple<string, string>>();

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.Patient, Core.Features.Security.DataActions.Read, "user");
            var scopeRestriction2 = new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Read, "user");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-practitioner-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Practitioner";

            // Search patient compartment that should be accessible to this practitioner
            var results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // all resource types
                query,
                CancellationToken.None);

            // Should return resources from smart-patient-A compartment since practitioner has access
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
        }

        [Fact]
        public async Task GivenPractitionerAccessControlContext_WhenSearchingPatientNotInTheirCompartment_ThenNoResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Practitioner smart-practitioner-A trying to search patient compartment outside their care
            var query = new List<Tuple<string, string>>() { new Tuple<string, string>("_count", "100") };

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.Read, "user");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-practitioner-C";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Practitioner";

            // Try to search patient compartment that should NOT be accessible to this practitioner
            var results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-B",
                null, // all resource types
                query,
                CancellationToken.None);

            // Should return no resources due to compartment restrictions
            Assert.Empty(results.Results);
        }

        [Fact]
        public async Task GivenPatientAccessControlContext_WhenSearchingSpecificResourceTypeInOwnCompartment_ThenResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Patient smart-patient-A searching for Observations in their own compartment
            var query = new List<Tuple<string, string>>();

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.Observation, Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Observations in the patient's own compartment
            var results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                query,
                CancellationToken.None);

            // Should return only Observation resources from smart-patient-A compartment
            Assert.NotEmpty(results.Results);
            Assert.All(results.Results, r => Assert.Equal("Observation", r.Resource.ResourceTypeName));
            Assert.Contains(results.Results, r => r.Resource.ResourceId.Contains("smart-observation-A"));
        }

        [Fact]
        public async Task GivenPractitionerAccessControlContext_WhenSearchingOwnPractitionerCompartment_ThenResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Practitioner searching their own practitioner compartment
            var query = new List<Tuple<string, string>>();

            var scopeRestriction = new ScopeRestriction(KnownResourceTypes.Practitioner, Core.Features.Security.DataActions.Read, "user");
            var scopeRestriction2 = new ScopeRestriction(KnownResourceTypes.CareTeam, Core.Features.Security.DataActions.Read, "user");
            var scopeRestriction3 = new ScopeRestriction(KnownResourceTypes.Patient, Core.Features.Security.DataActions.Read, "user");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction, scopeRestriction2, scopeRestriction3 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-practitioner-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Practitioner";

            // Search the practitioner's own compartment
            var results = await _searchService.Value.SearchCompartmentAsync(
                "Practitioner",
                "smart-practitioner-A",
                null, // all resource types
                query,
                CancellationToken.None);

            // Should return resources from smart-practitioner-A compartment
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == "CareTeam");
        }

        [Fact]
        public async Task GivenReadScopeOnAllResourcesInACompartment_OnRevincludeWithWildCardRequest_ReturnsAllResourcesThatReferenceThePatientInCompartment()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction("all", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-D";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>() { new Tuple<string, string>("_revinclude", "*:*"), new Tuple<string, string>("_id", "smart-patient-D") };
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Encounter);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Observation);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Patient);
        }

        [Fact]
        public async Task GivenReadScopeOnOnlyEncountersInACompartment_OnRevincludeWithWildCardRequest_ReturnsOnlyEncountersThatReferenceThePatientInCompartment()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");
            var scopeRestriction2 = new ScopeRestriction("Encounter", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-D";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>() { new Tuple<string, string>("_revinclude", "*"), new Tuple<string, string>("_id", "smart-patient-D") };
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Encounter);
            Assert.Contains(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Patient);
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == KnownResourceTypes.Observation);
        }

        private static string CreateSmartV2TestResourceId(string scenario)
        {
            return $"smart-v2-{scenario}-{Guid.NewGuid():N}";
        }

        // SMART compartment enforcement for _include/_revinclude, chained and _has searches (candidate authorization)
        // is implemented in the SQL data provider only. Cosmos DB resolves includes by direct id lookups with no compartment predicate
        // (and does not support iterative includes or the $includes operation), so the leak is NOT fixed there.
        // Cosmos DB is deprecated and out of scope for this fix — see
        // docs/arch/adr-2607-smart-include-compartment-scoping.md. A follow-up is required if Cosmos SMART
        // includes, chains or _has ever need the same guarantee.
        private void SkipIfSmartCompartmentEnforcementNotSupported()
        {
            Assert.SkipWhen(
                !string.Equals(_fixture.FhirRuntimeConfiguration.DataStore, KnownDataStores.SqlServer, StringComparison.OrdinalIgnoreCase),
                "SMART include/revinclude/chain/_has compartment enforcement is implemented in the SQL data provider only (Cosmos DB is deprecated; see ADR-2607).");
        }

        private void ConfigureFhirRequestContext(
            RequestContextAccessor<IFhirRequestContext> contextAccessor,
            ICollection<ScopeRestriction> scopes,
            bool applyFineGrainedAccessControlWithSearchParameters = false)
        {
            var accessControlContext = new AccessControlContext()
            {
                ApplyFineGrainedAccessControl = true,
                ApplyFineGrainedAccessControlWithSearchParameters = applyFineGrainedAccessControlWithSearchParameters,
            };

            foreach (var scope in scopes)
            {
                accessControlContext.AllowedResourceActions.Add(scope);
            }

            var fhirRequestContext = Substitute.For<IFhirRequestContext>();
            fhirRequestContext.AccessControlContext.Returns(accessControlContext);

            contextAccessor.RequestContext.Returns(fhirRequestContext);
        }

        // SMART v2 Granular Scope Tests

        [Theory]
        [InlineData("http://loinc.org|4548-4", "final", "male", true)]
        [InlineData("http://snomed.info/sct|429858000", "registered", "male", true)]
        [InlineData("http://loinc.org|4548-4", "registered", "male", false)]
        [InlineData("http://loinc.org|4548-4", "final", "female", false)]
        public async Task GivenSmartV2GranularScopesOnBothSides_WhenRevChainedSearchFromPatient_ThenBothScopeFiltersAreAppliedToTheSameRecords(
            string reportCode,
            string reportStatus,
            string patientGender,
            bool patientExpected)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scopes = patient/Patient.s?gender={patientGender} patient/DiagnosticReport.s?status={reportStatus}
            // The fixture has smart-diagnosticreport-A1 (final, LOINC) and smart-diagnosticreport-A2 (registered, SNOMED), so
            // LOINC with registered is satisfied only by two different reports and must not match.
            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("gender", patientGender)));
            var scopeRestriction2 = new ScopeRestriction("DiagnosticReport", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("status", reportStatus)));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>
            {
                new Tuple<string, string>("_has:DiagnosticReport:subject:code", reportCode),
            };

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            if (patientExpected)
            {
                Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));
            }
            else
            {
                Assert.Empty(results.Results);
            }
        }

        [Theory]
        [InlineData("subject:Patient.name", "SMARTGivenName1", "http://loinc.org|4548-4", "male", "smart-observation-A1")]
        [InlineData("subject:Patient.name", "SMARTGivenName1", "http://loinc.org|4548-4", "female", "")]
        [InlineData("subject:Patient.name", "SMARTGivenName1", "http://loinc.org|0000-0", "male", "")]
        [InlineData("subject:Patient.name", "NoSuchGivenName", "http://loinc.org|4548-4", "male", "")]
        [InlineData("subject:Patient._id", "smart-patient-A", "http://loinc.org|4548-4", "male", "smart-observation-A1")]
        [InlineData("subject:Patient._id", "smart-patient-A", "http://loinc.org|4548-4", "female", "")]
        [InlineData("subject:Patient._id", "smart-patient-A", "http://loinc.org|0000-0", "male", "")]
        [InlineData("subject:Patient._id", "smart-patient-does-not-exist", "http://loinc.org|4548-4", "male", "")]
        public async Task GivenSmartV2GranularScopesOnBothSides_WhenChainedSearchFromObservation_ThenBothScopeFiltersAreApplied(
            string chainParameter,
            string chainValue,
            string observationCode,
            string patientGender,
            string expectedObservationIds)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scopes = patient/Observation.s?code={observationCode} patient/Patient.s?gender={patientGender}
            // Each control fails exactly one side: the far-side scope, the main-resource scope, or the chained query value.
            // _id is a resource-table predicate, so the chain target combines it with the search-parameter scope filter.
            var scopeRestriction1 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", observationCode)));
            var scopeRestriction2 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("gender", patientGender)));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>>
            {
                new Tuple<string, string>(chainParameter, chainValue),
            };

            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            Assert.Equal(
                expectedObservationIds.Split(',', StringSplitOptions.RemoveEmptyEntries),
                results.Results.Select(r => r.Resource.ResourceId).OrderBy(id => id, StringComparer.Ordinal));
        }

        [Fact]
        public async Task GivenSmartV2CreateScope_WhenCreatingPatient_ThenPatientIsCreated()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Create, "patient");
            var patientId = CreateSmartV2TestResourceId("create");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = patientId;
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var newPatient = new Patient
            {
                Id = patientId,
                Name = new List<HumanName> { new HumanName().WithGiven("TestCreate").AndFamily("SmartV2") },
            };

            var result = await _smartFixture.UpsertResource(newPatient);
            Assert.NotNull(result);
            Assert.Equal(patientId, result.Wrapper.ResourceId);
        }

        [Fact]
        public async Task GivenSmartV2ReadScope_WhenReadingPatient_ThenPatientIsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Read, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var result = await _fixture.GetResourceHandler.HandleAsync(
                new GetResourceRequest(new ResourceKey("Patient", "smart-patient-A"), bundleResourceContext: null),
                CancellationToken.None);

            Assert.NotNull(result.Resource);
            Assert.Equal("smart-patient-A", result.Resource.Id);
        }

        [Fact]
        public async Task GivenSmartV2SearchScope_WhenSearchingPatients_ThenPatientsAreReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "SMARTGivenName1"));

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            Assert.NotEmpty(results.Results);
            Assert.All(results.Results, r => Assert.Equal("Patient", r.Resource.ResourceTypeName));
        }

        [Fact]
        public async Task GivenSmartV2UpdateScope_WhenUpdatingPatient_ThenPatientIsUpdated()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Update, "patient");
            var patientId = CreateSmartV2TestResourceId("update");

            await _smartFixture.UpsertResource(new Patient
            {
                Id = patientId,
                Name = new List<HumanName> { new HumanName().WithGiven("InitialName").AndFamily("SmartV2") },
            });

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = patientId;
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Create an updated patient resource
            var updatedPatient = new Patient
            {
                Id = patientId,
                Name = new List<HumanName> { new HumanName().WithGiven("UpdatedName").AndFamily("Updated") },
            };

            var result = await _smartFixture.UpsertResource(updatedPatient);
            Assert.NotNull(result);
            Assert.Equal(patientId, result.Wrapper.ResourceId);
        }

        [Fact]
        public async Task GivenSmartV2SearchAndCreateScopes_WhenSearchingWithCreate_ThenBothPermissionsWork()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient");
            var scopeRestriction2 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Create, "patient");
            var patientId = CreateSmartV2TestResourceId("search-create");

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = patientId;
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Test search capability
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "SMARTGivenName1"));
            var searchResults = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            Assert.False(searchResults.SearchIssues.Any());

            // Test create capability
            var newPatient = new Patient
            {
                Id = patientId,
                Name = new List<HumanName> { new HumanName().WithGiven("SearchCreate").AndFamily("SmartV2") },
            };

            var createResult = await _smartFixture.UpsertResource(newPatient);
            Assert.NotNull(createResult);
        }

        [Fact]
        public async Task GivenSmartV2SearchAndUpdateScopes_WhenSearchingWithUpdate_ThenBothPermissionsWork()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient");
            var scopeRestriction2 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Update, "patient");
            var patientId = CreateSmartV2TestResourceId("search-update");

            await _smartFixture.UpsertResource(new Patient
            {
                Id = patientId,
                Name = new List<HumanName> { new HumanName().WithGiven("InitialSearchUpdate").AndFamily("SmartV2") },
            });

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 });
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = patientId;
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Test search capability
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_id", patientId));
            var searchResults = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(searchResults.Results);

            // Test update capability
            var updatedPatient = new Patient
            {
                Id = patientId,
                Name = new List<HumanName> { new HumanName().WithGiven("SearchUpdate").AndFamily("SmartV2") },
            };

            var updateResult = await _smartFixture.UpsertResource(updatedPatient);
            Assert.NotNull(updateResult);
            Assert.Equal(patientId, updateResult.Wrapper.ResourceId);
        }

        [Fact]
        [FhirStorageTestsFixtureArgumentSets(DataStore.SqlServer)]
        public async Task GivenSmartV2TagScopedObservationSearch_WhenRequestSuppliesSurrogateIdRange_ThenRequestIsRejectedAndUntaggedObservationIsNotReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Arrange ─ MSRC 154497: a token limited to Observations with a specific _tag must not be able to
            // reach the raw surrogate id range read, which ignores the scope's _tag predicate.
            const string tagSystem = "http://example.org/smart-range-scope";
            string tagCode = Guid.NewGuid().ToString("N");
            string taggedId = CreateSmartV2TestResourceId("range-tagged");
            string untaggedId = CreateSmartV2TestResourceId("range-untagged");

            await _smartFixture.UpsertResource(CreateRangeScopeObservation(taggedId, new Coding(tagSystem, tagCode)));
            await _smartFixture.UpsertResource(CreateRangeScopeObservation(untaggedId, tag: null));

            var scopeRestriction = new ScopeRestriction(
                KnownResourceTypes.Observation,
                Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search,
                "user",
                CreateSearchParams(("_tag", $"{tagSystem}|{tagCode}")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);

            var idQuery = new List<Tuple<string, string>>() { Tuple.Create("_id", $"{taggedId},{untaggedId}") };
            var rangeQuery = new List<Tuple<string, string>>(idQuery)
            {
                Tuple.Create(KnownQueryParameterNames.Type, KnownResourceTypes.Observation),
                Tuple.Create(KnownQueryParameterNames.StartSurrogateId, "0"),
                Tuple.Create(KnownQueryParameterNames.EndSurrogateId, long.MaxValue.ToString()),
            };

            // Act
            SearchResult scopedResults = await _searchService.Value.SearchAsync(KnownResourceTypes.Observation, idQuery, CancellationToken.None);
            InvalidSearchOperationException exception = await Assert.ThrowsAsync<InvalidSearchOperationException>(
                () => _searchService.Value.SearchAsync(KnownResourceTypes.Observation, rangeQuery, CancellationToken.None));

            // Assert
            Assert.Collection(scopedResults.Results, r => Assert.Equal(taggedId, r.Resource.ResourceId));
            Assert.Contains(KnownQueryParameterNames.StartSurrogateId, exception.Message, StringComparison.Ordinal);
        }

        private static Observation CreateRangeScopeObservation(string id, Coding tag)
        {
            var observation = new Observation
            {
                Id = id,
                Status = ObservationStatus.Final,
                Code = new CodeableConcept("http://loinc.org", "8867-4"),
                Value = new FhirString($"synthetic-{id}"),
                Meta = new Meta(),
            };

            if (tag != null)
            {
                observation.Meta.Tag.Add(tag);
            }

            return observation;
        }

        // SMART v2 Granular Scope with Search parameters Tests
        private static SearchParams CreateSearchParams(params (string key, string value)[] items)
        {
            var searchParams = new SearchParams();
            foreach (var item in items)
            {
                searchParams.Add(item.key, item.value);
            }

            return searchParams;
        }

        [Fact]
        public async Task GivenSmartV2PatientSearchForSpecificNameOnlyScope_WhenSearching_ThenResultsAreReturnAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * scopes = patient/Patient.s?name=SMARTGivenName1
             * Only patient with name=SMARTGivenName1 is allowed in the smart-patient-A compartment
             */
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("name", "SMARTGivenName1")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient resources - should return smart-patient-A as its name is SMARTGivenName1
            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));

            // Search for all resources - should return smart-patient-A as its name is SMARTGivenName1
            results = await _searchService.Value.SearchAsync(null, null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));

            // Search for all resources with type Patient, Observation, Practitioner - should return smart-patient-A as its name is SMARTGivenName1
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));

            // Search for all resources with type parameter as Observation and Practitioner - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient with type parameter as Observation and Practitioner
            // should return smart-patient-A as its name is SMARTGivenName1
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));

            // Search for Patient resources with gender male
            // should return smart-patient-A as its gender is male and name is SMARTGivenName1
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "male"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));

            // Search for Patient resources with gender female
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "female"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with name=NotSMARTGivenName1
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "NotSMARTGivenName1"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources - only patient/Patient.s?name=SMARTGivenName1 is allowed in the smart-patient-A compartment
            // should return nothing
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resource with code - only patient/Patient.s?name=SMARTGivenName1 is allowed in the smart-patient-A compartment
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://loinc.org|4548-4"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observations in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for  in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Patient", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);
        }

        [Fact]
        public async Task GivenSmartV2PatientSearchScopeWithSpecificNameAndGender_WhenSearching_ThenResultsAreReturnAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * scopes = patient/Patient.s?name=SMARTGivenName1&gender=male
             * Only Patient with name=SMARTGivenName1 and gender=male is allowed in the smart-patient-A compartment
             */
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("name", "SMARTGivenName1"), ("gender", "male")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient resources - should return smart-patient-A as its gender is male and name is SMARTGivenName1
            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Single(results.Results);
            Assert.Collection(results.Results, r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));

            // Search for all resources - should return smart-patient-A as its name is SMARTGivenName1
            results = await _searchService.Value.SearchAsync(null, null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));

            // Search for all resources - should return smart-patient-A as its name is SMARTGivenName1
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));

            // Search for all resources with type parameter as Observation and Practitioner - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient with type parameter as Observation and Practitioner - should return smart-patient-A as its name is SMARTGivenName1
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));

            // Search for Patient resources with gender male
            // should return smart-patient-A as its gender is male and name is SMARTGivenName1
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "male"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.True(r.Resource.ResourceId == "smart-patient-A"));

            // Search for Patient resources with gender female
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "female"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with name=NotSMARTGivenName1
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "NotSMARTGivenName1"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources
            // should return nothing
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resource with code - only patient/Patient.s?name=SMARTGivenName1 is allowed in the smart-patient-A compartment
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://loinc.org|4548-4"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observations in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for  in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Patient", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);
        }

        [Fact]
        public async Task GivenSmartV2WildcardReadByIdAndPatientSearchScopes_WhenSearchingAcrossResourceTypes_ThenOnlyPatientsAreReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var wildcardReadByIdScope = new ScopeRestriction(KnownResourceTypes.All, Core.Features.Security.DataActions.ReadById, "system");
            var patientSearchScope = new ScopeRestriction(KnownResourceTypes.Patient, Core.Features.Security.DataActions.Search, "system");
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { wildcardReadByIdScope, patientSearchScope });

            var query = new List<Tuple<string, string>>
            {
                new(KnownQueryParameterNames.Type, KnownResourceTypes.Observation),
            };

            var results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.Empty(results.Results);

            query = new List<Tuple<string, string>>
            {
                new(KnownQueryParameterNames.Type, $"{KnownResourceTypes.Patient},{KnownResourceTypes.Observation}"),
            };

            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.All(results.Results, result => Assert.Equal(KnownResourceTypes.Patient, result.Resource.ResourceTypeName));

            query = new List<Tuple<string, string>>
            {
                new(KnownQueryParameterNames.Id, "smart-observation-A1"),
            };

            results = await _searchService.Value.SearchAsync(
                KnownResourceTypes.Observation,
                query,
                CancellationToken.None,
                scopeDataActions: Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.ReadById);
            Assert.Collection(results.Results, result => Assert.Equal("smart-observation-A1", result.Resource.ResourceId));
        }

        [Fact]
        public async Task GivenSmartV2ObservationSearchScopeWithoutAndWithCodeAndStatusFilter_WhenSearching_ThenResultsAreReturnAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * scopes = patient/Observation.s patient/Observation.s?code=http://loinc.org|4548-4&status=final
             * Only Observations are allowed with no restrictions in the smart-patient-A compartment
             */
            var scopeRestriction1 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", null);
            var scopeRestriction2 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient resources - should return nothing
            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all resources - should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchAsync(null, null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for all resources with type Patient,Observation,Practitioner
            // should return Observation resources linked to smart-patient-A
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for all resources with type parameter as Observation and Practitioner
            // should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Observation for specific code
            // should return single Observation resource with matching code linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://loinc.org|4548-4"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.True(r.Resource.ResourceId == "smart-observation-A1"));

            // Search for all resources with type parameter Practitioner - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient with type parameter as Patient, Observation and Practitioner - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation with type parameter as Patient, Observation and Practitioner
            // should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 2);
            Assert.All(results.Results, r => Assert.Equal("Observation", r.Resource.ResourceTypeName));

            // Search for Patient resources with gender male - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "male"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with gender female - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "female"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with name=NotSMARTGivenName1 - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "NotSMARTGivenName1"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources - should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Observation resource with code - only patient/Patient.s?name=SMARTGivenName1 and gender male is allowed in the smart-patient-A compartment
            // should return Observation resource with matching code linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://snomed.info/sct|429858000"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.True(r.Resource.ResourceId == "smart-observation-A2"));

            // Search for Observations in the patient's own compartment - should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for  in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Patient", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all in the patient's own compartment - should return Observation smart-patient-A as its name is SMARTGivenName1
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));
        }

        [Fact]
        public async Task GivenSmartV2PatientAndObservationScopeWithCombinedFilters_WhenSearching_ThenResultsAreReturnAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * scopes = patient/patient.s patient/Observation.s?http://loinc.org|4548-4&status=final
             * Only Patients and Observations with code and status are allowed in the smart-patient-A compartment
             */
            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", null);
            var scopeRestriction2 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Observation resources - should return Observation resources linked to smart-patient-A with matching code and status and a patient smart-patient-A
            var results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Patient resources - should return only Patient resource smart-patient-A
            results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for all resources - should return Observation resources linked to smart-patient-A and a patient smart-patient-A
            results = await _searchService.Value.SearchAsync(null, null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 2);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");

            // Search for all resources with type Patient,Observation,Practitioner - should return Observation resources linked to smart-patient-A and patient smart-patient-A
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 2);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");

            // Search for all resources with type parameter as Observation and Practitioner - should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Observation with specific code
            // should return single Observation resource with matching code and status linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://loinc.org|4548-4"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Observation with specific code - should return no resource
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://snomed.info/sct|429858000"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all resources with type parameter Practitioner - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient with type parameter as Patient, Observation and Practitioner
            // should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Observation with type parameter as Patient, Observation and Practitioner
            // should return Observation resource with matching code and status linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Patient resources with gender male
            // should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "male"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Patient resources with gender female
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "female"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with name=NotSMARTGivenName1
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "NotSMARTGivenName1"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources
            // should return Observation resource linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Observations in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");

            // Search for  in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Patient", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
        }

        [Fact]
        public async Task GivenSmartV2PatientPractitionerAndObservationScopeWithFilters_WhenSearching_ThenResultsAreReturnAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * scopes = patient/patient.s patient/Practitioner.s?gender=male&name=practitionerA patient/Observation.s?http://loinc.org|4548-4&status=final
             * All patients and male Practitioners with name practitionerA and Observations with code and final status are allowed
             */
            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", null);
            var scopeRestriction2 = new ScopeRestriction("Practitioner", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("gender", "male"), ("name", "practitionerA")));
            var scopeRestriction3 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2, scopeRestriction3 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Observation resources - should return Observation resources linked to smart-patient-A with matching code and status and a patient smart-patient-A
            var results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Patient resources - should return only Patient resource smart-patient-A
            results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for all resources - should return Observation resources linked to smart-patient-A and a patient smart-patient-A
            results = await _searchService.Value.SearchAsync(null, null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 3);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");

            // Search for all resources with type Patient,Observation,Practitioner
            // should return Observation resources linked to smart-patient-A and patient smart-patient-A
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 3);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");

            // Search for all resources with type parameter as Observation and Practitioner
            // should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-practitioner-A", r1.Resource.ResourceId));

            // Search for Observation with specific code - should return single Observation resource with matching code and status linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://loinc.org|4548-4"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Single(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Observation with specific code - should return no resource
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://snomed.info/sct|429858000"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all resources with type parameter Practitioner - should return practitioner
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-practitioner-A", r.Resource.ResourceId));

            // Search for Patient with type parameter as Patient, Observation and Practitioner
            // should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Observation with type parameter as Patient, Observation and Practitioner
            // should return Observation resource with matching code and status linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Patient resources with gender male - should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "male"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Patient resources with gender female - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "female"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with name=NotSMARTGivenName1 - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "NotSMARTGivenName1"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources - should return Observation resource linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Observations in the patient's own compartment - should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for  in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Patient", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all in the patient's own compartment - should return Observation smart-patient-A as its name is SMARTGivenName1
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));
        }

        [Fact]
        public async Task GivenSmartV2PatientSearchForSpecificNameAndObservationCodeFilterScope_WhenSearching_ThenResultsAreReturnAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * scopes = patient/patient.s?name=SMARTGivenName1 patient/Observation.s?http://loinc.org|4548-4
             * Only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
             */
            var scopeRestriction1 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("name", "SMARTGivenName1")));
            var scopeRestriction2 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient resources
            // should return only Patient resource smart-patient-A
            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Observation resources - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return Observation resources linked to smart-patient-A with matching code and status and a patient smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Patient resources - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return only Patient resource smart-patient-A
            results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for all resources - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return Observation resources linked to smart-patient-A and a patient smart-patient-A
            results = await _searchService.Value.SearchAsync(null, null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 2);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");

            // Search for all resources with type Patient,Observation,Practitioner - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return Observation resources linked to smart-patient-A and patient smart-patient-A
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 2);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");

            // Search for all resources with type parameter as Observation and Practitioner - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Observation with specific code - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return single Observation resource with matching code and status linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://loinc.org|4548-4"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Observation with specific code - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return no resource
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://snomed.info/sct|429858000"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all resources with type parameter Practitioner - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient with type parameter as Patient, Observation and Practitioner - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Patient with type parameter as Patient, Observation and Practitioner - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return Patient resource smart-patient-A and Observation
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 2);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");

            // Search for Observation with type parameter as Patient, Observation and Practitioner - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return Observation resource with matching code and status linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Patient resources with gender male - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "male"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Patient resources with gender female - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "female"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with name=NotSMARTGivenName1 - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "NotSMARTGivenName1"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources - only Patients with name and Observations with code and status are allowed in the smart-patient-A compartment
            // should return Observation resource linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Observations in the patient's own compartment - should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for  in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Patient", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all in the patient's own compartment - should return Observation smart-patient-A as its name is SMARTGivenName1
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));
        }

        [Fact]
        public async Task GivenSmartV2PatientSearchWithoutAndWithSpecificNameAndObservationWithoutAndWithCodeFilterScope_WhenSearching_ThenResultsAreReturnAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * scopes = patient/patient.s patient/patient.s?name=SMARTGivenName1 patient/Observation.s?http://loinc.org|4548-4&status=final patient/Observation.s
             * Only Patients and Observations without any conditions in the smart-patient-A compartment
             */
            var scopeRestriction1 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", null);
            var scopeRestriction2 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "XYZ"), ("status", "final")));
            var scopeRestriction3 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", null);
            var scopeRestriction4 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("name", "SMARTGivenName1")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2, scopeRestriction3, scopeRestriction4 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient resources - should return only Patient resource smart-patient-A
            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Observation resources
            // should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId), r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Patient resources
            // should return only Patient resource smart-patient-A
            results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for all resources
            // should return Observation resources linked to smart-patient-A and a patient smart-patient-A
            results = await _searchService.Value.SearchAsync(null, null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 3);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");

            // Search for all resources with type Patient,Observation,Practitioner
            // should return Observation resources linked to smart-patient-A and patient smart-patient-A
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 3);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");

            // Search for all resources with type parameter as Observation and Practitioner
            // should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Observation with specific code
            // should return single Observation resource with matching code and status linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://loinc.org|4548-4"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Observation with specific code - should return smart-observation-A2
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://snomed.info/sct|429858000"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A2", r.Resource.ResourceId));

            // Search for all resources with type parameter Practitioner - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient with type parameter as Patient, Observation and Practitioner - should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Patient with type parameter as Patient, Observation and Practitioner - should return Patient resource smart-patient-A and Observation
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 3);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");

            // Search for Observation with type parameter as Patient, Observation and Practitioner
            // should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Patient resources with gender male
            // should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "male"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Patient resources with gender female
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "female"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with name=NotSMARTGivenName1 - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "NotSMARTGivenName1"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources - should return Observation resource linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Observations in the patient's own compartment - should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r2 => Assert.Equal("smart-observation-A2", r2.Resource.ResourceId));

            // Search for  in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Patient", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all in the patient's own compartment - should return Observation smart-patient-A as its name is SMARTGivenName1
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));
        }

        [Fact]
        public async Task GivenSmartV2UniversalCompartmentScope_WhenSearching_ThenResultsAreReturnAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * scopes = patient/*.s
             * All the resources in the smart-patient-A compartment are allowed
             */
            var scopeRestriction = new ScopeRestriction("all", Core.Features.Security.DataActions.Search, "patient", null);
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient resources
            // should return only Patient resource smart-patient-A
            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Observation resources
            // should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Patient resources
            // should return only Patient resource smart-patient-A
            results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for all resources
            // should return Observation resources linked to smart-patient-A and a patient smart-patient-A
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "100"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceId.Contains("smart-patient-A"));
            Assert.Contains(results.Results, r => r.Resource.ResourceId.Contains("smart-observation-A2"));

            // Search for all resources with type Patient,Observation,Practitioner
            // should return Observation resources linked to smart-patient-A and patient smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 6);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-B");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-C");

            // Search for all resources with type parameter as Observation and Practitioner
            // should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 5);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-B");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-C");

            // Search for Observation with specific code
            // should return single Observation resource with matching code and status linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://loinc.org|4548-4"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Observation with specific code
            // should return no resource
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://snomed.info/sct|429858000"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A2", r.Resource.ResourceId));

            // Search for all resources with type parameter Practitioner
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r1 => Assert.Equal("smart-practitioner-A", r1.Resource.ResourceId),
                r2 => Assert.Equal("smart-practitioner-B", r2.Resource.ResourceId),
                r3 => Assert.Equal("smart-practitioner-C", r3.Resource.ResourceId));

            // Search for Patient with type parameter as Patient, Observation and Practitioner
            // should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Patient with type parameter as Patient, Observation and Practitioner
            // should return Patient resource smart-patient-A and Observation
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 6);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-B");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-C");

            // Search for Observation with type parameter as Patient, Observation and Practitioner
            // should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Patient resources with gender male - should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "male"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Patient resources with gender female - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "female"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with name=NotSMARTGivenName1 - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "NotSMARTGivenName1"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources
            // should return Observation resource linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Observations in the patient's own compartment - should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r2 => Assert.Equal("smart-observation-A2", r2.Resource.ResourceId));

            // Search for Patient in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Patient", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all in the patient's own compartment - should return Observation smart-patient-A as its name is SMARTGivenName1
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "100"));
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // specific resource type
                query,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "MedicationRequest");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Appointment");
        }

        [Fact]
        public async Task GivenSmartV2UniversalCompartmentScopeAndObservationWithCodeFilterScope_WhenSearching_ThenResultsAreReturnAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * scopes = patient/*.s patient/Observation.s?http://loinc.org|4548-4&status=final
             * All the resources in the smart-patient-A compartment are allowed
             */
            var scopeRestriction1 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));
            var scopeRestriction2 = new ScopeRestriction("all", Core.Features.Security.DataActions.Search, "patient", null);
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient resources
            // should return only Patient resource smart-patient-A
            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Observation resources
            // should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Patient resources
            // should return only Patient resource smart-patient-A
            results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for all resources
            // should return Observation resources linked to smart-patient-A and a patient smart-patient-A
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "100"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceId.Contains("smart-patient-A"));
            Assert.Contains(results.Results, r => r.Resource.ResourceId.Contains("smart-observation-A2"));

            // Search for all resources with type Patient,Observation,Practitioner
            // should return Observation resources linked to smart-patient-A and patient smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 6);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-B");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-C");

            // Search for all resources with type parameter as Observation and Practitioner
            // should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 5);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-B");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-C");

            // Search for Observation with specific code
            // should return single Observation resource with matching code and status linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://loinc.org|4548-4"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Observation with specific code
            // should return no resource
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://snomed.info/sct|429858000"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A2", r.Resource.ResourceId));

            // Search for all resources with type parameter Practitioner
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r1 => Assert.Equal("smart-practitioner-A", r1.Resource.ResourceId),
                r2 => Assert.Equal("smart-practitioner-B", r2.Resource.ResourceId),
                r3 => Assert.Equal("smart-practitioner-C", r3.Resource.ResourceId));

            // Search for Patient with type parameter as Patient, Observation and Practitioner
            // should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Patient with type parameter as Patient, Observation and Practitioner
            // should return Patient resource smart-patient-A and Observation
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 6);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-B");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-C");

            // Search for Observation with type parameter as Patient, Observation and Practitioner
            // should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Patient resources with gender male - should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "male"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Patient resources with gender female - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "female"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with name=NotSMARTGivenName1 - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "NotSMARTGivenName1"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources
            // should return Observation resource linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Observation resources
            // should return Observation resource linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Observations in the patient's own compartment - should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r2 => Assert.Equal("smart-observation-A2", r2.Resource.ResourceId));

            // Search for  in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Patient", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all in the patient's own compartment - should return Observation smart-patient-A as its name is SMARTGivenName1
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "100"));
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // specific resource type
                query,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "MedicationRequest");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Appointment");
        }

        [Fact]
        public async Task GivenSmartV2UniversalCompartmentScopeWithTagAndObservationWithCodeFilterScope_WhenSearching_ThenResultsAreReturnAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * scopes = patient/*.s?_tag=8d245743-e7ff-425d-b065-33e8886c60e8 patient/Observation.s?http://loinc.org|4548-4&status=final
             * All resources with tag 8d245743-e7ff-425d-b065-33e8886c60e8 in the smart-patient-A compartment. There is only one resource with different tag smart-diagnosticreport-A3-different-tag
             */
            var scopeRestriction1 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));
            var scopeRestriction2 = new ScopeRestriction("all", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("_tag", "8d245743-e7ff-425d-b065-33e8886c60e8")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient resources
            // should return only Patient resource smart-patient-A
            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Observation resources
            // should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Patient resources
            // should return only Patient resource smart-patient-A
            results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for all resources
            // should return all resources linked to smart-patient-A except smart-diagnosticreport-A3-different-tag
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "100"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-diagnosticreport-A3-different-tag");

            // Search for DiagnosticReport resources.
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "DiagnosticReport"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.Equal(2, results.Results.Count());
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-diagnosticreport-A3-different-tag");

            // Search for all resources with type Patient,Observation,Practitioner
            // should return Observation resources linked to smart-patient-A and patient smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 6);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-B");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-C");

            // Search for all resources with type parameter as Observation and Practitioner
            // should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 5);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-B");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-C");

            // Search for Observation with specific code
            // should return single Observation resource with matching code and status linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://loinc.org|4548-4"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId));

            // Search for Observation with specific code
            // should return no resource
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("code", "http://snomed.info/sct|429858000"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-observation-A2", r.Resource.ResourceId));

            // Search for all resources with type parameter Practitioner
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 3);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-B");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-C");

            // Search for Patient with type parameter as Patient, Observation and Practitioner
            // should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Patient with type parameter as Patient, Observation and Practitioner
            // should return Patient resource smart-patient-A and Observation
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 6);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-B");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-practitioner-C");

            // Search for Observation with type parameter as Patient, Observation and Practitioner
            // should return Observation resources linked to smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Patient resources with gender male - should return Patient resource smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "male"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r => Assert.Equal("smart-patient-A", r.Resource.ResourceId));

            // Search for Patient resources with gender female - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "female"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with name=NotSMARTGivenName1 - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "NotSMARTGivenName1"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources
            // should return Observation resource linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Observation resources
            // should return Observation resource linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Observations in the patient's own compartment - should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r2 => Assert.Equal("smart-observation-A2", r2.Resource.ResourceId));

            // Search for Patient in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Patient", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for DiagnosticReport in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "DiagnosticReport", // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-diagnosticreport-A3-different-tag");

            // Search for all in the patient's own compartment - should return different resources except smart-diagnosticreport-A3-different-tag
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_count", "100"));
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // specific resource type
                query,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Observation");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "MedicationRequest");
            Assert.Contains(results.Results, x => x.Resource.ResourceTypeName == "Group");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-diagnosticreport-A3-different-tag");
        }

        [Fact]
        public async Task GivenSmartV2UniversalCompartmentScopeWithTypeIncludingObservationAndObservationWithCodeFilterScope_WhenSearching_ThenResultsAreReturnAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * scopes = patient/*.s?_type=Patient,Observation patient/Observation.s?http://loinc.org|4548-4&status=final
             * All Patients and Observations in the smart-patient-A compartment
             */
            var scopeRestriction1 = new ScopeRestriction("all", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("_type", "Patient,Observation")));
            var scopeRestriction2 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient resources
            // should return smart-patient-A
            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r1 => Assert.Equal("smart-patient-A", r1.Resource.ResourceId));

            // Search for all resources
            // should return smart-patient-A and all the Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchAsync(null, null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 3);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");

            // Search for all resources
            // should return smart-patient-A and all the Observation resources linked to smart-patient-A
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 3);
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A");

            // Search for all resources with type parameter as Observation and Practitioner
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 2);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Patient with type parameter as Observation and Practitioner
            // should return smart-patient-A as its name is SMARTGivenName1
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r1 => Assert.Equal("smart-patient-A", r1.Resource.ResourceId));

            // Search for Patient resources with gender male - should return smart-patient-A
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "male"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(results.Results, r1 => Assert.Equal("smart-patient-A", r1.Resource.ResourceId));

            // Search for Encounter resources - should return nothing
            results = await _searchService.Value.SearchAsync("Encounter", null, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with gender female - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "female"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with name=NotSMARTGivenName1 - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "NotSMARTGivenName1"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources - should return Observation
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Observation resources
            // should return Observation resource linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // Search for Observations in the patient's own compartment - should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r2 => Assert.Equal("smart-observation-A2", r2.Resource.ResourceId));

            // Search for  in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Patient", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all in the patient's own compartment - should return Observation resources linked to smart-patient-A
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));
        }

        [Fact]
        public async Task GivenSmartV2UniversalCompartmentScopeWithTypeAppointmentAndObservationWithCodeFilterScope_WhenSearching_ThenResultsAreReturnAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * scopes = patient/*.s?_type=Appointment patient/Observation.s?http://loinc.org|4548-4&status=final
             * All Appointments in the smart-patient-A compartment
             */
            var scopeRestriction1 = new ScopeRestriction("all", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("_type", "Appointment")));
            var scopeRestriction2 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient resources - should return nothing
            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources - should return nothing
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all resources - should return Appointments only
            results = await _searchService.Value.SearchAsync(null, null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceId.Contains("smart-appointment-A1"));

            // Search for all resources - should return nothing
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all resources with type parameter as Observation and Practitioner - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient with type parameter as Observation and Practitioner - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation with type parameter as Observation and Practitioner - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Practitioner"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation with type parameter as Patient, Observation, Appointment - should return appointment smart-appointment-A1
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Patient,Observation,Appointment"));
            results = await _searchService.Value.SearchAsync("Appointment", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceId.Contains("smart-appointment-A1"));

            // Search at System level with type parameter as Appointment
            // should return Appointment smart-Appointment-A1
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_type", "Appointment"));
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceId.Contains("smart-appointment-A1"));

            // Search for Patient resources with gender male
            // should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "male"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Appointment resources - should return appointment smart-Appointment-A1
            results = await _searchService.Value.SearchAsync("Appointment", null, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceId.Contains("smart-appointment-A1"));

            // Search for Patient resources with gender female - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("gender", "female"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Patient resources with name=NotSMARTGivenName1 - should return nothing
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("name", "NotSMARTGivenName1"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources - should return nothing
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observation resources
            // should return Observation resource linked to smart-patient-A
            results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for Observations in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Observation", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for  in the patient's own compartment - should return nothing
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                "Patient", // specific resource type
                null,
                CancellationToken.None);
            Assert.Empty(results.Results);

            // Search for all in the patient's own compartment - should return Appointment smart-appointment-A1
            results = await _searchService.Value.SearchCompartmentAsync(
                "Patient",
                "smart-patient-A",
                null, // specific resource type
                null,
                CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.Contains(results.Results, r => r.Resource.ResourceId.Contains("smart-appointment-A1"));
        }

        [Theory]
        [InlineData(false, false, false, false)]
        [InlineData(false, true, false, false)]
        [InlineData(true, false, false, false)]
        [InlineData(true, true, false, false)]
        [InlineData(false, false, true, false)]
        [InlineData(false, true, true, false)]
        [InlineData(true, false, true, false)]
        [InlineData(true, true, true, false)]
        [InlineData(false, false, false, true)]
        [InlineData(false, true, false, true)]
        [InlineData(true, false, false, true)]
        [InlineData(true, true, false, true)]
        [InlineData(false, false, true, true)]
        [InlineData(false, true, true, true)]
        [InlineData(true, false, true, true)]
        [InlineData(true, true, true, true)]
        public async Task GivenReferenceFilteredSystemScopes_WhenIncludingResources_ThenEachCandidateMustSatisfyItsOwnScope(
            bool typedObservationScope,
            bool typedPatientScope,
            bool reversed,
            bool wildcard)
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");
            Assert.SkipWhen(
                !string.Equals(_fixture.FhirRuntimeConfiguration.DataStore, KnownDataStores.SqlServer, StringComparison.OrdinalIgnoreCase),
                "Exercises the SQL untyped-reference rewrite pipeline.");

            // Arrange
            string practitionerA = CreateSmartV2TestResourceId("ref-practitioner-a");
            string practitionerB = CreateSmartV2TestResourceId("ref-practitioner-b");
            string patientA = CreateSmartV2TestResourceId("ref-patient-a");
            string patientB = CreateSmartV2TestResourceId("ref-patient-b");
            string allowedObservation = CreateSmartV2TestResourceId("ref-obs-allowed");
            string outsidePatientObservation = CreateSmartV2TestResourceId("ref-obs-outside");
            string restrictedObservation = CreateSmartV2TestResourceId("ref-obs-restricted");
            var resources = new Resource[]
            {
                new Practitioner { Id = practitionerA },
                new Practitioner { Id = practitionerB },
                new Patient
                {
                    Id = patientA,
                    GeneralPractitioner = new List<ResourceReference> { new ResourceReference($"Practitioner/{practitionerA}") },
                },
                new Patient
                {
                    Id = patientB,
                    GeneralPractitioner = new List<ResourceReference> { new ResourceReference($"Practitioner/{practitionerB}") },
                    Name = new List<HumanName> { new HumanName { Family = "SYNTHETIC_RESTRICTED_PATIENT" } },
                },
                new Observation
                {
                    Id = allowedObservation,
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference($"Patient/{patientA}"),
                    Performer = new List<ResourceReference> { new ResourceReference($"Practitioner/{practitionerA}") },
                },
                new Observation
                {
                    Id = outsidePatientObservation,
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference($"Patient/{patientB}"),
                    Performer = new List<ResourceReference> { new ResourceReference($"Practitioner/{practitionerA}") },
                },
                new Observation
                {
                    Id = restrictedObservation,
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "1234-5"),
                    Subject = new ResourceReference($"Patient/{patientA}"),
                    Performer = new List<ResourceReference> { new ResourceReference($"Practitioner/{practitionerB}") },
                },
            };
            try
            {
                foreach (Resource resource in resources)
                {
                    await _smartFixture.UpsertResource(resource);
                }

                string resourceType = reversed ? "Patient" : "Observation";
                string observationScopeValue = typedObservationScope ? $"Practitioner/{practitionerA}" : practitionerA;
                string patientScopeValue = typedPatientScope ? $"Practitioner/{practitionerA}" : practitionerA;
                var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim("scp", $"system/Observation.rs?performer={observationScopeValue} system/Patient.rs?general-practitioner={patientScopeValue}"),
                }));
                _contextAccessor.RequestContext = new FhirRequestContext(
                    method: "GET",
                    uriString: $"https://localhost/{resourceType}",
                    baseUriString: "https://localhost/",
                    correlationId: Guid.NewGuid().ToString(),
                    requestHeaders: new HeaderDictionary(),
                    responseHeaders: new HeaderDictionary())
                {
                    Principal = principal,
                    ResourceType = resourceType,
                };
                var securityConfiguration = new SecurityConfiguration { Enabled = true };
                securityConfiguration.Authorization.Enabled = true;
                var authorizationService = Substitute.For<IAuthorizationService<DataActions>>();
                authorizationService.CheckAccess(DataActions.Smart, Arg.Any<CancellationToken>()).Returns(DataActions.Smart);
                var middleware = new SmartClinicalScopesMiddleware(
                    _ => Task.CompletedTask, NullLogger<SmartClinicalScopesMiddleware>.Instance, ResourceIdPolicy.Standard);
                await middleware.Invoke(new DefaultHttpContext { User = principal }, _contextAccessor, Options.Create(securityConfiguration), authorizationService);

                var query = new List<Tuple<string, string>>
                {
                    Tuple.Create(reversed ? "_revinclude" : "_include", wildcard ? "*:*" : "Observation:subject"),
                    Tuple.Create("_count", "100"),
                };

                // Act
                var results = await _searchService.Value.SearchAsync(resourceType, query, CancellationToken.None);
                var directPatientSearch = await _searchService.Value.SearchAsync(
                    "Patient", new List<Tuple<string, string>> { Tuple.Create("_id", patientB) }, CancellationToken.None);
                var directObservation = await _fixture.GetResourceHandler.HandleAsync(
                    new GetResourceRequest(new ResourceKey("Observation", outsidePatientObservation), bundleResourceContext: null), CancellationToken.None);

                // Assert
                Assert.Null(_contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType);
                Assert.Empty(directPatientSearch.Results);
                Assert.Equal(outsidePatientObservation, directObservation.Resource.Id);
                await Assert.ThrowsAsync<ResourceNotFoundException>(() => _fixture.GetResourceHandler.HandleAsync(
                    new GetResourceRequest(new ResourceKey("Patient", patientB), bundleResourceContext: null), CancellationToken.None));
                Assert.Null(results.ContinuationToken);
                Assert.Null(results.IncludesContinuationToken);
                Assert.Equal(reversed ? 2 : 3, results.Results.Count());
                Assert.Contains(results.Results, result =>
                    result.Resource.ResourceId == patientA &&
                    result.SearchEntryMode == (reversed ? ValueSets.SearchEntryMode.Match : ValueSets.SearchEntryMode.Include));
                Assert.Contains(results.Results, result =>
                    result.Resource.ResourceId == allowedObservation &&
                    result.SearchEntryMode == (reversed ? ValueSets.SearchEntryMode.Include : ValueSets.SearchEntryMode.Match));
                Assert.DoesNotContain(results.Results, result => result.Resource.ResourceId == patientB);
                Assert.DoesNotContain(results.Results, result => result.Resource.ResourceId == restrictedObservation);
                if (!reversed)
                {
                    Assert.Contains(results.Results, result =>
                        result.Resource.ResourceId == outsidePatientObservation && result.SearchEntryMode == ValueSets.SearchEntryMode.Match);
                }
            }
            finally
            {
                foreach (Resource resource in resources)
                {
                    await _fixture.DataStore.HardDeleteAsync(new ResourceKey(resource.TypeName, resource.Id), keepCurrentVersion: false, allowPartialSuccess: false, CancellationToken.None);
                }
            }
        }

        [Fact]
        public async Task GivenSmartV2GranularScopeWithCodeAndGenderFilter_WhenSearchingObservationsWithInclude_ThenObservationsAndIncludedPatientsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * Test validates that _include respects scope restrictions with granular scopes
             * scopes = patient/Observation.s?code=http://loinc.org|4548-4 patient/Practitioner.s?gender=female (Observation scope with specific code and female Practitioners ONLY, no Patient scope)
             * Since there is no Patient scope, included Patients should NOT be returned (secure behavior)
             * There are no female practitioners. Only observations with code 4548-4 should be returned, WITHOUT included Patient resources
             */
            var scopeRestriction1 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4")));
            var scopeRestriction2 = new ScopeRestriction("Practitioner", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("gender", "female")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Include with Observation:subject
            // Search for Observation resources with _include=Observation:subject (tries to include Patient)
            // Should return ONLY smart-observation-A1 (which has code 4548-4), NOT the Patient (no Patient scope)
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_include", "Observation:subject"));
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 1, $"Expected 1 result (Observation only, no Patient due to missing scope), got {results.Results.Count()}");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1" && r.Resource.ResourceTypeName == "Observation");

            // Verify that Patient is NOT included (because there's no Patient scope)
            // Verify that smart-observation-A2 (with different code) is NOT included
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "Patient");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");

            // Include with wildcard
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_include", "*:*"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 1, $"Expected 1 result (Observation only, no Patient due to missing scope), got {results.Results.Count()}");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1" && r.Resource.ResourceTypeName == "Observation");

            // Verify that Patient is NOT included (because there's no Patient scope)
            // Verify that smart-observation-A2 (with different code) is NOT included and male Practitioner is not included
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "Patient");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");
        }

        [Fact]
        public async Task GivenSmartV2GranularScopesWithCodeFilterAndPatientScope_WhenSearchingObservationsWithInclude_ThenObservationsAndIncludedPatientsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * Test validates that _include works with granular scopes when BOTH resource types are in scopes
             * scopes = patient/Observation.s?code=http://loinc.org|4548-4 AND patient/Patient.s patient/Practitioner.s?gender=female
             * With both scopes present, included Patients SHOULD be returned
             */
            var observationScope = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4")));
            var patientScope = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", null);
            var practitionerScope = new ScopeRestriction("Practitioner", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("gender", "female")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { observationScope, patientScope, practitionerScope }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Observation resources with _include=Observation:subject (includes the Patient)
            // Should return smart-observation-A1 (which has code 4548-4) and smart-patient-A (allowed by Patient scope)
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_include", "Observation:subject"));
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 2, $"Expected 2 results (Observation + Patient), got {results.Results.Count()}");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1" && r.Resource.ResourceTypeName == "Observation");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A" && r.Resource.ResourceTypeName == "Patient");

            // Verify that smart-observation-A2 (with different code) is NOT included
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");

            // Search for Observation with status=final and _include
            // Granular scope limits to code 4548-4, user query adds status=final filter
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("status", "final"));
            query.Add(new Tuple<string, string>("_include", "Observation:subject"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            Assert.NotEmpty(results.Results);

            // Should get smart-observation-A1 (code=4548-4 AND status=final) and smart-patient-A
            Assert.True(results.Results.Count() == 2, $"Expected 2 results (1 Observation + 1 Patient), got {results.Results.Count()}");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1" && r.Resource.ResourceTypeName == "Observation");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A" && r.Resource.ResourceTypeName == "Patient");

            // Verify smart-observation-A2 is NOT included (different code) and male practitioner is not included
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");

            // Include with wildcard
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_include", "*:*"));
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            Assert.True(results.Results.Count() == 2, $"Expected 2 results (Observation + Patient), got {results.Results.Count()}");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1" && r.Resource.ResourceTypeName == "Observation");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A" && r.Resource.ResourceTypeName == "Patient");

            // Verify that smart-observation-A2 (with different code) is NOT included and male Practitioner is not included
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-observation-A2");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-practitioner-A");
        }

        [Fact]
        public async Task GivenSmartV2GranularScopeWithNameFilter_WhenSearchingPatientsWithRevInclude_ThenPatientsAndRevIncludedObservationsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * Test validates that _revinclude works with granular scopes containing search parameters
             * scopes = patient/Patient.s?name=SMARTGivenName1 AND patient/Observation.s?code=http://loinc.org|4548-4&status=final
             * Only patient with name=SMARTGivenName1 and all observations should be returned
             */
            var patientScope = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("name", "SMARTGivenName1")));
            var observationScope = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { patientScope, observationScope }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient resources with _revinclude=Observation:subject (includes Observations that reference the Patient)
            // Should return smart-patient-A and smart-observation-A1 only
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_revinclude", "Observation:subject"));
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 2, $"Expected 2 results (1 Patient + 1 Observations), got {results.Results.Count()}");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A" && r.Resource.ResourceTypeName == "Patient");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1" && r.Resource.ResourceTypeName == "Observation");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-observation-A2" && r.Resource.ResourceTypeName == "Observation");

            // Revinclude with wildcard
            query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_revinclude", "*:*"));
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.NotEmpty(results.Results);
            Assert.True(results.Results.Count() == 2, $"Expected 2 results (1 Patient + 1 Observations), got {results.Results.Count()}");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-patient-A" && r.Resource.ResourceTypeName == "Patient");
            Assert.Contains(results.Results, r => r.Resource.ResourceId == "smart-observation-A1" && r.Resource.ResourceTypeName == "Observation");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceId == "smart-observation-A2" && r.Resource.ResourceTypeName == "Observation");
        }

        [Fact]
        public async Task GivenSmartV2WildcardScopeWithTagFilter_WhenSearchingWithIncludeOrRevInclude_ThenRestrictedResourcesAreExcluded()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            bool isSqlServer = string.Equals(_fixture.FhirRuntimeConfiguration.DataStore, KnownDataStores.SqlServer, StringComparison.OrdinalIgnoreCase);
            var patientId = CreateSmartV2TestResourceId("wildcard-tag-patient");
            var otherPatientId = CreateSmartV2TestResourceId("wildcard-tag-other-patient");
            var allowedObservationId = CreateSmartV2TestResourceId("wildcard-tag-allowed");
            var restrictedObservationId = CreateSmartV2TestResourceId("wildcard-tag-restricted");
            var otherCompartmentAllowedObservationId = CreateSmartV2TestResourceId("wildcard-tag-other-comp");
            var diagnosticReportId = CreateSmartV2TestResourceId("wildcard-tag-report");
            const string tagSystem = "testTag";

            await _smartFixture.UpsertResource(new Patient
            {
                Id = patientId,
                Meta = new Meta { Tag = new List<Coding> { new Coding(tagSystem, "allowed") } },
            });
            await _smartFixture.UpsertResource(new Patient
            {
                Id = otherPatientId,
                Meta = new Meta { Tag = new List<Coding> { new Coding(tagSystem, "allowed") } },
            });
            await _smartFixture.UpsertResource(new Observation
            {
                Id = allowedObservationId,
                Status = ObservationStatus.Final,
                Subject = new ResourceReference($"Patient/{patientId}"),
                Meta = new Meta { Tag = new List<Coding> { new Coding(tagSystem, "allowed") } },
            });
            await _smartFixture.UpsertResource(new Observation
            {
                Id = restrictedObservationId,
                Status = ObservationStatus.Final,
                Subject = new ResourceReference($"Patient/{patientId}"),
                Meta = new Meta { Tag = new List<Coding> { new Coding(tagSystem, "restricted") } },
            });
            await _smartFixture.UpsertResource(new Observation
            {
                Id = otherCompartmentAllowedObservationId,
                Status = ObservationStatus.Final,
                Subject = new ResourceReference($"Patient/{otherPatientId}"),
#if !Stu3
                Focus = new List<ResourceReference> { new ResourceReference($"Patient/{patientId}") },
#endif
                Meta = new Meta { Tag = new List<Coding> { new Coding(tagSystem, "allowed") } },
            });
            await _smartFixture.UpsertResource(new DiagnosticReport
            {
                Id = diagnosticReportId,
                Status = DiagnosticReport.DiagnosticReportStatus.Final,
                Code = new CodeableConcept("http://loinc.org", "11502-2"),
                Subject = new ResourceReference($"Patient/{patientId}"),
                Result = new List<ResourceReference>
                {
                    new ResourceReference($"Observation/{allowedObservationId}"),
                    new ResourceReference($"Observation/{restrictedObservationId}"),
                    new ResourceReference($"Observation/{otherCompartmentAllowedObservationId}"),
                },
                Meta = new Meta { Tag = new List<Coding> { new Coding(tagSystem, "allowed") } },
            });

            var scope = new ScopeRestriction(
                KnownResourceTypes.All,
                Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search,
                "patient",
                CreateSearchParams(("_tag", $"{tagSystem}|allowed")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction> { scope }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = patientId;
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // 1. Direct search for the restricted Observation must return an empty Bundle.
            var directSearch = await _searchService.Value.SearchAsync(
                "Observation",
                new List<Tuple<string, string>> { Tuple.Create("_id", restrictedObservationId) },
                CancellationToken.None);
            Assert.Empty(directSearch.Results);

            // 2. _revinclude=Observation:subject must return only the Patient and the allowed Observation.
            var revIncludeSearch = await _searchService.Value.SearchAsync(
                "Patient",
                new List<Tuple<string, string>>
                {
                    Tuple.Create("_id", patientId),
                    Tuple.Create("_revinclude", "Observation:subject"),
                },
                CancellationToken.None);

            Assert.Equal(2, revIncludeSearch.Results.Count());
            Assert.Contains(revIncludeSearch.Results, result => result.Resource.ResourceId == patientId);
            Assert.Contains(revIncludeSearch.Results, result => result.Resource.ResourceId == allowedObservationId);
            Assert.DoesNotContain(revIncludeSearch.Results, result => result.Resource.ResourceId == restrictedObservationId);

            // 3. Wildcard _revinclude=*:* must enforce both SMART compartment authorization (on SQL) and _tag=allowed.
            var wildcardRevIncludeSearch = await _searchService.Value.SearchAsync(
                "Patient",
                new List<Tuple<string, string>>
                {
                    Tuple.Create("_id", patientId),
                    Tuple.Create("_revinclude", "*:*"),
                },
                CancellationToken.None);

            Assert.Contains(wildcardRevIncludeSearch.Results, result => result.Resource.ResourceId == patientId);
            Assert.Contains(wildcardRevIncludeSearch.Results, result => result.Resource.ResourceId == allowedObservationId);
            Assert.Contains(wildcardRevIncludeSearch.Results, result => result.Resource.ResourceId == diagnosticReportId);
            Assert.DoesNotContain(wildcardRevIncludeSearch.Results, result => result.Resource.ResourceId == restrictedObservationId);
            if (isSqlServer)
            {
                Assert.DoesNotContain(wildcardRevIncludeSearch.Results, result => result.Resource.ResourceId == otherCompartmentAllowedObservationId);
            }

            // 4. Forward _include=DiagnosticReport:result must enforce the requested relationship (result only, not subject=Patient)
            // as well as SMART compartment authorization (on SQL) and _tag=allowed.
            var includeSearch = await _searchService.Value.SearchAsync(
                "DiagnosticReport",
                new List<Tuple<string, string>>
                {
                    Tuple.Create("_id", diagnosticReportId),
                    Tuple.Create("_include", "DiagnosticReport:result"),
                },
                CancellationToken.None);

            Assert.Contains(includeSearch.Results, result => result.Resource.ResourceId == diagnosticReportId);
            Assert.Contains(includeSearch.Results, result => result.Resource.ResourceId == allowedObservationId);
            Assert.DoesNotContain(includeSearch.Results, result => result.Resource.ResourceId == restrictedObservationId);
            Assert.DoesNotContain(includeSearch.Results, result => result.Resource.ResourceId == patientId);
            if (isSqlServer)
            {
                Assert.Equal(2, includeSearch.Results.Count());
                Assert.DoesNotContain(includeSearch.Results, result => result.Resource.ResourceId == otherCompartmentAllowedObservationId);
            }

            // 5. Wildcard _include=*:* must enforce both SMART compartment authorization (on SQL) and _tag=allowed.
            var wildcardIncludeSearch = await _searchService.Value.SearchAsync(
                "DiagnosticReport",
                new List<Tuple<string, string>>
                {
                    Tuple.Create("_id", diagnosticReportId),
                    Tuple.Create("_include", "*:*"),
                },
                CancellationToken.None);

            Assert.Contains(wildcardIncludeSearch.Results, result => result.Resource.ResourceId == diagnosticReportId);
            Assert.Contains(wildcardIncludeSearch.Results, result => result.Resource.ResourceId == patientId);
            Assert.Contains(wildcardIncludeSearch.Results, result => result.Resource.ResourceId == allowedObservationId);
            Assert.DoesNotContain(wildcardIncludeSearch.Results, result => result.Resource.ResourceId == restrictedObservationId);
            if (isSqlServer)
            {
                Assert.DoesNotContain(wildcardIncludeSearch.Results, result => result.Resource.ResourceId == otherCompartmentAllowedObservationId);
            }
        }

        [Fact]
        public async Task GivenSmartV2WildcardScopeWithMultiTypeFilter_WhenSearchingWithIncludeAndRevInclude_ThenAuthorizedResourcesAreIncluded()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scope = new ScopeRestriction(
                KnownResourceTypes.All,
                Core.Features.Security.DataActions.Read | Core.Features.Security.DataActions.Search,
                "system",
                CreateSearchParams(("_type", "Patient,Observation")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction> { scope }, true);

            // 1. Forward _include=Observation:subject must include the authorized Patient.
            var includeResults = await _searchService.Value.SearchAsync(
                "Observation",
                new List<Tuple<string, string>>
                {
                    Tuple.Create("_id", "smart-observation-A1"),
                    Tuple.Create("_include", "Observation:subject"),
                },
                CancellationToken.None);

            Assert.Contains(includeResults.Results, r => r.Resource.ResourceTypeName == "Observation" && r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(includeResults.Results, r => r.Resource.ResourceTypeName == "Patient" && r.Resource.ResourceId == "smart-patient-A");

            // 2. Named _revinclude=Observation:subject must include the authorized Observations.
            var revIncludeResults = await _searchService.Value.SearchAsync(
                "Patient",
                new List<Tuple<string, string>>
                {
                    Tuple.Create("_id", "smart-patient-A"),
                    Tuple.Create("_revinclude", "Observation:subject"),
                },
                CancellationToken.None);

            Assert.Contains(revIncludeResults.Results, r => r.Resource.ResourceTypeName == "Patient" && r.Resource.ResourceId == "smart-patient-A");
            Assert.Contains(revIncludeResults.Results, r => r.Resource.ResourceTypeName == "Observation" && r.Resource.ResourceId == "smart-observation-A1");
            Assert.Contains(revIncludeResults.Results, r => r.Resource.ResourceTypeName == "Observation" && r.Resource.ResourceId == "smart-observation-A2");
        }

        [Fact]
        public async Task GivenGranularScopesForObservationPatientDiagnosticReport_WhenSearching_ThenResultsAreAsExpected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // Arrange: Set up scopes
            var scopeObservation = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("status", "final")));
            var scopePatient = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", null);
            var scopeDiagnosticReport = new ScopeRestriction("DiagnosticReport", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("status", "final")));
            var scopeOrganization = new ScopeRestriction("Organization", Core.Features.Security.DataActions.Search, "patient", null);
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction> { scopeObservation, scopePatient, scopeDiagnosticReport, scopeOrganization }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Act & Assert

            // 1. Should succeed and return 1 Observation for SMARTGivenName1
            var query = new List<Tuple<string, string>> { new("subject:Patient.name", "SMARTGivenName1") };
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.True(results.Results.Count() == 2);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-observation-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-observation-A2", r1.Resource.ResourceId));

            // 2. Should return nothing
            query = new List<Tuple<string, string>>
            {
                new("subject:Patient.name", "SMARTGivenName1"),
                new("code", "http://loinc.org|4548-4"),
                new("status", "registered"),
            };
            results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);
            Assert.Empty(results.Results);

            // 3. Should succeed and return 1 DiagnosticReport
            query = new List<Tuple<string, string>> { new("subject:Patient.organization.address-city", "Seattle") };
            results = await _searchService.Value.SearchAsync("DiagnosticReport", query, CancellationToken.None);
            Assert.True(results.Results.Count() == 2);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-diagnosticreport-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-diagnosticreport-A3-different-tag", r1.Resource.ResourceId));

            // 4. Should succeed and return 1 DiagnosticReport
            query = new List<Tuple<string, string>> { new("subject:Patient._tag", "8d245743-e7ff-425d-b065-33e8886c60e8") };
            results = await _searchService.Value.SearchAsync("DiagnosticReport", query, CancellationToken.None);
            Assert.True(results.Results.Count() == 2);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-diagnosticreport-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-diagnosticreport-A3-different-tag", r1.Resource.ResourceId));

            // 5. Should return Patient
            query = new List<Tuple<string, string>>
            {
                new("_type", "Patient,Device"),
                new("_has:Observation:subject:code", "http://loinc.org|4548-4"),
            };
            results = await _searchService.Value.SearchAsync(null, query, CancellationToken.None);
            Assert.Collection(results.Results, r1 => Assert.Equal("smart-patient-A", r1.Resource.ResourceId));

            // 6. Should return Patient
            query = new List<Tuple<string, string>> { new("_has:Observation:subject:code", "http://loinc.org|4548-4") };
            results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);
            Assert.Collection(results.Results, r1 => Assert.Equal("smart-patient-A", r1.Resource.ResourceId));

            // 7. Should return 1 DiagnosticReport
            query = new List<Tuple<string, string>>
            {
                new("subject:Patient._type", "Patient"),
                new("subject:Patient._tag", "8d245743-e7ff-425d-b065-33e8886c60e8"),
            };
            results = await _searchService.Value.SearchAsync("DiagnosticReport", query, CancellationToken.None);
            Assert.True(results.Results.Count() == 2);
            Assert.Collection(
                results.Results,
                r => Assert.Equal("smart-diagnosticreport-A1", r.Resource.ResourceId),
                r1 => Assert.Equal("smart-diagnosticreport-A3-different-tag", r1.Resource.ResourceId));
        }

        [Fact]
        public async Task GivenScopesWithoutOrganization_WhenSearchingWithMultiHopChain_ThenSearchIsRejected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeDiagnosticReport = new ScopeRestriction("DiagnosticReport", Core.Features.Security.DataActions.Search, "patient", null);
            var scopePatient = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", null);
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction> { scopeDiagnosticReport, scopePatient }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>> { new("subject:Patient.organization.address-city", "Seattle") };

            var exception = await Assert.ThrowsAsync<InvalidSearchOperationException>(
                () => _searchService.Value.SearchAsync("DiagnosticReport", query, CancellationToken.None));
            Assert.Contains("Organization", exception.Message);
        }

        [Fact]
        public async Task GivenScopesWithoutProvenance_WhenSearchingWithNestedHas_ThenSearchIsRejected()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            var scopeObservation = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", null);
            var scopePatient = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", null);
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction> { scopeObservation, scopePatient }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var query = new List<Tuple<string, string>> { new("_has:Observation:subject:_has:Provenance:target:agent", "Practitioner/smart-practitioner-A") };

            var exception = await Assert.ThrowsAsync<InvalidSearchOperationException>(
                () => _searchService.Value.SearchAsync("Patient", query, CancellationToken.None));
            Assert.Contains("Provenance", exception.Message);
        }

        [Fact]
        public async Task GivenSmartV2MultipleGranularScopesWithSpecificFilters_WhenSearchingObservationsWithWildcardInclude_ThenCorrectResourcesReturnedExcludingFemaleActitioners()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * Test validates complex scenario with multiple granular scopes with specific filters and wildcard include
             * scopes = patient/Observation.s?code=http://loinc.org|55233-1&status=final
             *          patient/Patient.s?name=SMARTGivenName1&gender=male
             *          patient/Practitioner.s?name=SmartPract&gender=female
             * Search: Observation?_include=*
             * Expected: Observation with code 55233-1 AND status=final, Patient with name=SMARTGivenName1 AND gender=male
             *          No Practitioners should be returned (no female practitioner exists matching the scope)
             */
            var observationScope = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));
            var patientScope = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("name", "SMARTGivenName1"), ("gender", "male")));
            var practitionerScope = new ScopeRestriction("Practitioner", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("name", "SmartPract"), ("gender", "female")));

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { observationScope, patientScope, practitionerScope }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Observations with wildcard include
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_include", "*"));
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // Verify results
            Assert.NotEmpty(results.Results);

            // Should contain Observation with code http://loinc.org|55233-1 and status=final
            // Note: Based on test data, we need to verify which observation has this specific code
            var observationResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Observation").ToList();
            Assert.NotEmpty(observationResults);

            // Should contain Patient with name=SMARTGivenName1 and gender=male (smart-patient-A matches this criteria)
            var patientResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Patient").ToList();
            Assert.NotEmpty(patientResults);
            Assert.Contains(patientResults, r => r.Resource.ResourceId == "smart-patient-A");

            // Should NOT contain any Practitioners (no female practitioner with name=SmartPract exists in test data)
            var practitionerResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Practitioner").ToList();
            Assert.Empty(practitionerResults);

            // Verify that only allowed resource types are returned (Observation and Patient)
            var resourceTypes = results.Results.Select(r => r.Resource.ResourceTypeName).Distinct().ToList();
            Assert.All(resourceTypes, type => Assert.True(
                type == "Observation" || type == "Patient",
                $"Unexpected resource type returned: {type}"));

            // Verify no other resource types are included despite wildcard include
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "Encounter");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "Appointment");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "MedicationRequest");
        }

        [Fact]
        public async Task GivenSmartV2MultipleGranularScopesWithSpecificFilters_WhenSearchingObservationsWithSpecificIncludes_ThenCorrectResourcesReturnedExcludingFemalePractitioners()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * Test validates complex scenario with multiple granular scopes with specific filters and specific includes
             * scopes = patient/Observation.s?code=http://loinc.org|55233-1&status=final
             *          patient/Patient.s?name=SMARTGivenName1&gender=male
             *          patient/Practitioner.s?name=SmartPract&gender=female
             * Search: Observation?_include=Observation:subject&_include=Observation:performer
             * Expected: Observation with code 55233-1 AND status=final, Patient with name=SMARTGivenName1 AND gender=male
             *          No Practitioners should be returned (no female practitioner exists matching the scope)
             */
            var observationScope = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));
            var patientScope = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("name", "SMARTGivenName1"), ("gender", "male")));
            var practitionerScope = new ScopeRestriction("Practitioner", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("name", "SmartPract"), ("gender", "female")));

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { observationScope, patientScope, practitionerScope }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Observations with specific includes
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_include", "Observation:subject"));
            query.Add(new Tuple<string, string>("_include", "Observation:performer"));
            var results = await _searchService.Value.SearchAsync("Observation", query, CancellationToken.None);

            // Verify results
            Assert.NotEmpty(results.Results);

            // Should contain Observation with code http://loinc.org|55233-1 and status=final
            var observationResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Observation").ToList();
            Assert.NotEmpty(observationResults);

            // Should contain Patient with name=SMARTGivenName1 and gender=male (smart-patient-A matches this criteria)
            var patientResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Patient").ToList();
            Assert.NotEmpty(patientResults);
            Assert.Contains(patientResults, r => r.Resource.ResourceId == "smart-patient-A");

            // Should NOT contain any Practitioners (no female practitioner with name=SmartPract exists in test data)
            var practitionerResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Practitioner").ToList();
            Assert.Empty(practitionerResults);

            // Verify that only allowed resource types are returned (Observation and Patient)
            var resourceTypes = results.Results.Select(r => r.Resource.ResourceTypeName).Distinct().ToList();
            Assert.All(resourceTypes, type => Assert.True(
                type == "Observation" || type == "Patient",
                $"Unexpected resource type returned: {type}"));
        }

        [Fact]
        public async Task GivenSmartV2MultipleGranularScopesWithSpecificFilters_WhenSearchingPatientsWithWildcardRevInclude_ThenCorrectResourcesReturnedExcludingSpecificEncounters()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * Test validates complex scenario with multiple granular scopes with specific filters and wildcard revinclude
             * scopes = patient/Observation.s?code=http://loinc.org|4548-4&status=final
             *          patient/Patient.s?name=SMARTGivenName1&gender=male
             *          patient/Encounter.s?status=triaged
             * Search: Patient?_revinclude=*:*
             * Expected: Patient with name=SMARTGivenName1 AND gender=male,
             *          Observation with code 4548-4 AND status=final that references the patient,
             *          No Encounters should be returned if none match status=triaged
             */
            var observationScope = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));
            var patientScope = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("name", "SMARTGivenName1"), ("gender", "male")));
            var encounterScope = new ScopeRestriction("Encounter", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("status", "triaged")));

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { observationScope, patientScope, encounterScope }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient with wildcard revinclude
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_revinclude", "*:*"));
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // Verify results
            Assert.NotEmpty(results.Results);

            // Should contain Patient with name=SMARTGivenName1 and gender=male (smart-patient-A matches this criteria)
            var patientResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Patient").ToList();
            Assert.NotEmpty(patientResults);
            Assert.Contains(patientResults, r => r.Resource.ResourceId == "smart-patient-A");

            // Should contain only Observations that match the scope filters (code http://loinc.org|4548-4 and status=final)
            var observationResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Observation").ToList();

            // Observations matching the scope should be present
            Assert.NotEmpty(observationResults);
            Assert.Contains(observationResults, r => r.Resource.ResourceId == "smart-observation-A1");

            // Check Encounter results - should only include those with status=triaged
            var encounterResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Encounter").ToList();

            // If no encounters match both criteria, this should be empty
            Assert.Empty(encounterResults);

            // Verify no resource types outside of scopes are included
            var allowedTypes = new[] { "Patient", "Observation", "Encounter" };
            var actualTypes = results.Results.Select(r => r.Resource.ResourceTypeName).Distinct().ToList();
            foreach (var type in actualTypes)
            {
                Assert.Contains(type, allowedTypes);
            }

            // Verify specific exclusions - resources that would normally be included with wildcard but are filtered by scopes
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "Appointment");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "MedicationRequest");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "Practitioner");
        }

        [Fact]
        public async Task GivenSmartV2MultipleGranularScopesWithSpecificFilters_WhenSearchingPatientsWithSpecificRevIncludes_ThenCorrectResourcesReturnedExcludingSpecificEncounters()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * Test validates complex scenario with multiple granular scopes with specific filters and specific revincludes
             * scopes = patient/Observation.s?code=http://loinc.org|55233-1&status=final
             *          patient/Patient.s?name=SMARTGivenName1&gender=male
             *          patient/Encounter.s?status=finished
             * Search: Patient?_revinclude=Observation:subject&_revinclude=Encounter:subject
             * Expected: Patient with name=SMARTGivenName1 AND gender=male,
             *          Observation with code 55233-1 AND status=final that references the patient,
             *          No Encounters should be returned if none match status=finished
             */
            var observationScope = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));
            var patientScope = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("name", "SMARTGivenName1"), ("gender", "male")));

            // Using Encounter with restrictive filters to potentially exclude encounters
            var encounterScope = new ScopeRestriction("Encounter", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("status", "triaged")));

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { observationScope, patientScope, encounterScope }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient with specific revincludes for Observation and Encounter
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_revinclude", "Observation:subject"));
            query.Add(new Tuple<string, string>("_revinclude", "Encounter:subject"));
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // Verify results
            Assert.NotEmpty(results.Results);

            // Should contain Patient with name=SMARTGivenName1 and gender=male (smart-patient-A matches this criteria)
            var patientResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Patient").ToList();
            Assert.NotEmpty(patientResults);
            Assert.Contains(patientResults, r => r.Resource.ResourceId == "smart-patient-A");

            // Should contain only Observations that match the scope filters (code http://loinc.org|4548-4 and status=final)
            var observationResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Observation").ToList();
            Assert.Single(observationResults);

            // Verify observations match the scope criteria
            // Should only contain Encounters that match the scope filters (status=triaged)
            var encounterResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Encounter").ToList();

            // If no encounters match the restrictive criteria, this should be empty
            Assert.Empty(encounterResults);

            // Verify only explicitly requested resource types are included
            var allowedTypes = new[] { "Patient", "Observation", "Encounter" };
            var actualTypes = results.Results.Select(r => r.Resource.ResourceTypeName).Distinct().ToList();
            foreach (var type in actualTypes)
            {
                Assert.Contains(type, allowedTypes);
            }

            // Verify no other resource types are included
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "Appointment");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "MedicationRequest");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "Practitioner");
        }

        [Fact]
        public async Task GivenSmartV2MultipleGranularScopesWithSpecificFilters_WhenSearchingPatientsWithSpecificRevIncludes_ThenCorrectResourcesReturnedIncludingSpecificEncounters()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            /*
             * Test validates complex scenario with multiple granular scopes with specific filters and specific revincludes
             * scopes = patient/Observation.s?code=http://loinc.org|55233-1&status=final
             *          patient/Patient.s?name=SMARTGivenName1&gender=male
             *          patient/Encounter.s?status=finished
             * Search: Patient?_revinclude=Observation:subject&_revinclude=Encounter:subject
             * Expected: Patient with name=SMARTGivenName1 AND gender=male,
             *          Observation with code 55233-1 AND status=final that references the patient,
             *          No Encounters should be returned if none match status=finished
             */
            var observationScope = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-4"), ("status", "final")));
            var observationScope2 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("code", "http://loinc.org|4548-9")));
            var patientScope = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("name", "SMARTGivenName1"), ("gender", "male")));

            // Using Encounter with restrictive filters to potentially exclude encounters
            var encounterScope = new ScopeRestriction("Encounter", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("status", "finished")));

            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { observationScope, observationScope2, patientScope, encounterScope }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            // Search for Patient with specific revincludes for Observation and Encounter
            var query = new List<Tuple<string, string>>();
            query.Add(new Tuple<string, string>("_revinclude", "Observation:subject"));
            query.Add(new Tuple<string, string>("_revinclude", "Encounter:subject"));
            var results = await _searchService.Value.SearchAsync("Patient", query, CancellationToken.None);

            // Verify results
            Assert.NotEmpty(results.Results);

            // Should contain Patient with name=SMARTGivenName1 and gender=male (smart-patient-A matches this criteria)
            var patientResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Patient").ToList();
            Assert.NotEmpty(patientResults);
            Assert.Contains(patientResults, r => r.Resource.ResourceId == "smart-patient-A");

            // Should contain only Observations that match the scope filters (code http://loinc.org|4548-4 and status=final)
            var observationResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Observation").ToList();
            Assert.Single(observationResults);
            var observationA2result = observationResults.Where(o => o.Resource.ResourceId == "smart-observation-A2");
            Assert.Empty(observationA2result);

            // Should only contain Encounters that match the scope filters (status=triaged)
            var encounterResults = results.Results.Where(r => r.Resource.ResourceTypeName == "Encounter").ToList();

            Assert.NotEmpty(encounterResults);
            Assert.Single(encounterResults);
            Assert.Contains(encounterResults, e => e.Resource.ResourceId == "smart-encounter-A1");

            // Verify only explicitly requested resource types are included
            var allowedTypes = new[] { "Patient", "Observation", "Encounter" };
            var actualTypes = results.Results.Select(r => r.Resource.ResourceTypeName).Distinct().ToList();
            foreach (var type in actualTypes)
            {
                Assert.Contains(type, allowedTypes);
            }

            // Verify no other resource types are included
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "Appointment");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "MedicationRequest");
            Assert.DoesNotContain(results.Results, r => r.Resource.ResourceTypeName == "Practitioner");
        }

        // SMART v2 Granular Scope with Search Prefix Tests
        // Validates that FHIR search prefixes (gt, lt, ge, le, ne, eq, sa, eb, ap) work correctly
        // when used in SMART v2 scope search parameter constraints.
        // Reference: https://hl7.org/fhir/R4/search.html#prefix

        [Fact]
        public async Task GivenSmartV2ScopeWithGtPrefix_WhenSearching_ThenOnlyMatchingResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=gt1980-01-01
            // smart-patient-A has birthDate 1981-07-02 which is > 1980-01-01
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "gt1980-01-01")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Single(results.Results);
            Assert.Equal("smart-patient-A", results.Results.First().Resource.ResourceId);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithGtPrefixNoMatch_WhenSearching_ThenNoResultsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=gt2000-01-01
            // smart-patient-A has birthDate 1981-07-02 which is NOT > 2000-01-01
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "gt2000-01-01")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Empty(results.Results);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithLtPrefix_WhenSearching_ThenOnlyMatchingResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=lt2000-01-01
            // smart-patient-A has birthDate 1981-07-02 which is < 2000-01-01
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "lt2000-01-01")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Single(results.Results);
            Assert.Equal("smart-patient-A", results.Results.First().Resource.ResourceId);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithLtPrefixNoMatch_WhenSearching_ThenNoResultsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=lt1970-01-01
            // smart-patient-A has birthDate 1981-07-02 which is NOT < 1970-01-01
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "lt1970-01-01")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Empty(results.Results);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithGePrefix_WhenSearching_ThenOnlyMatchingResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=ge1981-07-02
            // smart-patient-A has birthDate 1981-07-02 which is >= 1981-07-02 (exact match)
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "ge1981-07-02")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Single(results.Results);
            Assert.Equal("smart-patient-A", results.Results.First().Resource.ResourceId);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithLePrefix_WhenSearching_ThenOnlyMatchingResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=le1981-07-02
            // smart-patient-A has birthDate 1981-07-02 which is <= 1981-07-02 (exact match)
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "le1981-07-02")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Single(results.Results);
            Assert.Equal("smart-patient-A", results.Results.First().Resource.ResourceId);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithLePrefixNoMatch_WhenSearching_ThenNoResultsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=le1970-01-01
            // smart-patient-A has birthDate 1981-07-02 which is NOT <= 1970-01-01
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "le1970-01-01")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Empty(results.Results);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithNePrefix_WhenSearching_ThenOnlyMatchingResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=ne2000-01-01
            // smart-patient-A has birthDate 1981-07-02 which is != 2000-01-01
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "ne2000-01-01")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Single(results.Results);
            Assert.Equal("smart-patient-A", results.Results.First().Resource.ResourceId);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithNePrefixNoMatch_WhenSearching_ThenNoResultsReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=ne1981-07-02
            // smart-patient-A has birthDate 1981-07-02 which IS equal, so ne excludes it
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "ne1981-07-02")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Empty(results.Results);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithEqPrefix_WhenSearching_ThenOnlyMatchingResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=eq1981-07-02
            // smart-patient-A has birthDate 1981-07-02 which equals 1981-07-02
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "eq1981-07-02")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Single(results.Results);
            Assert.Equal("smart-patient-A", results.Results.First().Resource.ResourceId);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithSaPrefix_WhenSearching_ThenOnlyMatchingResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=sa1980-01-01
            // sa = "starts after" - value starts after the specified value
            // smart-patient-A has birthDate 1981-07-02 which starts after 1980-01-01
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "sa1980-01-01")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Single(results.Results);
            Assert.Equal("smart-patient-A", results.Results.First().Resource.ResourceId);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithEbPrefix_WhenSearching_ThenOnlyMatchingResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=eb2000-01-01
            // eb = "ends before" - value ends before the specified value
            // smart-patient-A has birthDate 1981-07-02 which ends before 2000-01-01
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "eb2000-01-01")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Single(results.Results);
            Assert.Equal("smart-patient-A", results.Results.First().Resource.ResourceId);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithApPrefix_WhenSearching_ThenOnlyMatchingResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Patient.s?birthdate=ap1981-07-02
            // ap = "approximately" - value is approximately the specified value (within 10%)
            // smart-patient-A has birthDate 1981-07-02 which approximately equals 1981-07-02
            var scopeRestriction = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("birthdate", "ap1981-07-02")));
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Patient", null, CancellationToken.None);
            Assert.Single(results.Results);
            Assert.Equal("smart-patient-A", results.Results.First().Resource.ResourceId);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithPrefixOnObservationDate_WhenSearching_ThenOnlyMatchingResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Observation.s?date=gt2000-01-01 patient/Patient.s
            // Observations have effectiveDateTime: 2008-04-10 (smart-observation-A1) and 1977-09-01 (smart-observation-A2)
            // Only smart-observation-A1 (2008-04-10) is > 2000-01-01
            var scopeRestriction1 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("date", "gt2000-01-01")));
            var scopeRestriction2 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient");
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.Single(results.Results);
            Assert.Equal("smart-observation-A1", results.Results.First().Resource.ResourceId);
        }

        [Fact]
        public async Task GivenSmartV2ScopeWithLtPrefixOnObservationDate_WhenSearching_ThenOnlyMatchingResourcesReturned()
        {
            Assert.SkipWhen(
                ModelInfoProvider.Instance.Version != FhirSpecification.R4 &&
                ModelInfoProvider.Instance.Version != FhirSpecification.R4B,
                "This test is only valid for R4 and R4B");

            // scope = patient/Observation.s?date=lt2000-01-01 patient/Patient.s
            // Observations have effectiveDateTime: 2008-04-10 (smart-observation-A1) and 1977-09-01 (smart-observation-A2)
            // Only smart-observation-A2 (1977-09-01) is < 2000-01-01
            var scopeRestriction1 = new ScopeRestriction("Observation", Core.Features.Security.DataActions.Search, "patient", CreateSearchParams(("date", "lt2000-01-01")));
            var scopeRestriction2 = new ScopeRestriction("Patient", Core.Features.Security.DataActions.Search, "patient");
            ConfigureFhirRequestContext(_contextAccessor, new List<ScopeRestriction>() { scopeRestriction1, scopeRestriction2 }, true);
            _contextAccessor.RequestContext.AccessControlContext.CompartmentId = "smart-patient-A";
            _contextAccessor.RequestContext.AccessControlContext.CompartmentResourceType = "Patient";

            var results = await _searchService.Value.SearchAsync("Observation", null, CancellationToken.None);
            Assert.Single(results.Results);
            Assert.Equal("smart-observation-A2", results.Results.First().Resource.ResourceId);
        }
    }
}
