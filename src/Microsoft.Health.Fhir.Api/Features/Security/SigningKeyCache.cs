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
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.Health.Fhir.Api.Features.Security
{
    /// <summary>
    /// Caches the token signing keys of the authentication authority, read from the <c>jwks_uri</c> in its discovery document
    /// and reloaded in the background every 12 hours.
    /// </summary>
    /// <remarks>
    /// Each load reads the discovery document again, so a moved <c>jwks_uri</c> is picked up at the next load. Both documents
    /// must be served over HTTPS. If either can't be read, the load fails and is tried again later, keeping the current keys.
    /// </remarks>
    public class SigningKeyCache : GlobalCache<IReadOnlyCollection<SecurityKey>>
    {
        /// <summary>
        /// Named HttpClient for retrieving signing keys.
        /// </summary>
        public const string HttpClientName = "OidcConfiguration";

        internal static readonly TimeSpan Expiry = TimeSpan.FromHours(12);

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly SecurityConfiguration _securityConfiguration;

        public SigningKeyCache(
            IHttpClientFactory httpClientFactory,
            IOptions<SecurityConfiguration> securityConfiguration,
            ILogger<SigningKeyCache> logger,
            TimeProvider timeProvider = null)
            : base(logger, Expiry, timeProvider, refreshInBackground: true)
        {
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

            using HttpClient httpClient = _httpClientFactory.CreateClient(HttpClientName);
            OpenIdConnectConfiguration configuration = await OpenIdConnectConfigurationRetriever.GetAsync(
                authority.TrimEnd('/') + "/.well-known/openid-configuration",
                new HttpDocumentRetriever(httpClient) { RequireHttps = true },
                cancellationToken);

            return configuration.SigningKeys.ToArray();
        }
    }
}
