// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Caching;
using Microsoft.Health.Fhir.Core.Features.Security;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.Health.Fhir.Api.Features.Security
{
    /// <summary>
    /// Caches the token signing keys of the authentication authority, read from the <c>jwks_uri</c> in its discovery document
    /// and reloaded in the background every 12 hours.
    /// </summary>
    /// <remarks>
    /// Keys only come from a discovered <c>jwks_uri</c>, never from the Entra ID fallback, which other identity providers don't
    /// publish. If the cached endpoints are that fallback, discovery runs again here; if it still fails, the load fails and is
    /// tried again later, keeping the current keys.
    /// </remarks>
    public class SigningKeyCache : GlobalCache<IReadOnlyCollection<SecurityKey>>
    {
        /// <summary>
        /// Named HttpClient for retrieving signing keys.
        /// </summary>
        public const string HttpClientName = "OidcConfiguration";

        internal static readonly TimeSpan Expiry = TimeSpan.FromHours(12);

        private readonly OidcEndpointsCache _oidcEndpoints;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly SecurityConfiguration _securityConfiguration;

        public SigningKeyCache(
            OidcEndpointsCache oidcEndpoints,
            IHttpClientFactory httpClientFactory,
            IOptions<SecurityConfiguration> securityConfiguration,
            ILogger<SigningKeyCache> logger,
            TimeProvider timeProvider = null)
            : base(logger, Expiry, timeProvider, refreshInBackground: true)
        {
            _oidcEndpoints = EnsureArg.IsNotNull(oidcEndpoints, nameof(oidcEndpoints));
            _httpClientFactory = EnsureArg.IsNotNull(httpClientFactory, nameof(httpClientFactory));
            _securityConfiguration = EnsureArg.IsNotNull(securityConfiguration?.Value, nameof(securityConfiguration));
        }

        /// <inheritdoc />
        protected override async ValueTask<IReadOnlyCollection<SecurityKey>> GetRemoteDataAsync(bool async, CancellationToken cancellationToken)
        {
            string authority = _securityConfiguration.Authentication?.Authority;
            if (string.IsNullOrWhiteSpace(authority))
            {
                return Array.Empty<SecurityKey>();
            }

            OidcEndpoints endpoints = await _oidcEndpoints.GetEndpointsAsync(authority, cancellationToken);
            if (!endpoints.IsDiscovered)
            {
                endpoints = await _oidcEndpoints.DiscoverEndpointsAsync(authority, cancellationToken);
            }

            if (endpoints?.IsDiscovered != true || string.IsNullOrEmpty(endpoints.JwksUri))
            {
                throw new InvalidOperationException($"The discovery document of authority '{authority}' couldn't be read or has no jwks_uri, so its signing keys are unknown.");
            }

            using HttpClient httpClient = _httpClientFactory.CreateClient(HttpClientName);
            string json = await httpClient.GetStringAsync(new Uri(endpoints.JwksUri), cancellationToken);
            return new JsonWebKeySet(json).GetSigningKeys().ToArray();
        }
    }
}
