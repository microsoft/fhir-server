// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Azure.Core;
using Azure.Identity;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Creates HTTP clients for a FHIR endpoint, with optional bearer authentication.
    /// </summary>
    internal static class FhirHttp
    {
        public const string FhirJson = "application/fhir+json";

        public static HttpClient CreateClient(AuthConfig auth, string endpoint)
        {
            ArgumentNullException.ThrowIfNull(auth);
#pragma warning disable CA2000 // The handlers are owned and disposed by the returned HttpClient.
            HttpMessageHandler handler = new SocketsHttpHandler
            {
                MaxConnectionsPerServer = int.MaxValue,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2), // Re-resolve DNS and rebalance across server instances.
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
                AutomaticDecompression = DecompressionMethods.All,
                EnableMultipleHttp2Connections = true,
            };

            var tokenSource = CreateTokenSource(auth, endpoint);
            if (tokenSource != null)
            {
                handler = new BearerTokenHandler(tokenSource) { InnerHandler = handler };
            }

            var client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
#pragma warning restore CA2000
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(FhirJson));
            return client;
        }

        public static Uri BuildUri(string endpoint, string relativeUrl)
        {
            ArgumentException.ThrowIfNullOrEmpty(endpoint);
            var baseUrl = endpoint.TrimEnd('/');
            return new Uri(string.IsNullOrEmpty(relativeUrl) ? baseUrl : baseUrl + "/" + relativeUrl.TrimStart('/'));
        }

        private static Func<CancellationToken, ValueTask<string>> CreateTokenSource(AuthConfig auth, string endpoint)
        {
            switch ((auth.Mode ?? "none").ToUpperInvariant())
            {
                case "NONE":
                    return null;
                case "BEARER":
                    var token = string.IsNullOrEmpty(auth.Token) ? Environment.GetEnvironmentVariable("FHIR_BEARER_TOKEN") : auth.Token;
                    if (string.IsNullOrEmpty(token))
                    {
                        throw new InvalidOperationException("auth.mode 'bearer' needs auth.token or the FHIR_BEARER_TOKEN environment variable.");
                    }

                    return _ => ValueTask.FromResult(token);
                case "AZURE":
                    var cache = new AzureTokenCache(new DefaultAzureCredential(), string.IsNullOrEmpty(auth.Scope) ? endpoint.TrimEnd('/') + "/.default" : auth.Scope);
                    return cache.GetTokenAsync;
                default:
                    throw new InvalidOperationException($"Unknown auth.mode '{auth.Mode}'. Use none, bearer or azure.");
            }
        }

        private sealed class BearerTokenHandler : DelegatingHandler
        {
            private readonly Func<CancellationToken, ValueTask<string>> _getToken;

            public BearerTokenHandler(Func<CancellationToken, ValueTask<string>> getToken)
            {
                _getToken = getToken;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _getToken(cancellationToken));
                return await base.SendAsync(request, cancellationToken);
            }
        }

        private sealed class AzureTokenCache
        {
            private readonly TokenCredential _credential;
            private readonly string _scope;
            private readonly object _lock = new();
            private Task<AccessToken> _token;

            public AzureTokenCache(TokenCredential credential, string scope)
            {
                _credential = credential;
                _scope = scope;
            }

            public async ValueTask<string> GetTokenAsync(CancellationToken cancellationToken)
            {
                Task<AccessToken> token;
                lock (_lock)
                {
                    if (_token == null || _token.IsFaulted || _token.IsCanceled
                        || (_token.IsCompletedSuccessfully && _token.Result.ExpiresOn <= DateTimeOffset.UtcNow.AddMinutes(5)))
                    {
                        _token = _credential.GetTokenAsync(new TokenRequestContext(new[] { _scope }), CancellationToken.None).AsTask();
                    }

                    token = _token;
                }

                return (await token.WaitAsync(cancellationToken)).Token;
            }
        }
    }
}
