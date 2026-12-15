// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Caching;
using Polly;
using Polly.Retry;

namespace Microsoft.Health.Fhir.Core.Features.Security
{
    /// <summary>
    /// Caches the OpenID Connect endpoints of the configured identity providers (the authentication authority and, if set,
    /// the SMART authority), refreshed in the background every 24 hours. When discovery fails, the Entra ID URL pattern is used.
    /// </summary>
    /// <remarks>Read with <see cref="GetEndpointsAsync"/>; the discovery calls are asynchronous only.</remarks>
    public class OidcEndpointsCache : GlobalCache<IReadOnlyDictionary<string, OidcEndpoints>>
    {
        internal static readonly TimeSpan Expiry = TimeSpan.FromHours(24);

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly SecurityConfiguration _securityConfiguration;
        private readonly SmartIdentityProviderConfiguration _smartIdentityProviderConfiguration;
        private readonly ILogger<OidcEndpointsCache> _logger;
        private readonly AsyncRetryPolicy<HttpResponseMessage> _retryPolicy;

        public OidcEndpointsCache(
            IHttpClientFactory httpClientFactory,
            IOptions<SecurityConfiguration> securityConfiguration,
            IOptions<SmartIdentityProviderConfiguration> smartIdentityProviderConfiguration,
            ILogger<OidcEndpointsCache> logger,
            TimeProvider timeProvider = null)
            : base(logger, Expiry, timeProvider, refreshInBackground: true)
        {
            _httpClientFactory = EnsureArg.IsNotNull(httpClientFactory, nameof(httpClientFactory));
            _securityConfiguration = EnsureArg.IsNotNull(securityConfiguration?.Value, nameof(securityConfiguration));
            _smartIdentityProviderConfiguration = EnsureArg.IsNotNull(smartIdentityProviderConfiguration?.Value, nameof(smartIdentityProviderConfiguration));
            _logger = logger;

            // Retry on network failures (HttpRequestException), timeouts (TaskCanceledException),
            // and transient HTTP status codes (429 Too Many Requests, 5xx server errors).
            _retryPolicy = Policy<HttpResponseMessage>
                .Handle<HttpRequestException>()
                .Or<TaskCanceledException>()
                .OrResult(r => IsTransientStatusCode(r.StatusCode))
                .WaitAndRetryAsync(
                    3,
                    retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt))
                        + TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(0, 1000)),
                    onRetry: (outcome, delay, retryCount, _) =>
                    {
                        _logger.LogWarning(
                            outcome.Exception,
                            "OIDC discovery retry {RetryCount} after {Delay}ms. Status: {StatusCode}",
                            retryCount,
                            (int)delay.TotalMilliseconds,
                            outcome.Result?.StatusCode);
                    });
        }

        /// <summary>
        /// Gets the endpoints of a configured authority.
        /// </summary>
        /// <param name="authority">The authentication or SMART authority, with or without a trailing slash.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The endpoints.</returns>
        /// <exception cref="UriFormatException">The authority isn't a valid URL.</exception>
        /// <exception cref="InvalidOperationException">The authority isn't one of the configured authorities.</exception>
        public async Task<OidcEndpoints> GetEndpointsAsync(string authority, CancellationToken cancellationToken = default)
        {
            EnsureArg.IsNotNullOrWhiteSpace(authority, nameof(authority));

            IReadOnlyDictionary<string, OidcEndpoints> endpoints = await GetAsync(cancellationToken);
            if (endpoints == null || !endpoints.TryGetValue(Normalize(authority), out OidcEndpoints result))
            {
                throw new InvalidOperationException($"The OIDC endpoints of authority '{authority}' aren't available; only configured authorities are discovered.");
            }

            return result ?? throw new UriFormatException($"The authority '{authority}' isn't a valid URL.");
        }

        /// <summary>
        /// Discovers an authority's endpoints now, without the cache; for callers that can't use the Entra ID fallback.
        /// </summary>
        /// <param name="authority">The authority, with or without a trailing slash.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The endpoints, or <see langword="null"/> if the authority isn't a valid URL.</returns>
        public Task<OidcEndpoints> DiscoverEndpointsAsync(string authority, CancellationToken cancellationToken = default) =>
            DiscoverNormalizedEndpointsAsync(Normalize(EnsureArg.IsNotNullOrWhiteSpace(authority, nameof(authority))), cancellationToken);

        /// <inheritdoc />
        protected override async ValueTask<IReadOnlyDictionary<string, OidcEndpoints>> GetRemoteDataAsync(bool async, CancellationToken cancellationToken)
        {
            // An invalid authority is stored as null, so only callers that use it fail.
            var endpoints = new Dictionary<string, OidcEndpoints>(StringComparer.Ordinal);
            IEnumerable<string> authorities = new[] { _securityConfiguration.Authentication?.Authority, _smartIdentityProviderConfiguration.Authority }
                .Where(authority => !string.IsNullOrWhiteSpace(authority))
                .Select(Normalize)
                .Distinct(StringComparer.Ordinal);
            foreach (string authority in authorities)
            {
                endpoints[authority] = await DiscoverNormalizedEndpointsAsync(authority, cancellationToken);
            }

            return endpoints.ToFrozenDictionary(StringComparer.Ordinal);
        }

        private static string Normalize(string authority) => authority.TrimEnd('/');

        private static bool IsTransientStatusCode(HttpStatusCode code) =>
            code == HttpStatusCode.TooManyRequests || (int)code >= 500;

        private async Task<OidcEndpoints> DiscoverNormalizedEndpointsAsync(string authority, CancellationToken cancellationToken)
        {
            string openIdConfigUrl = authority + "/.well-known/openid-configuration";
            try
            {
                using HttpClient httpClient = _httpClientFactory.CreateClient();
                using HttpResponseMessage response = await _retryPolicy.ExecuteAsync(
                    ct => httpClient.GetAsync(new Uri(openIdConfigUrl), ct),
                    cancellationToken);
                response.EnsureSuccessStatusCode();

                string json = await response.Content.ReadAsStringAsync(cancellationToken);
                using JsonDocument openIdConfig = JsonDocument.Parse(json);

                string authEndpoint = openIdConfig.RootElement.TryGetProperty("authorization_endpoint", out var authProp) ? authProp.GetString() : null;
                string tokenEndpoint = openIdConfig.RootElement.TryGetProperty("token_endpoint", out var tokenProp) ? tokenProp.GetString() : null;
                string issuer = openIdConfig.RootElement.TryGetProperty("issuer", out var issuerProp) ? issuerProp.GetString() : null;
                string jwksUri = openIdConfig.RootElement.TryGetProperty("jwks_uri", out var jwksProp) ? jwksProp.GetString() : null;

                if (!string.IsNullOrEmpty(authEndpoint) && !string.IsNullOrEmpty(tokenEndpoint))
                {
                    return new OidcEndpoints(new Uri(authEndpoint), new Uri(tokenEndpoint), issuer, jwksUri, IsDiscovered: true);
                }

                _logger.LogWarning("OIDC discovery document at {Url} did not contain authorization_endpoint or token_endpoint. Falling back to Entra ID URL pattern.", openIdConfigUrl);
            }
#pragma warning disable CA1031 // Any discovery failure falls back to the Entra ID URL pattern, as the endpoints are still needed.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                _logger.LogWarning(ex, "Failed to fetch OIDC discovery document for authority {Authority}. Falling back to Entra ID URL pattern.", authority);
            }

            try
            {
                return new OidcEndpoints(
                    new Uri(authority + "/oauth2/v2.0/authorize"),
                    new Uri(authority + "/oauth2/v2.0/token"),
                    authority + "/v2.0",
                    authority + "/discovery/v2.0/keys",
                    IsDiscovered: false);
            }
            catch (UriFormatException ex)
            {
                _logger.LogWarning(ex, "Authority {Authority} isn't a valid URL.", authority);
                return null;
            }
        }
    }
}
