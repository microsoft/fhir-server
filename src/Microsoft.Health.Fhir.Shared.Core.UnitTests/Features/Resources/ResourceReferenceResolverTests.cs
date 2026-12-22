// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using Hl7.Fhir.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Core.Features.Security.Authorization;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Resources;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Security;
using Microsoft.Health.Fhir.Core.Features.Security.Authorization;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using static Hl7.Fhir.Model.Bundle;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Resources
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.DomainLogicValidation)]
    public class ResourceReferenceResolverTests
    {
        private readonly ISearchService _searchService = Substitute.For<ISearchService>();
        private readonly IAuthorizationService<DataActions> _authorizationService = Substitute.For<IAuthorizationService<DataActions>>();
        private readonly RequestContextAccessor<IFhirRequestContext> _requestContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
        private readonly ResourceReferenceResolver _referenceResolver;

        public ResourceReferenceResolverTests()
        {
            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<DataActions>());
            _referenceResolver = new ResourceReferenceResolver(_searchService, new TestQueryStringParser(), _authorizationService, _requestContextAccessor, Substitute.For<ILogger<ResourceReferenceResolver>>());
        }

        public static IEnumerable<object[]> SmartScopeCases()
        {
            // Request resource type, granted scopes, whether the Patient lookup is allowed.
            yield return new object[] { KnownResourceTypes.Observation, new[] { (KnownResourceTypes.Observation, DataActions.Create), (KnownResourceTypes.Patient, DataActions.Search) }, true };
            yield return new object[] { KnownResourceTypes.Observation, new[] { (KnownResourceTypes.Observation, DataActions.Create | DataActions.Search) }, false };
            yield return new object[] { null, new[] { (KnownResourceTypes.Observation, DataActions.Create | DataActions.Search) }, false };
            yield return new object[] { null, new[] { (KnownResourceTypes.Patient, DataActions.Search) }, true };
        }

        [Fact]
        public async Task GivenAConditionalReference_WhenAuthorizing_ThenTheSearchedResourceTypeIsAuthorizedAndTheRequestTypeIsRestored()
        {
            var requestContext = CreateRequestContext(KnownResourceTypes.Observation);
            _requestContextAccessor.RequestContext.Returns(requestContext);

            string authorizedResourceType = null;
            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(ci =>
            {
                authorizedResourceType = requestContext.ResourceType;
                return ci.Arg<DataActions>();
            });

            var searchResult = new SearchResult(new[] { GetMockSearchEntry("123", KnownResourceTypes.Patient) }, null, null, new Tuple<string, string>[0]);
            _searchService.SearchAsync("Patient", Arg.Any<IReadOnlyList<Tuple<string, string>>>(), CancellationToken.None).Returns(searchResult);

            var observation = new Observation { Subject = new ResourceReference("Patient?identifier=12345") };
            await _referenceResolver.ResolveReferencesAsync(observation, new Dictionary<string, (string resourceId, string resourceType)>(), KnownResourceTypes.Observation, CancellationToken.None);

            Assert.Equal(KnownResourceTypes.Patient, authorizedResourceType);
            Assert.Equal(KnownResourceTypes.Observation, requestContext.ResourceType);
            Assert.Equal("Patient/123", observation.Subject.Reference);
        }

        [Theory]
        [MemberData(nameof(SmartScopeCases))]
        public async Task GivenSmartScopes_WhenResolvingAConditionalReference_ThenScopesForTheSearchedResourceTypeApply(string requestResourceType, (string Resource, DataActions Actions)[] scopes, bool expectAllowed)
        {
            var requestContext = CreateRequestContext(requestResourceType);
            requestContext.Principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new System.Security.Claims.Claim("roles", "smartWriter") }));
            requestContext.AccessControlContext.ApplyFineGrainedAccessControl = true;
            foreach ((string resource, DataActions actions) in scopes)
            {
                requestContext.AccessControlContext.AllowedResourceActions.Add(new ScopeRestriction(resource, actions, "user1"));
            }

            _requestContextAccessor.RequestContext.Returns(requestContext);

            var authorizationConfiguration = new AuthorizationConfiguration { RolesClaim = "roles" };
            authorizationConfiguration.Roles = new List<Role> { new Role("smartWriter", DataActions.Read | DataActions.Search | DataActions.Create | DataActions.Write, "/") };
            var resolver = new ResourceReferenceResolver(
                _searchService,
                new TestQueryStringParser(),
                new RoleBasedFhirAuthorizationService(authorizationConfiguration, _requestContextAccessor),
                _requestContextAccessor,
                Substitute.For<ILogger<ResourceReferenceResolver>>());

            var searchResult = new SearchResult(new[] { GetMockSearchEntry("123", KnownResourceTypes.Patient) }, null, null, new Tuple<string, string>[0]);
            _searchService.SearchAsync("Patient", Arg.Any<IReadOnlyList<Tuple<string, string>>>(), CancellationToken.None).Returns(searchResult);

            var observation = new Observation { Subject = new ResourceReference("Patient?identifier=12345") };
            Task resolve = resolver.ResolveReferencesAsync(observation, new Dictionary<string, (string resourceId, string resourceType)>(), KnownResourceTypes.Observation, CancellationToken.None);

            if (expectAllowed)
            {
                await resolve;
                Assert.Equal("Patient/123", observation.Subject.Reference);
            }
            else
            {
                await Assert.ThrowsAsync<UnauthorizedFhirActionException>(() => resolve);
                Assert.Empty(_searchService.ReceivedCalls());
            }

            Assert.Equal(requestResourceType, requestContext.ResourceType);
        }

        [Theory]
        [InlineData(DataActions.None)]
        [InlineData(DataActions.Write | DataActions.Create | DataActions.Update)]
        [InlineData(DataActions.ReadById | DataActions.Export)]
        public async Task GivenAConditionalReference_WhenCallerHasNoSearchPermission_ThenUnauthorizedFhirActionExceptionIsThrownWithoutSearching(DataActions grantedActions)
        {
            SetGrantedActions(grantedActions);

            var bundle = Samples.GetJsonSample("Bundle-TransactionWithConditionalReferenceInResourceBody").ToPoco<Hl7.Fhir.Model.Bundle>();
            var referenceIdDictionary = new Dictionary<string, (string resourceId, string resourceType)>();

            foreach (var entry in bundle.Entry)
            {
                await Assert.ThrowsAsync<UnauthorizedFhirActionException>(() => _referenceResolver.ResolveReferencesAsync(entry.Resource, referenceIdDictionary, entry.Request?.Url, CancellationToken.None));
                Assert.Equal("Patient?identifier=12345", entry.Resource.GetAllChildren<ResourceReference>().First().Reference);
            }

            Assert.Empty(_searchService.ReceivedCalls());
            Assert.Empty(referenceIdDictionary);
        }

        [Fact]
        public async Task GivenAConditionalQuery_WhenCallerHasNoSearchPermission_ThenGetExistingResourceIdThrowsWithoutSearching()
        {
            SetGrantedActions(DataActions.Write | DataActions.Create);

            await Assert.ThrowsAsync<UnauthorizedFhirActionException>(() => _referenceResolver.GetExistingResourceId("Patient?identifier=12345", "Patient", "identifier=12345", CancellationToken.None));

            Assert.Empty(_searchService.ReceivedCalls());
        }

        [Fact]
        public async Task GivenLiteralAndIntraBundleReferences_WhenCallerHasNoSearchPermission_ThenReferencesAreResolvedWithoutSearching()
        {
            SetGrantedActions(DataActions.Write | DataActions.Create);

            var observation = new Observation
            {
                Subject = new ResourceReference("urn:uuid:88f151c0-a954-468a-88ba-b5ac2b9f0c55"),
                Performer = new List<ResourceReference> { new ResourceReference("Practitioner/abc") },
            };

            var referenceIdDictionary = new Dictionary<string, (string resourceId, string resourceType)>
            {
                { "urn:uuid:88f151c0-a954-468a-88ba-b5ac2b9f0c55", ("123", KnownResourceTypes.Patient) },
            };

            int resolvedReferences = await _referenceResolver.ResolveReferencesAsync(observation, referenceIdDictionary, KnownResourceTypes.Observation, CancellationToken.None);

            Assert.Equal(1, resolvedReferences);
            Assert.Equal("Patient/123", observation.Subject.Reference);
            Assert.Equal("Practitioner/abc", observation.Performer.Single().Reference);
            Assert.Empty(_searchService.ReceivedCalls());
            await _authorizationService.DidNotReceiveWithAnyArgs().CheckAccess(default, default);
        }

        [Theory]
        [InlineData(DataActions.Read)]
        [InlineData(DataActions.Search)]
        public async Task GivenAConditionalReference_WhenCallerHasSearchPermission_ThenReferenceIsResolved(DataActions grantedActions)
        {
            SetGrantedActions(grantedActions);

            var bundle = Samples.GetJsonSample("Bundle-TransactionWithConditionalReferenceInResourceBody").ToPoco<Hl7.Fhir.Model.Bundle>();

            var searchResult = new SearchResult(new[] { GetMockSearchEntry("123", KnownResourceTypes.Patient) }, null, null, new Tuple<string, string>[0]);
            _searchService.SearchAsync("Patient", Arg.Any<IReadOnlyList<Tuple<string, string>>>(), CancellationToken.None).Returns(searchResult);

            var referenceIdDictionary = new Dictionary<string, (string resourceId, string resourceType)>();

            foreach (var entry in bundle.Entry)
            {
                await _referenceResolver.ResolveReferencesAsync(entry.Resource, referenceIdDictionary, entry.Request?.Url, CancellationToken.None);

                Assert.Equal("Patient/123", entry.Resource.GetAllChildren<ResourceReference>().First().Reference);
            }
        }

        [Fact]
        public async Task GivenATransactionBundleWithIdentifierReferences_WhenResolved_ThenReferencesValuesAreNotUpdated()
        {
            var observation = new Observation
            {
                Subject = new ResourceReference
                {
                    Identifier = new Identifier("https://example.com", "12345"),
                },
            };

            var bundle = new Hl7.Fhir.Model.Bundle
            {
                Entry = new List<EntryComponent>
                {
                    new EntryComponent
                    {
                        Resource = observation,
                    },
                },
            };

            var referenceIdDictionary = new Dictionary<string, (string resourceId, string resourceType)>();

            foreach (var entry in bundle.Entry)
            {
                var references = entry.Resource.GetAllChildren<ResourceReference>().ToList();

                // Asserting the conditional reference value before resolution
                Assert.Null(references.First().Reference);
                var requestUrl = (entry.Request != null) ? entry.Request.Url : null;
                await _referenceResolver.ResolveReferencesAsync(entry.Resource, referenceIdDictionary, requestUrl, CancellationToken.None);

                // Asserting the resolved reference value after resolution
                Assert.Null(references.First().Reference);
            }
        }

        [Fact]
        public async Task GivenATransactionBundleWithConditionalReferences_WhenResolved_ThenReferencesValuesAreUpdatedCorrectly()
        {
            var requestBundle = Samples.GetJsonSample("Bundle-TransactionWithConditionalReferenceInResourceBody");
            var bundle = requestBundle.ToPoco<Hl7.Fhir.Model.Bundle>();

            SearchResultEntry mockSearchEntry = GetMockSearchEntry("123", KnownResourceTypes.Patient);

            var searchResult = new SearchResult(new[] { mockSearchEntry }, null, null, new Tuple<string, string>[0]);
            _searchService.SearchAsync("Patient", Arg.Any<IReadOnlyList<Tuple<string, string>>>(), CancellationToken.None).Returns(searchResult);

            var referenceIdDictionary = new Dictionary<string, (string resourceId, string resourceType)>();

            foreach (var entry in bundle.Entry)
            {
                var references = entry.Resource.GetAllChildren<ResourceReference>().ToList();

                // Asserting the conditional reference value before resolution
                Assert.Equal("Patient?identifier=12345", references.First().Reference);

                var requestUrl = (entry.Request != null) ? entry.Request.Url : null;
                await _referenceResolver.ResolveReferencesAsync(entry.Resource, referenceIdDictionary, requestUrl, CancellationToken.None);

                // Asserting the resolved reference value after resolution
                Assert.Equal("Patient/123", references.First().Reference);
            }
        }

        [Fact]
        public async Task GivenATransactionBundleWithConditionalReferences_WhenNotResolved_ThenRequestNotValidExceptionShouldBeThrown()
        {
            var requestBundle = Samples.GetJsonSample("Bundle-TransactionWithConditionalReferenceInResourceBody");
            var bundle = requestBundle.ToPoco<Hl7.Fhir.Model.Bundle>();

            IEnumerable<SearchResultEntry> searchResultEntries = Enumerable.Empty<SearchResultEntry>();

            var expectedMessage = "Given conditional reference 'Patient?identifier=12345' does not resolve to a resource.";

            var searchResult = new SearchResult(searchResultEntries, null, null, new Tuple<string, string>[0]);
            _searchService.SearchAsync("Patient", Arg.Any<IReadOnlyList<Tuple<string, string>>>(), CancellationToken.None).Returns(searchResult);

            var referenceIdDictionary = new Dictionary<string, (string resourceId, string resourceType)>();
            foreach (var entry in bundle.Entry)
            {
                var requestUrl = (entry.Request != null) ? entry.Request.Url : null;
                var exception = await Assert.ThrowsAsync<RequestNotValidException>(() => _referenceResolver.ResolveReferencesAsync(entry.Resource, referenceIdDictionary, requestUrl, CancellationToken.None));
                Assert.Equal(exception.Message, expectedMessage);
            }
        }

        [Fact]
        public async Task GivenATransactionBundleWithConditionalReferences_WhenResolvedToMultipleResources_ThenRequestNotValidExceptionShouldBeThrown()
        {
            var requestBundle = Samples.GetJsonSample("Bundle-TransactionWithConditionalReferenceInResourceBody");
            var bundle = requestBundle.ToPoco<Hl7.Fhir.Model.Bundle>();

            SearchResultEntry mockSearchEntry = GetMockSearchEntry("123", KnownResourceTypes.Patient);
            SearchResultEntry mockSearchEntry1 = GetMockSearchEntry("123", KnownResourceTypes.Patient);

            var expectedMessage = "Given conditional reference 'Patient?identifier=12345' resolved to multiple resources.";

            var searchResult = new SearchResult(new[] { mockSearchEntry, mockSearchEntry1 }, null, null, new Tuple<string, string>[0]);
            _searchService.SearchAsync("Patient", Arg.Any<IReadOnlyList<Tuple<string, string>>>(), CancellationToken.None).Returns(searchResult);

            var referenceIdDictionary = new Dictionary<string, (string resourceId, string resourceType)>();
            foreach (var entry in bundle.Entry)
            {
                var requestUrl = (entry.Request != null) ? entry.Request.Url : null;
                var exception = await Assert.ThrowsAsync<RequestNotValidException>(() => _referenceResolver.ResolveReferencesAsync(entry.Resource, referenceIdDictionary, requestUrl, CancellationToken.None));
                Assert.Equal(exception.Message, expectedMessage);
            }
        }

        [Fact]
        public async Task GivenATransactionBundleWithInvalidResourceTypeInReference_WhenExecuted_ThenRequestNotValidExceptionShouldBeThrown()
        {
            var requestBundle = Samples.GetJsonSample("Bundle-TransactionWithInvalidResourceType");
            var bundle = requestBundle.ToPoco<Hl7.Fhir.Model.Bundle>();

            var expectedMessage = "Resource type 'Patientt' in the reference 'Patientt?identifier=12345' is not supported.";

            var referenceIdDictionary = new Dictionary<string, (string resourceId, string resourceType)>();
            foreach (var entry in bundle.Entry)
            {
                var requestUrl = (entry.Request != null) ? entry.Request.Url : null;
                var exception = await Assert.ThrowsAsync<RequestNotValidException>(() => _referenceResolver.ResolveReferencesAsync(entry.Resource, referenceIdDictionary, requestUrl, CancellationToken.None));
                Assert.Equal(exception.Message, expectedMessage);
            }
        }

        private void SetGrantedActions(DataActions grantedActions)
        {
            _authorizationService.CheckAccess(Arg.Any<DataActions>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<DataActions>() & grantedActions);
        }

        private static FhirRequestContext CreateRequestContext(string resourceType)
        {
            return new FhirRequestContext(
                method: "POST",
                uriString: "https://localhost/Observation",
                baseUriString: "https://localhost/",
                correlationId: "correlationId",
                requestHeaders: new Dictionary<string, StringValues>(),
                responseHeaders: new Dictionary<string, StringValues>())
            {
                ResourceType = resourceType,
            };
        }

        private static SearchResultEntry GetMockSearchEntry(string resourceId, string resourceType)
        {
            return new SearchResultEntry(
               new ResourceWrapper(
                   resourceId,
                   "1",
                   resourceType,
                   new RawResource("data", FhirResourceFormat.Json, isMetaSet: false),
                   null,
                   DateTimeOffset.MinValue,
                   false,
                   null,
                   null,
                   null));
        }
    }
}
