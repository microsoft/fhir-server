// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Caching;
using Microsoft.Health.Fhir.Core.Features.Operations.ConvertData.Models;

namespace Microsoft.Health.Fhir.Core.Features.Operations.ConvertData
{
    /// <summary>
    /// Caches an access token for each container registry in <see cref="ConvertDataConfiguration.ContainerRegistryServers"/>
    /// (used for <c>$convert-data</c> templates and anonymized export configurations), reloaded in the background every 30 minutes.
    /// </summary>
    /// <remarks>
    /// A token past its own expiry, a registry that isn't configured and a registry whose token failed to load all get a token
    /// fetched directly. Use <see cref="ExecuteWithTokenAsync{T}"/>, which also retries once with a new token if the registry
    /// rejects the cached one (for example, right after access to the registry changed).
    /// </remarks>
    public class ContainerRegistryTokenCache : GlobalCache<IReadOnlyDictionary<string, (string Token, DateTimeOffset ExpiresOn)>>
    {
        internal static readonly TimeSpan Expiry = TimeSpan.FromMinutes(30);

        private readonly IContainerRegistryTokenProvider _tokenProvider;
        private readonly ConvertDataConfiguration _convertDataConfiguration;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<ContainerRegistryTokenCache> _logger;

        public ContainerRegistryTokenCache(
            IContainerRegistryTokenProvider tokenProvider,
            IOptions<ConvertDataConfiguration> convertDataConfiguration,
            ILogger<ContainerRegistryTokenCache> logger,
            TimeProvider timeProvider = null)
            : base(logger, Expiry, timeProvider, refreshInBackground: true)
        {
            _tokenProvider = EnsureArg.IsNotNull(tokenProvider, nameof(tokenProvider));
            _convertDataConfiguration = EnsureArg.IsNotNull(convertDataConfiguration?.Value, nameof(convertDataConfiguration));
            _timeProvider = timeProvider ?? TimeProvider.System;
            _logger = logger;
        }

        /// <summary>
        /// Runs a registry call with the registry's token. If the registry rejects it, runs the call once more with a new token.
        /// </summary>
        /// <typeparam name="T">The call's result type.</typeparam>
        /// <param name="registryServer">The registry login server.</param>
        /// <param name="action">The call, given the token; it throws <see cref="ContainerRegistryNotAuthorizedException"/> when the registry rejects the token.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The call's result.</returns>
        public async Task<T> ExecuteWithTokenAsync<T>(string registryServer, Func<string, Task<T>> action, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNullOrWhiteSpace(registryServer, nameof(registryServer));
            EnsureArg.IsNotNull(action, nameof(action));

            try
            {
                return await action(await GetTokenAsync(registryServer, cancellationToken));
            }
            catch (ContainerRegistryNotAuthorizedException ex)
            {
                _logger.LogInformation(ex, "Container registry {RegistryServer} rejected the cached token. Retrying once with a new token.", registryServer);
            }

            return await action(await _tokenProvider.GetTokenAsync(registryServer, cancellationToken));
        }

        /// <summary>
        /// Gets when a token expires: 5 minutes before the <c>exp</c> claim of a bearer JWT, otherwise 30 minutes from now.
        /// </summary>
        /// <param name="accessToken">The token, with a <c>Bearer</c> prefix if it is a JWT.</param>
        /// <param name="now">The current time.</param>
        /// <returns>The expiry.</returns>
        internal static DateTimeOffset GetExpiry(string accessToken, DateTimeOffset now)
        {
            if (accessToken?.StartsWith("bearer ", StringComparison.OrdinalIgnoreCase) == true)
            {
                var jwtToken = new JwtSecurityTokenHandler().ReadToken(accessToken.Substring(7)) as JwtSecurityToken;
                return new DateTimeOffset(jwtToken.ValidTo).AddMinutes(-5);
            }

            return now.AddMinutes(30);
        }

        /// <inheritdoc />
        protected override async ValueTask<IReadOnlyDictionary<string, (string Token, DateTimeOffset ExpiresOn)>> GetRemoteDataAsync(bool async, CancellationToken cancellationToken)
        {
            var tokens = new Dictionary<string, (string Token, DateTimeOffset ExpiresOn)>(StringComparer.OrdinalIgnoreCase);
            foreach (string registryServer in _convertDataConfiguration.ContainerRegistryServers.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    string token = await _tokenProvider.GetTokenAsync(registryServer, cancellationToken);
                    tokens[registryServer] = (token, GetExpiry(token, _timeProvider.GetUtcNow()));
                }
#pragma warning disable CA1031 // One registry's failure must not drop the others; its token is fetched on use instead.
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    _logger.LogWarning(ex, "Failed to get a token for container registry {RegistryServer}. It is fetched on use instead.", registryServer);
                }
            }

            return tokens.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        }

        private async Task<string> GetTokenAsync(string registryServer, CancellationToken cancellationToken)
        {
            IReadOnlyDictionary<string, (string Token, DateTimeOffset ExpiresOn)> tokens = await GetAsync(cancellationToken);
            return tokens != null && tokens.TryGetValue(registryServer, out var cached) && cached.ExpiresOn > _timeProvider.GetUtcNow()
                ? cached.Token
                : await _tokenProvider.GetTokenAsync(registryServer, cancellationToken);
        }
    }
}
