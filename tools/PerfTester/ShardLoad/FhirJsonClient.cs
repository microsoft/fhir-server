// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Net;
using System.Text;
using System.Text.Json;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// A small FHIR JSON client for the sampler and shard-diff: relative or absolute URLs, a per-request timeout, and retries on 429/503.
    /// </summary>
    internal sealed class FhirJsonClient
    {
        private readonly HttpClient _client;
        private readonly TimeSpan _timeout;
        private readonly int _maxAttempts;

        public FhirJsonClient(HttpClient client, string endpoint, TimeSpan timeout, int maxAttempts = 5)
        {
            ArgumentNullException.ThrowIfNull(client);
            ArgumentException.ThrowIfNullOrEmpty(endpoint);
            _client = client;
            Endpoint = endpoint;
            _timeout = timeout;
            _maxAttempts = Math.Max(1, maxAttempts);
        }

        public string Endpoint { get; }

        public Uri Resolve(string relativeOrAbsoluteUrl)
        {
            return Uri.TryCreate(relativeOrAbsoluteUrl, UriKind.Absolute, out var absolute) && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps)
                ? absolute
                : FhirHttp.BuildUri(Endpoint, relativeOrAbsoluteUrl);
        }

        /// <summary>
        /// GETs a URL and returns its JSON body; throws <see cref="HttpRequestException"/> on a non-success status.
        /// </summary>
        public async Task<JsonDocument> GetJsonAsync(string relativeOrAbsoluteUrl, CancellationToken cancellationToken)
        {
            var response = await SendAsync(HttpMethod.Get, relativeOrAbsoluteUrl, null, null, cancellationToken);
            if (!response.IsSuccess || response.Json == null)
            {
                response.Dispose();
                var text = response.Text ?? string.Empty;
                throw new HttpRequestException($"GET {Resolve(relativeOrAbsoluteUrl)} returned {response.Status}: {text[..Math.Min(text.Length, 500)]}", null, (HttpStatusCode)response.Status);
            }

            // The caller owns the document; the response holds nothing else to dispose.
            return response.Json;
        }

        /// <summary>
        /// Sends a request and returns the response without throwing on error statuses.
        /// </summary>
        public async Task<FhirResponse> SendAsync(HttpMethod method, string relativeOrAbsoluteUrl, string body, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(method);
            var uri = Resolve(relativeOrAbsoluteUrl);
            for (int attempt = 1; ; attempt++)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_timeout);
                using var request = new HttpRequestMessage(method, uri);
                if (body != null)
                {
                    request.Content = new StringContent(body, Encoding.UTF8, FhirHttp.FhirJson);
                }

                foreach (var header in headers ?? new Dictionary<string, string>())
                {
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                using var response = await _client.SendAsync(request, timeout.Token);
                int status = (int)response.StatusCode;
                if ((status == 429 || status == 503) && attempt < _maxAttempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
                    continue;
                }

                var text = await response.Content.ReadAsStringAsync(timeout.Token);
                JsonDocument json = null;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    try
                    {
                        json = JsonDocument.Parse(text);
                    }
                    catch (JsonException)
                    {
                        // Not JSON (for example an HTML error page); keep the text.
                    }
                }

                return new FhirResponse
                {
                    Status = status,
                    Json = json,
                    Text = text,
                    Location = response.Headers.Location?.ToString() ?? response.Content.Headers.ContentLocation?.ToString(),
                    ETag = response.Headers.ETag?.ToString(),
                };
            }
        }
    }
}
