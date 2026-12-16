// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.IdentityModel.Tokens.Jwt;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Operations.ConvertData;
using Microsoft.Health.Fhir.Core.Features.Operations.ConvertData.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Operations.ConvertData
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Operations)]
    public class ContainerRegistryTokenCacheTests
    {
        private const string Registry = "test.azurecr.io";

        private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        private readonly IContainerRegistryTokenProvider _tokenProvider = Substitute.For<IContainerRegistryTokenProvider>();

        [Theory]
        [InlineData(Registry, 60, false, "loaded")]
        [InlineData("TEST.azurecr.io", 60, false, "loaded")] // registry names match case-insensitively
        [InlineData(Registry, 3, false, "fetched")] // within 5 minutes of the token's expiry
        [InlineData(Registry, 60, true, "fetched")] // the token failed to load
        [InlineData("other.azurecr.io", 60, false, "fetched")] // not a configured registry
        public async Task GivenARegistry_WhenRunningWithItsToken_ThenAValidLoadedTokenIsUsedOtherwiseOneIsFetched(
            string registry, int loadedTokenMinutes, bool loadFails, string expectedToken)
        {
            // Arrange
            string loaded = BearerToken(_time.GetUtcNow().AddMinutes(loadedTokenMinutes));
            int calls = 0;
            _tokenProvider.GetTokenAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => ++calls == 1
                ? (loadFails ? throw new InvalidOperationException("token request failed") : loaded)
                : "fetched");
            ContainerRegistryTokenCache cache = CreateCache();

            // Act
            string token = await cache.ExecuteWithTokenAsync(registry, Task.FromResult, CancellationToken.None);

            // Assert
            Assert.Equal(expectedToken == "loaded" ? loaded : expectedToken, token);
        }

        [Fact]
        public async Task GivenTheRegistryRejectsTheCachedToken_WhenRunning_ThenItRetriesOnceWithANewToken()
        {
            // Arrange
            _tokenProvider.GetTokenAsync(Registry, Arg.Any<CancellationToken>()).Returns(BearerToken(_time.GetUtcNow().AddHours(1)), "new-token");
            ContainerRegistryTokenCache cache = CreateCache();
            int attempts = 0;

            // Act
            string result = await cache.ExecuteWithTokenAsync(
                Registry,
                token => ++attempts == 1 ? throw new ContainerRegistryNotAuthorizedException("rejected") : Task.FromResult(token),
                CancellationToken.None);

            // Assert
            Assert.Equal("new-token", result);
            Assert.Equal(2, attempts);
        }

        [Theory]
        [InlineData(true, 2)] // rejected again: no further retry
        [InlineData(false, 1)] // any other failure: not retried
        public async Task GivenACallThatKeepsFailing_WhenRunning_ThenTheFailurePropagatesAfterAtMostOneRetry(bool rejected, int expectedAttempts)
        {
            // Arrange
            _tokenProvider.GetTokenAsync(Registry, Arg.Any<CancellationToken>()).Returns("token");
            ContainerRegistryTokenCache cache = CreateCache();
            int attempts = 0;
            Exception failure = rejected ? new ContainerRegistryNotAuthorizedException("rejected") : new InvalidOperationException("other failure");

            // Act
            Exception thrown = await Assert.ThrowsAnyAsync<Exception>(() => cache.ExecuteWithTokenAsync<string>(
                Registry,
                _ =>
                {
                    attempts++;
                    throw failure;
                },
                CancellationToken.None));

            // Assert
            Assert.Same(failure, thrown);
            Assert.Equal(expectedAttempts, attempts);
        }

        [Fact]
        public async Task GivenAnUnexpiredToken_WhenItsRefreshFails_ThenTheTokenIsKeptRatherThanFetchedOnUse()
        {
            // Arrange: only the first token request succeeds.
            string loaded = BearerToken(_time.GetUtcNow().AddHours(2));
            int calls = 0;
            _tokenProvider.GetTokenAsync(Registry, Arg.Any<CancellationToken>()).Returns(_ => ++calls == 1 ? loaded : throw new InvalidOperationException("token request failed"));
            ContainerRegistryTokenCache cache = CreateCache();
            Assert.Equal(loaded, await cache.ExecuteWithTokenAsync(Registry, Task.FromResult, CancellationToken.None));

            // Act: the background refresh fails.
            _time.Advance(ContainerRegistryTokenCache.Expiry);
            await cache.GetAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Volatile.Read(ref calls) < 2)
            {
                await Task.Delay(10, timeout.Token);
            }

            await Task.Delay(200);
            string token = await cache.ExecuteWithTokenAsync(Registry, Task.FromResult, CancellationToken.None);

            // Assert
            Assert.Equal(loaded, token);
            Assert.Equal(2, calls);
        }

        [Fact]
        public void GivenAToken_WhenGettingItsExpiry_ThenABearerJwtExpiresFiveMinutesEarlyAndAnyOtherTokenInThirtyMinutes()
        {
            DateTimeOffset now = _time.GetUtcNow();

            Assert.Equal(now.AddMinutes(55), ContainerRegistryTokenCache.GetExpiry(BearerToken(now.AddHours(1)), now));
            Assert.Equal(now.AddMinutes(30), ContainerRegistryTokenCache.GetExpiry("opaque-token", now));
        }

        private static string BearerToken(DateTimeOffset expires) =>
            "Bearer " + new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(notBefore: expires.UtcDateTime.AddHours(-2), expires: expires.UtcDateTime));

        private ContainerRegistryTokenCache CreateCache()
        {
            var configuration = new ConvertDataConfiguration();
            configuration.ContainerRegistryServers.Add(Registry);
            return new ContainerRegistryTokenCache(_tokenProvider, Options.Create(configuration), NullLogger<ContainerRegistryTokenCache>.Instance, _time);
        }
    }
}
