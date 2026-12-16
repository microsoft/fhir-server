// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Api;
using Microsoft.Health.Fhir.Api.Features.Routing;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using Xunit;
using ApiResources = Microsoft.Health.Fhir.Api.Resources;

namespace Microsoft.Health.Fhir.Azure.UnitTests.Api
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Search)]
    public class SearchPostReroutingMiddlewareTests
    {
        private readonly SearchPostReroutingMiddleware _middleware;
        private readonly HttpContext _httpContext;
        private readonly RequestDelegate _requestDelegate;

        public SearchPostReroutingMiddlewareTests()
        {
            _httpContext = new DefaultHttpContext();
            _requestDelegate = Substitute.For<RequestDelegate>();
            _middleware = new SearchPostReroutingMiddleware(_requestDelegate, new NullLogger<SearchPostReroutingMiddleware>());
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData("application/x-www-form-urlencoded", true)]
        [InlineData("application/x-www-form-urlencoded;", true)]
        [InlineData("application/x-www-form-urlencoded;charset=UTF-8", true)]
        [InlineData("  application/x-www-form-urlencoded   ", true)]
        [InlineData("text/json", false)]
        [InlineData("application/x-www-form-urlencodedx", false)]
        [InlineData("abc", false)]
        [InlineData("", false)]
        public async Task GivenSearchRequestViaPost_WhenContentTypeIsSpecified_InvalidContentTypeShouldBeRejected(string contentType, bool valid)
        {
            _httpContext.Request.Method = HttpMethods.Post;
            _httpContext.Request.ContentType = contentType;
            _httpContext.Request.Scheme = "https";
            _httpContext.Request.Host = new HostString("localhost", 44348);
            _httpContext.Request.Path = new PathString("/Patient/_search");
            _httpContext.Response.Body = new MemoryStream();

            await _middleware.Invoke(_httpContext);
            if (valid)
            {
                await _requestDelegate.Received(1).Invoke(Arg.Any<HttpContext>());
            }
            else
            {
                await _requestDelegate.DidNotReceive().Invoke(Arg.Any<HttpContext>());

                _httpContext.Response.Body.Position = 0;
                using var reader = new StreamReader(_httpContext.Response.Body);
                var body = reader.ReadToEnd();
                var expectedString = ApiResources.ContentTypeFormUrlEncodedExpected.Replace("\"", "\\\"");
                expectedString = $"\"{expectedString}\"";
                Assert.Contains(expectedString, body);
                Assert.Equal((int)HttpStatusCode.BadRequest, _httpContext.Response.StatusCode);
            }
        }

        [Theory]
        [InlineData("name=abc%00&_count=10")]
        [InlineData("%00=abc")]
        [InlineData("name=%00")]
        public async Task GivenSearchRequestViaPost_WhenFormBodyContainsANullCharacter_ThenBadRequestIsReturnedWithoutAnErrorLog(string formBody)
        {
            ILogger<SearchPostReroutingMiddleware> logger = Substitute.For<ILogger<SearchPostReroutingMiddleware>>();
            var middleware = new SearchPostReroutingMiddleware(_requestDelegate, logger);
            ConfigurePostSearch("application/x-www-form-urlencoded", Encoding.UTF8.GetBytes(formBody));
            _httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";

            await middleware.Invoke(_httpContext);

            await _requestDelegate.DidNotReceive().Invoke(Arg.Any<HttpContext>());
            Assert.Equal((int)HttpStatusCode.BadRequest, _httpContext.Response.StatusCode);
            Assert.Equal("nosniff", _httpContext.Response.Headers["X-Content-Type-Options"].ToString());
            AssertInvalidFormBodyOperationOutcome(ReadResponseBody());

            LogLevel[] levels = GetLoggedLevels(logger);
            Assert.Contains(LogLevel.Warning, levels);
            Assert.DoesNotContain(LogLevel.Error, levels);
            AssertSafeFormBodyWarningLog(logger, StatusCodes.Status400BadRequest, nameof(InvalidDataException), formBody);
        }

        [Fact]
        public async Task GivenSearchRequestViaPost_WhenFormBodyIsValid_ThenTheRequestIsReroutedToGet()
        {
            ConfigurePostSearch("application/x-www-form-urlencoded", Encoding.UTF8.GetBytes("name=abc&_count=10"));

            await _middleware.Invoke(_httpContext);

            await _requestDelegate.Received(1).Invoke(Arg.Any<HttpContext>());
            Assert.Equal(HttpMethods.Get, _httpContext.Request.Method);
            Assert.Equal("/Patient/", _httpContext.Request.Path.Value);
            Assert.Equal("abc", _httpContext.Request.Query["name"]);
            Assert.Equal("10", _httpContext.Request.Query["_count"]);
        }

        [Theory]
        [InlineData(StatusCodes.Status400BadRequest)]
        [InlineData(StatusCodes.Status408RequestTimeout)]
        [InlineData(StatusCodes.Status413PayloadTooLarge)]
        public async Task GivenSearchRequestViaPost_WhenReadingTheFormThrowsBadHttpRequestException_ThenItsStatusCodeIsReturnedWithoutAnErrorLog(int statusCode)
        {
            ILogger<SearchPostReroutingMiddleware> logger = Substitute.For<ILogger<SearchPostReroutingMiddleware>>();
            var middleware = new SearchPostReroutingMiddleware(_requestDelegate, logger);
            ConfigurePostSearchWithFailingFormRead(new BadHttpRequestException("client body failure", statusCode));

            await middleware.Invoke(_httpContext);

            await _requestDelegate.DidNotReceive().Invoke(Arg.Any<HttpContext>());
            Assert.Equal(statusCode, _httpContext.Response.StatusCode);
            AssertInvalidFormBodyOperationOutcome(ReadResponseBody());

            LogLevel[] levels = GetLoggedLevels(logger);
            Assert.Contains(LogLevel.Warning, levels);
            Assert.DoesNotContain(LogLevel.Error, levels);
            AssertSafeFormBodyWarningLog(logger, statusCode, nameof(BadHttpRequestException), "client body failure");
        }

        [Fact]
        public async Task GivenSearchRequestViaPost_WhenReadingTheFormThrowsAnUnexpectedException_ThenInternalServerErrorIsReturnedAndErrorIsLogged()
        {
            ILogger<SearchPostReroutingMiddleware> logger = Substitute.For<ILogger<SearchPostReroutingMiddleware>>();
            var middleware = new SearchPostReroutingMiddleware(_requestDelegate, logger);
            ConfigurePostSearchWithFailingFormRead(new InvalidOperationException("unexpected"));

            await middleware.Invoke(_httpContext);

            await _requestDelegate.DidNotReceive().Invoke(Arg.Any<HttpContext>());
            Assert.Equal((int)HttpStatusCode.InternalServerError, _httpContext.Response.StatusCode);
            Assert.Contains(LogLevel.Error, GetLoggedLevels(logger));
        }

        [Fact]
        public async Task GivenSearchRequestViaPost_WhenMultipartBodyIsMissingTheFinalBoundary_ThenBadRequestIsReturnedWithoutAnErrorLog()
        {
            ILogger<SearchPostReroutingMiddleware> logger = Substitute.For<ILogger<SearchPostReroutingMiddleware>>();
            var middleware = new SearchPostReroutingMiddleware(_requestDelegate, logger);
            ConfigurePostSearch(
                "multipart/form-data; boundary=testboundary",
                Encoding.UTF8.GetBytes("--testboundary\r\nContent-Disposition: form-data; name=\"name\"\r\n\r\nabc\r\n"));
            _httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";

            await middleware.Invoke(_httpContext);

            await _requestDelegate.DidNotReceive().Invoke(Arg.Any<HttpContext>());
            Assert.Equal((int)HttpStatusCode.BadRequest, _httpContext.Response.StatusCode);
            Assert.Equal("nosniff", _httpContext.Response.Headers["X-Content-Type-Options"].ToString());
            AssertInvalidFormBodyOperationOutcome(ReadResponseBody());

            LogLevel[] levels = GetLoggedLevels(logger);
            Assert.Contains(LogLevel.Warning, levels);
            Assert.DoesNotContain(LogLevel.Error, levels);
            AssertSafeFormBodyWarningLog(logger, StatusCodes.Status400BadRequest, nameof(IOException), "testboundary");
        }

        [Fact]
        public async Task GivenSearchRequestViaPost_WhenMultipartBoundaryLineHasUnexpectedData_ThenBadRequestIsReturnedWithoutAnErrorLog()
        {
            ILogger<SearchPostReroutingMiddleware> logger = Substitute.For<ILogger<SearchPostReroutingMiddleware>>();
            var middleware = new SearchPostReroutingMiddleware(_requestDelegate, logger);
            ConfigurePostSearch(
                "multipart/form-data; boundary=testboundary",
                Encoding.UTF8.GetBytes("--testboundary unexpected\r\nContent-Disposition: form-data; name=\"name\"\r\n\r\nabc\r\n--testboundary--\r\n"));

            await middleware.Invoke(_httpContext);

            await _requestDelegate.DidNotReceive().Invoke(Arg.Any<HttpContext>());
            Assert.Equal((int)HttpStatusCode.BadRequest, _httpContext.Response.StatusCode);
            AssertInvalidFormBodyOperationOutcome(ReadResponseBody());

            LogLevel[] levels = GetLoggedLevels(logger);
            Assert.Contains(LogLevel.Warning, levels);
            Assert.DoesNotContain(LogLevel.Error, levels);
            AssertSafeFormBodyWarningLog(logger, StatusCodes.Status400BadRequest, nameof(IOException), "unexpected");
        }

        [Fact]
        public async Task GivenSearchRequestViaPost_WhenMultipartBodyIsComplete_ThenTheRequestIsReroutedToGet()
        {
            ConfigurePostSearch(
                "multipart/form-data; boundary=testboundary",
                Encoding.UTF8.GetBytes("--testboundary\r\nContent-Disposition: form-data; name=\"name\"\r\n\r\nabc\r\n--testboundary--\r\n"));

            await _middleware.Invoke(_httpContext);

            await _requestDelegate.Received(1).Invoke(Arg.Any<HttpContext>());
            Assert.Equal(HttpMethods.Get, _httpContext.Request.Method);
            Assert.Equal("abc", _httpContext.Request.Query["name"]);
        }

        [Fact]
        public async Task GivenSearchRequestViaPost_WhenReadingTheFormThrowsAnUnrelatedIOException_ThenInternalServerErrorIsReturnedAndErrorIsLogged()
        {
            ILogger<SearchPostReroutingMiddleware> logger = Substitute.For<ILogger<SearchPostReroutingMiddleware>>();
            var middleware = new SearchPostReroutingMiddleware(_requestDelegate, logger);
            ConfigurePostSearchWithFailingFormRead(new IOException("The network connection was lost."));

            await middleware.Invoke(_httpContext);

            await _requestDelegate.DidNotReceive().Invoke(Arg.Any<HttpContext>());
            Assert.Equal((int)HttpStatusCode.InternalServerError, _httpContext.Response.StatusCode);
            Assert.Contains(LogLevel.Error, GetLoggedLevels(logger));
        }

        private void ConfigurePostSearch(string contentType, byte[] requestBody)
        {
            _httpContext.Request.Method = HttpMethods.Post;
            _httpContext.Request.ContentType = contentType;
            _httpContext.Request.Body = new MemoryStream(requestBody);
            _httpContext.Request.ContentLength = requestBody.Length;
            _httpContext.Request.Scheme = "https";
            _httpContext.Request.Host = new HostString("localhost", 44348);
            _httpContext.Request.Path = new PathString("/Patient/_search");
            _httpContext.Response.Body = new MemoryStream();
        }

        private void ConfigurePostSearchWithFailingFormRead(Exception exception)
        {
            ConfigurePostSearch("application/x-www-form-urlencoded", Array.Empty<byte>());

            IFormFeature formFeature = Substitute.For<IFormFeature>();
            formFeature.HasFormContentType.Returns(true);
            formFeature.ReadForm().Returns(_ => throw exception);
            formFeature.Form.Returns(_ => throw exception);
            _httpContext.Features.Set(formFeature);
        }

        private string ReadResponseBody()
        {
            _httpContext.Response.Body.Position = 0;
            using var reader = new StreamReader(_httpContext.Response.Body);
            return reader.ReadToEnd();
        }

        private static void AssertInvalidFormBodyOperationOutcome(string responseBody)
        {
            using JsonDocument outcome = JsonDocument.Parse(responseBody);
            JsonElement root = outcome.RootElement;

            Assert.Equal("OperationOutcome", root.GetProperty("resourceType").GetString());

            JsonElement issue = Assert.Single(root.GetProperty("issue").EnumerateArray());
            Assert.Equal("error", issue.GetProperty("severity").GetString());
            Assert.Equal("invalid", issue.GetProperty("code").GetString());
            Assert.Equal(ApiResources.InvalidFormBody, issue.GetProperty("diagnostics").GetString());
        }

        private static LogLevel[] GetLoggedLevels(ILogger logger)
        {
            return logger.ReceivedCalls()
                .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
                .Select(call => (LogLevel)call.GetArguments()[0])
                .ToArray();
        }

        private static void AssertSafeFormBodyWarningLog(ILogger logger, int statusCode, string exceptionType, string requestData)
        {
            var warningCall = Assert.Single(
                logger.ReceivedCalls(),
                call => call.GetMethodInfo().Name == nameof(ILogger.Log)
                    && (LogLevel)call.GetArguments()[0] == LogLevel.Warning);

            Assert.Null(warningCall.GetArguments()[3]);
            string message = warningCall.GetArguments()[2].ToString();
            Assert.Contains(statusCode.ToString(), message);
            Assert.Contains(exceptionType, message);
            Assert.DoesNotContain(requestData, message);
        }
    }
}
