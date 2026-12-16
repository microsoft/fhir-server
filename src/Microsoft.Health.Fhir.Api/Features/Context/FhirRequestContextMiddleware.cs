// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Net;
using EnsureThat;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Build.Framework;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Core;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Features.Context;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Api.Features.Context
{
    public class FhirRequestContextMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<FhirRequestContextMiddleware> _logger;

        internal const string XContentTypeOptions = "X-Content-Type-Options";
        private const string XContentTypeOptionsValue = "nosniff";

        internal const string XFrameOptions = "X-Frame-Options";
        private const string XFrameOptionsValue = "SAMEORIGIN";

        internal const string ContentSecurityPolicy = "Content-Security-Policy";
        private const string ContentSecurityPolicyValue = "frame-src 'self';";

        public FhirRequestContextMiddleware(
            RequestDelegate next,
            ILogger<FhirRequestContextMiddleware> logger)
        {
            EnsureArg.IsNotNull(next, nameof(next));

            _next = next;
            _logger = logger;
        }

        public async Task Invoke(
            HttpContext context,
            RequestContextAccessor<IFhirRequestContext> fhirRequestContextAccessor,
            IFhirServerInstanceConfiguration instanceConfiguration,
            CorrelationIdProvider correlationIdProvider)
        {
            HttpRequest request = context.Request;

            string baseUriInString = UriHelper.BuildAbsolute(
                request.Scheme,
                request.Host,
                request.PathBase,
                "/");

            string uriInString = UriHelper.BuildAbsolute(
                request.Scheme,
                request.Host,
                request.PathBase,
                request.Path,
                request.QueryString);

            string correlationId = correlationIdProvider.Invoke();

            // The correlation ID is returned as the request ID for the response. This value can be provided by the client to help link a request to internal logs.
            _logger.LogInformation("Request ID for the response is {CorrelationId}", correlationId);

            try
            {
                // Initialize the global instance configuration on first request (thread-safe, idempotent)
                // This ensures background services have access to base URI even when there's no active HTTP context
                // Note this is set only once per application lifetime.
                // Skip initialization if the request is from a loopback/local IP to avoid using health check requests
                if (!FhirRequestContextMiddlewareExtensions.IsLoopbackOrLocalRequest(context.Request.Host.Host))
                {
                    // Initialize baseUri independently - this will only succeed once per app lifetime
                    instanceConfiguration.InitializeBaseUri(baseUriInString);
                }
            }
            catch (Exception)
            {
                // Carry on. Any jobs depending on instance configuration will fail later if initialization was unsuccessful.
            }

            var fhirRequestContext = new FhirRequestContext(
                method: request.Method,
                uriString: uriInString,
                baseUriString: baseUriInString,
                correlationId: correlationId,
                requestHeaders: context.Request.Headers,
                responseHeaders: context.Response.Headers);

            SetResponseHeaders();
            context.Response.OnStarting(() =>
            {
                // Exception handlers can clear headers before writing an error response.
                SetResponseHeaders();
                return Task.CompletedTask;
            });

            using ActionTimer requestTimer = _logger.BeginTimedScope(nameof(FhirRequestContextMiddleware));
            fhirRequestContext.RequestTimer = requestTimer;

            fhirRequestContextAccessor.RequestContext = fhirRequestContext;

            // Call the next delegate/middleware in the pipeline
            await _next(context);

            void SetResponseHeaders()
            {
                // https://www.hl7.org/fhir/http.html#custom
                if (context.Request.Headers.TryGetValue(KnownHeaders.RequestId, out var requestId) && !string.IsNullOrEmpty(requestId))
                {
                    context.Response.Headers[KnownHeaders.CorrelationId] = requestId;
                }

                context.Response.Headers[KnownHeaders.RequestId] = correlationId;
                context.Response.Headers[XContentTypeOptions] = XContentTypeOptionsValue;
                context.Response.Headers[XFrameOptions] = XFrameOptionsValue;
                context.Response.Headers[ContentSecurityPolicy] = ContentSecurityPolicyValue;
            }
        }
    }
}
