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
    /// Sends a generated request, retrying configured statuses, and measures the whole logical call.
    /// </summary>
    internal sealed class CallExecutor
    {
        private readonly HttpClient _client;
        private readonly string _endpoint;
        private readonly WorkloadConfig _config;
        private readonly HashSet<int> _retryStatusCodes;

        public CallExecutor(HttpClient client, string endpoint, WorkloadConfig config)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _endpoint = endpoint;
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _retryStatusCodes = new HashSet<int>(config.RetryStatusCodes ?? new List<int>());
        }

        public async Task<CallOutcome> ExecuteAsync(GeneratedRequest request, CancellationToken stopToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            long start = Stopwatch.GetTimestamp();
            int retryAttempts = 0;
            long serverRetries = 0;
            int? status;
            string errorKind;
            while (true)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(_config.RequestTimeoutSeconds));
                try
                {
                    using var message = BuildMessage(request);
                    using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    await response.Content.CopyToAsync(Stream.Null, timeout.Token); // Latency includes reading the whole body.
                    status = (int)response.StatusCode;
                    errorKind = null;
                    serverRetries += ReadServerRetries(response);
                }
                catch (OperationCanceledException) when (!stopToken.IsCancellationRequested)
                {
                    status = null;
                    errorKind = "timeout";
                }
                catch (HttpRequestException)
                {
                    status = null;
                    errorKind = "network";
                }

                if (status.HasValue && _retryStatusCodes.Contains(status.Value) && retryAttempts < _config.MaxRetries)
                {
                    retryAttempts++;
                    await Task.Delay(_config.RetryBackoffMilliseconds * retryAttempts, stopToken);
                    continue;
                }

                break;
            }

            return new CallOutcome(request.CallType, request.Category, request.IsTransaction, Stopwatch.GetElapsedTime(start).TotalMilliseconds, status, errorKind, retryAttempts, serverRetries);
        }

        private HttpRequestMessage BuildMessage(GeneratedRequest request)
        {
            var message = new HttpRequestMessage(request.Method, FhirHttp.BuildUri(_endpoint, request.RelativeUrl));
            if (request.Body != null)
            {
                message.Content = new StringContent(request.Body, Encoding.UTF8, FhirHttp.FhirJson);
                if (!string.IsNullOrEmpty(_config.WritePrefer))
                {
                    message.Headers.TryAddWithoutValidation("Prefer", _config.WritePrefer);
                }
            }

            return message;
        }

        private long ReadServerRetries(HttpResponseMessage response)
        {
            if (string.IsNullOrEmpty(_config.TransactionRetryHeader) || !response.Headers.TryGetValues(_config.TransactionRetryHeader, out var values))
            {
                return 0;
            }

            return values.Sum(v => long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0);
        }
    }
}
