// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using NSubstitute;

namespace Microsoft.Health.Fhir.Tests.Common
{
    /// <summary>
    /// An HTTP handler that answers every request with a supplied function and records the request URIs.
    /// </summary>
    public sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            _respond = EnsureArg.IsNotNull(respond, nameof(respond));
        }

        /// <summary>
        /// Gets a handler that answers every request with 404 Not Found.
        /// </summary>
        public static StubHttpMessageHandler NotFound => new(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        public ConcurrentQueue<Uri> Requests { get; } = new();

        /// <summary>
        /// Creates a handler that answers requests for the given URLs with JSON, and every other request with 404 Not Found.
        /// </summary>
        /// <param name="jsonByUrl">The JSON to return for each URL.</param>
        /// <returns>The handler.</returns>
        public static StubHttpMessageHandler Json(params (string Url, string Json)[] jsonByUrl) =>
            new(request =>
            {
                foreach ((string url, string json) in jsonByUrl)
                {
                    if (request.RequestUri == new Uri(url))
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
                    }
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

        /// <summary>
        /// Creates an <see cref="IHttpClientFactory"/> whose clients all use this handler.
        /// </summary>
        /// <returns>The factory.</returns>
        public IHttpClientFactory ToFactory()
        {
            IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();
            factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(this, disposeHandler: false));
            return factory;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.RequestUri);
            return Task.FromResult(_respond(request));
        }
    }
}
