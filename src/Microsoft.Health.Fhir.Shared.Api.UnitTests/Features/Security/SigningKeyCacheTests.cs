// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Api.Features.Security;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Microsoft.Health.Fhir.Api.UnitTests.Features.Security
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Security)]
    public class SigningKeyCacheTests
    {
        private const string Authority = "https://idp.example.com";

        [Fact]
        public async Task GivenADiscoveredJwksUri_WhenKeysAreRead_ThenTheyComeFromThatUriAndDiscoveryRunsOnce()
        {
            // Arrange: the keys are published somewhere other than the Entra ID pattern, so only the discovery document can point there.
            using RSA rsa = RSA.Create(2048);
            RSAParameters key = rsa.ExportParameters(false);
            string jwks = $@"{{ ""keys"": [ {{ ""kty"": ""RSA"", ""use"": ""sig"", ""kid"": ""key-1"", ""n"": ""{Base64UrlEncoder.Encode(key.Modulus)}"", ""e"": ""{Base64UrlEncoder.Encode(key.Exponent)}"" }} ] }}";
            StubHttpMessageHandler handler = StubHttpMessageHandler.Json(
                (Authority + "/.well-known/openid-configuration", @"{ ""authorization_endpoint"": ""https://idp.example.com/a"", ""token_endpoint"": ""https://idp.example.com/t"", ""jwks_uri"": ""https://keys.example.com/jwks"" }"),
                ("https://keys.example.com/jwks", jwks));
            SecurityConfiguration security = Security(Authority);
            var cache = new SigningKeyCache(TestOidcEndpointsCache.Create(security, handler: handler), handler.ToFactory(), Options.Create(security), NullLogger<SigningKeyCache>.Instance);

            // Act
            IReadOnlyCollection<SecurityKey> keys = await cache.GetAsync();
            await cache.GetAsync();

            // Assert
            Assert.Equal("key-1", Assert.Single(keys).KeyId);
            Assert.Equal([new Uri(Authority + "/.well-known/openid-configuration"), new Uri("https://keys.example.com/jwks")], handler.Requests);
        }

        [Fact]
        public async Task GivenDiscoveryFailedForTheCachedEndpoints_WhenKeysAreRead_ThenDiscoveryRunsAgainAndTheEntraIdFallbackIsNeverUsedForKeys()
        {
            // Arrange: the first discovery fails (the endpoints cache keeps the Entra ID fallback); the second succeeds.
            string jwks = @"{ ""keys"": [] }";
            int discoveries = 0;
            var handler = new StubHttpMessageHandler(request => request.RequestUri.AbsolutePath.EndsWith("openid-configuration", StringComparison.Ordinal)
                ? (++discoveries == 1
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(@"{ ""authorization_endpoint"": ""https://idp.example.com/a"", ""token_endpoint"": ""https://idp.example.com/t"", ""jwks_uri"": ""https://keys.example.com/jwks"" }"))
                : Json(jwks));
            SecurityConfiguration security = Security(Authority);
            var cache = new SigningKeyCache(TestOidcEndpointsCache.Create(security, handler: handler), handler.ToFactory(), Options.Create(security), NullLogger<SigningKeyCache>.Instance);

            // Act
            IReadOnlyCollection<SecurityKey> keys = await cache.GetAsync();

            // Assert
            Assert.NotNull(keys);
            Assert.Equal(new Uri("https://keys.example.com/jwks"), handler.Requests.Last());
            Assert.DoesNotContain(new Uri(Authority + "/discovery/v2.0/keys"), handler.Requests);
        }

        [Fact]
        public async Task GivenDiscoveryKeepsFailing_WhenKeysAreRead_ThenThereAreNoKeysRatherThanEntraIdFallbackKeys()
        {
            StubHttpMessageHandler handler = StubHttpMessageHandler.NotFound;
            SecurityConfiguration security = Security(Authority);
            var cache = new SigningKeyCache(TestOidcEndpointsCache.Create(security, handler: handler), handler.ToFactory(), Options.Create(security), NullLogger<SigningKeyCache>.Instance);

            Assert.Null(await cache.GetAsync());
            Assert.DoesNotContain(new Uri(Authority + "/discovery/v2.0/keys"), handler.Requests);
        }

        [Fact]
        public async Task GivenNoAuthority_WhenKeysAreRead_ThenThereAreNoKeysAndNothingIsFetched()
        {
            StubHttpMessageHandler handler = StubHttpMessageHandler.NotFound;
            SecurityConfiguration security = Security(null);
            var cache = new SigningKeyCache(TestOidcEndpointsCache.Create(security, handler: handler), handler.ToFactory(), Options.Create(security), NullLogger<SigningKeyCache>.Instance);

            Assert.Empty(await cache.GetAsync());
            Assert.Empty(handler.Requests);
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        private static SecurityConfiguration Security(string authority) =>
            new() { Authentication = new AuthenticationConfiguration { Authority = authority } };
    }
}
