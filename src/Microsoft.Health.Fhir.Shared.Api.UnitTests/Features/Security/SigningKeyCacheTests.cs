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
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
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
        private const string DiscoveryUrl = Authority + "/.well-known/openid-configuration";

        [Fact]
        public async Task GivenADiscoveryDocumentWithOnlyAJwksUri_WhenKeysAreRead_ThenTheyComeFromThatUri()
        {
            // Arrange: no authorization or token endpoint, which signing keys don't need.
            StubHttpMessageHandler handler = StubHttpMessageHandler.Json(
                (DiscoveryUrl, @"{ ""issuer"": ""https://idp.example.com"", ""jwks_uri"": ""https://keys.example.com/jwks"" }"),
                ("https://keys.example.com/jwks", Jwks("key-1")));
            SigningKeyCache cache = CreateCache(Authority, handler);

            // Act
            IReadOnlyCollection<SecurityKey> keys = await cache.GetAsync();
            await cache.GetAsync();

            // Assert
            Assert.Equal("key-1", Assert.Single(keys).KeyId);
            Assert.Equal([new Uri(DiscoveryUrl), new Uri("https://keys.example.com/jwks")], handler.Requests);
        }

        [Fact]
        public async Task GivenTheJwksUriMoved_WhenTheKeysAreReloaded_ThenTheDiscoveryDocumentIsReadAgainAndTheNewUriIsUsed()
        {
            // Arrange
            var time = new FakeTimeProvider();
            int discoveries = 0;
            var handler = new StubHttpMessageHandler(request => request.RequestUri == new Uri(DiscoveryUrl)
                ? Json($@"{{ ""jwks_uri"": ""https://keys.example.com/jwks-{++discoveries}"" }}")
                : Json(Jwks(request.RequestUri.AbsolutePath.TrimStart('/'))));
            SigningKeyCache cache = CreateCache(Authority, handler, time);
            Assert.Equal("jwks-1", Assert.Single(await cache.GetAsync()).KeyId);

            // Act
            time.Advance(SigningKeyCache.Expiry);
            await cache.GetAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Assert.Single(await cache.GetAsync()).KeyId != "jwks-2")
            {
                await Task.Delay(10, timeout.Token);
            }

            // Assert
            Assert.Equal(new Uri("https://keys.example.com/jwks-2"), handler.Requests.Last());
        }

        [Theory]
        [InlineData("http://idp.example.com", "https://keys.example.com/jwks")]
        [InlineData(Authority, "http://keys.example.com/jwks")]
        public async Task GivenADocumentNotServedOverHttps_WhenKeysAreRead_ThenThereAreNoKeysAndTheKeysAreNotFetched(string authority, string jwksUri)
        {
            StubHttpMessageHandler handler = StubHttpMessageHandler.Json(
                (authority + "/.well-known/openid-configuration", $@"{{ ""jwks_uri"": ""{jwksUri}"" }}"),
                (jwksUri, Jwks("key-1")));
            SigningKeyCache cache = CreateCache(authority, handler);

            Assert.Null(await cache.GetAsync());
            Assert.DoesNotContain(new Uri(jwksUri), handler.Requests);
        }

        [Fact]
        public async Task GivenDiscoveryFails_WhenKeysAreRead_ThenThereAreNoKeysRatherThanEntraIdFallbackKeys()
        {
            StubHttpMessageHandler handler = StubHttpMessageHandler.NotFound;
            SigningKeyCache cache = CreateCache(Authority, handler);

            Assert.Null(await cache.GetAsync());
            Assert.Equal([new Uri(DiscoveryUrl)], handler.Requests);
        }

        [Fact]
        public async Task GivenNoAuthority_WhenKeysAreRead_ThenThereAreNoKeysAndNothingIsFetched()
        {
            StubHttpMessageHandler handler = StubHttpMessageHandler.NotFound;
            SigningKeyCache cache = CreateCache(null, handler);

            Assert.Empty(await cache.GetAsync());
            Assert.Empty(handler.Requests);
        }

        private static SigningKeyCache CreateCache(string authority, StubHttpMessageHandler handler, TimeProvider timeProvider = null) =>
            new(
                handler.ToFactory(),
                Options.Create(new SecurityConfiguration { Authentication = new AuthenticationConfiguration { Authority = authority } }),
                NullLogger<SigningKeyCache>.Instance,
                timeProvider);

        private static string Jwks(string keyId)
        {
            using RSA rsa = RSA.Create(2048);
            RSAParameters key = rsa.ExportParameters(false);
            return $@"{{ ""keys"": [ {{ ""kty"": ""RSA"", ""use"": ""sig"", ""kid"": ""{keyId}"", ""n"": ""{Base64UrlEncoder.Encode(key.Modulus)}"", ""e"": ""{Base64UrlEncoder.Encode(key.Exponent)}"" }} ] }}";
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
