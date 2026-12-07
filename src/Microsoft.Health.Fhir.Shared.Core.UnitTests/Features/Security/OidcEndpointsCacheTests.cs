// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Security;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Security
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Security)]
    public class OidcEndpointsCacheTests
    {
        private const string Authority = "https://login.microsoftonline.com/tenant-id";
        private const string DiscoveryUrl = Authority + "/.well-known/openid-configuration";

        [Theory]
        [InlineData(@"{ ""authorization_endpoint"": ""https://idp/authorize"", ""token_endpoint"": ""https://idp/token"", ""issuer"": ""https://idp"", ""jwks_uri"": ""https://idp/keys"" }", "https://idp/authorize", "https://idp/token", "https://idp", "https://idp/keys", true)]
        [InlineData(@"{}", Authority + "/oauth2/v2.0/authorize", Authority + "/oauth2/v2.0/token", Authority + "/v2.0", Authority + "/discovery/v2.0/keys", false)] // no endpoints in the document
        [InlineData(null, Authority + "/oauth2/v2.0/authorize", Authority + "/oauth2/v2.0/token", Authority + "/v2.0", Authority + "/discovery/v2.0/keys", false)] // 404
        public async Task GivenADiscoveryResponse_WhenEndpointsAreRead_ThenTheDocumentIsUsedOrTheEntraIdPatternIsTheFallback(
            string discoveryDocument, string authorizationEndpoint, string tokenEndpoint, string issuer, string jwksUri, bool isDiscovered)
        {
            StubHttpMessageHandler handler = discoveryDocument == null ? StubHttpMessageHandler.NotFound : StubHttpMessageHandler.Json((DiscoveryUrl, discoveryDocument));
            OidcEndpointsCache cache = TestOidcEndpointsCache.Create(Security(Authority), handler: handler);

            OidcEndpoints endpoints = await cache.GetEndpointsAsync(Authority);

            Assert.Equal(new OidcEndpoints(new Uri(authorizationEndpoint), new Uri(tokenEndpoint), issuer, jwksUri, isDiscovered), endpoints);
            Assert.Equal([new Uri(DiscoveryUrl)], handler.Requests);
        }

        [Theory]
        [InlineData(Authority + "/", Authority, 1)] // same authority, written differently
        [InlineData(Authority, "https://smart.example.com", 2)]
        public async Task GivenTheAuthenticationAndSmartAuthorities_WhenEndpointsAreRead_ThenEachDistinctAuthorityIsDiscoveredOnce(
            string authenticationAuthority, string smartAuthority, int expectedDiscoveries)
        {
            StubHttpMessageHandler handler = StubHttpMessageHandler.NotFound;
            OidcEndpointsCache cache = TestOidcEndpointsCache.Create(
                Security(authenticationAuthority),
                new SmartIdentityProviderConfiguration { Authority = smartAuthority },
                handler);

            OidcEndpoints authentication = await cache.GetEndpointsAsync(authenticationAuthority);
            OidcEndpoints smart = await cache.GetEndpointsAsync(smartAuthority + "/");

            Assert.Equal(new Uri(authenticationAuthority.TrimEnd('/') + "/oauth2/v2.0/token"), authentication.TokenEndpoint);
            Assert.Equal(new Uri(smartAuthority + "/oauth2/v2.0/token"), smart.TokenEndpoint);
            Assert.Equal(expectedDiscoveries, handler.Requests.Count);
        }

        [Fact]
        public async Task GivenAnAuthorityThatIsNotConfigured_WhenEndpointsAreRead_ThenItIsRejected()
        {
            OidcEndpointsCache cache = TestOidcEndpointsCache.Create(Security(Authority));

            await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetEndpointsAsync("https://other.example.com"));
        }

        [Fact]
        public async Task GivenAnInvalidSmartAuthority_WhenEndpointsAreRead_ThenOnlyThatAuthorityFails()
        {
            OidcEndpointsCache cache = TestOidcEndpointsCache.Create(Security(Authority), new SmartIdentityProviderConfiguration { Authority = "not-a-url" });

            await Assert.ThrowsAsync<UriFormatException>(() => cache.GetEndpointsAsync("not-a-url"));
            Assert.Equal(new Uri(Authority + "/oauth2/v2.0/token"), (await cache.GetEndpointsAsync(Authority)).TokenEndpoint);
        }

        private static SecurityConfiguration Security(string authority) =>
            new() { Authentication = new AuthenticationConfiguration { Authority = authority } };
    }
}
