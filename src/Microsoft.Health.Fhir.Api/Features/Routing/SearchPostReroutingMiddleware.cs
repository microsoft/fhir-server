// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Web;
using EnsureThat;
using Hl7.Fhir.Model;
using Hl7.Fhir.Utility;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Fhir.Api.Features.ActionResults;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Routing;

namespace Microsoft.Health.Fhir.Api.Features.Routing
{
    public class SearchPostReroutingMiddleware
    {
        private const string MultipartUnexpectedEndOfStreamMessage = "Unexpected end of Stream";
        private const string MultipartUnexpectedBoundaryDataMessage = "Unexpected data found on the boundary line.";

        private readonly RequestDelegate _next;
        private readonly ILogger<SearchPostReroutingMiddleware> _logger;

        public SearchPostReroutingMiddleware(RequestDelegate next, ILogger<SearchPostReroutingMiddleware> logger)
        {
            EnsureArg.IsNotNull(next);
            _next = next;
            _logger = logger;
        }

        public async Task Invoke(HttpContext context)
        {
            var request = context.Request;

            try
            {
                if (request != null
                    && request.Method == "POST"
                    && request.Path.HasValue
                    && request.Path.Value.EndsWith(KnownRoutes.Search, StringComparison.OrdinalIgnoreCase))
                {
                    if (request.ContentType is null || request.HasFormContentType)
                    {
                        _logger.LogInformation("Rerouting POST to GET with query parameters from form body.");

                        if (request.HasFormContentType)
                        {
                            _logger.LogInformation("Merging form content into query string.");
                            var queryString = request.QueryString.ToString();
                            var queryCollection = HttpUtility.ParseQueryString(queryString);

                            // Reading the form can fail on invalid client input, for example a null character in the body.
                            // That is a client error, so it must not fall through to the 500 handler below.
                            IFormCollection formCollection;
                            try
                            {
                                formCollection = request.Form;
                            }
                            catch (InvalidDataException ex)
                            {
                                await WriteInvalidFormBodyResponseAsync(context, ex, StatusCodes.Status400BadRequest);
                                return;
                            }
                            catch (BadHttpRequestException ex)
                            {
                                await WriteInvalidFormBodyResponseAsync(context, ex, ex.StatusCode);
                                return;
                            }
                            catch (IOException ex) when (IsMalformedMultipartBody(ex))
                            {
                                await WriteInvalidFormBodyResponseAsync(context, ex, StatusCodes.Status400BadRequest);
                                return;
                            }

                            var mergedPairs = GetUniqueFormAndQueryStringKeyValues(queryCollection, formCollection);
                            request.Query = mergedPairs;
                        }

                        // Safely trim the trailing search route from the path.
                        var pathValue = request.Path.Value ?? string.Empty;
                        if (pathValue.Length >= KnownRoutes.Search.Length)
                        {
                            _logger.LogInformation("Trimming search route from request path.");
                            var newPath = pathValue.Substring(0, pathValue.Length - KnownRoutes.Search.Length);
                            request.Path = new PathString(newPath);
                        }
                        else
                        {
                            _logger.LogError("Unexpected path length when attempting to trim search route: {PathLength}", pathValue.Length);
                            throw new ArgumentException("Cannot trim search route from request path due to unexpected length.");
                        }

                        request.ContentType = null;
                        request.Form = new FormCollection(new Dictionary<string, StringValues>());
                        request.Method = "GET";
                        _logger.LogInformation("Rerouting complete.");
                    }
                    else
                    {
                        _logger.LogDebug("Rejecting POST with invalid Content-Type.");

                        context.Response.Clear();
                        context.Response.StatusCode = (int)HttpStatusCode.BadRequest;

                        var operationOutcome = new OperationOutcome
                        {
                            Id = Guid.NewGuid().ToString(),
                            Issue = new List<OperationOutcome.IssueComponent>()
                        {
                            new OperationOutcome.IssueComponent()
                            {
                                Severity = OperationOutcome.IssueSeverity.Error,
                                Code = OperationOutcome.IssueType.Invalid,
                                Diagnostics = Api.Resources.ContentTypeFormUrlEncodedExpected,
                            },
                        },
                            Meta = new Meta()
                            {
                                LastUpdated = Clock.UtcNow,
                            },
                        };

                        await context.Response.WriteAsJsonAsync(operationOutcome);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                // Throwing an exception continues into the pipeline and results in a 415 when the route fails to match.
                // However, we want to return a 500 here since this is an unexpected failure during the rerouting process.
                _logger.LogError(ex, "Error occurred while rerouting POST search to GET.");
                context.Response.Clear();
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;

                var operationOutcome = new OperationOutcome
                {
                    Id = Guid.NewGuid().ToString(),
                    Issue = new List<OperationOutcome.IssueComponent>()
                {
                    new OperationOutcome.IssueComponent()
                    {
                        Severity = OperationOutcome.IssueSeverity.Error,
                        Code = OperationOutcome.IssueType.Unknown,
                        Diagnostics = string.Empty,
                    },
                },
                    Meta = new Meta()
                    {
                        LastUpdated = Clock.UtcNow,
                    },
                };

                await context.Response.WriteAsJsonAsync(operationOutcome);
                return;
            }

            await _next.Invoke(context);
        }

        // ASP.NET Core's multipart reader reports a body that ends before the final boundary, or a boundary line followed by
        // unexpected data, as a plain IOException, which can't be told apart from other I/O failures by type. Match the exact
        // type (BadHttpRequestException and other IOException subclasses are excluded) and the framework messages so that
        // real I/O failures still return 500.
        private static bool IsMalformedMultipartBody(IOException exception)
        {
            return exception.GetType() == typeof(IOException)
                && (exception.Message.StartsWith(MultipartUnexpectedEndOfStreamMessage, StringComparison.Ordinal)
                    || exception.Message.StartsWith(MultipartUnexpectedBoundaryDataMessage, StringComparison.Ordinal));
        }

        private async Task WriteInvalidFormBodyResponseAsync(HttpContext context, Exception exception, int statusCode)
        {
            // The exception message is not returned to the caller: it can contain content from the request.
            _logger.LogWarning(
                "Rejecting POST search with status code {StatusCode} due to invalid form body ({ExceptionType}).",
                statusCode,
                exception.GetType().Name);

            var body = new
            {
                resourceType = nameof(OperationOutcome),
                id = Guid.NewGuid().ToString(),
                meta = new
                {
                    lastUpdated = Clock.UtcNow.ToString("o"),
                },
                issue = new[]
                {
                    new
                    {
                        severity = OperationOutcome.IssueSeverity.Error.GetLiteral(),
                        code = OperationOutcome.IssueType.Invalid.GetLiteral(),
                        diagnostics = Api.Resources.InvalidFormBody,
                    },
                },
            };

            // Response.Clear() is deliberately not called: nothing has been written yet, and it would drop
            // the security headers added by earlier middleware.
            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsJsonAsync(body);
        }

        private static QueryCollection GetUniqueFormAndQueryStringKeyValues(NameValueCollection queryCollection, IFormCollection formCollection)
        {
            var uniquePairs = new Dictionary<string, StringValues>();

            foreach (string key in queryCollection.Keys)
            {
                StringValues values = queryCollection.GetValues(key);
                GetUniqueKeyValuesCore(uniquePairs, key, values);
            }

            foreach (var key in formCollection.Keys)
            {
                StringValues values = formCollection[key];
                GetUniqueKeyValuesCore(uniquePairs, key, values);
            }

            return new QueryCollection(uniquePairs);
        }

        private static void GetUniqueKeyValuesCore(Dictionary<string, StringValues> uniquePairs, string key, StringValues values)
        {
            // this discovers the possible multiple values for a key and of course makes sure they're unique
            if (uniquePairs.TryGetValue(key, out StringValues existingValue))
            {
                uniquePairs[key] = values.Union(existingValue).ToArray();
            }
            else
            {
                uniquePairs.Add(key, new StringValues(values.Distinct().ToArray()));
            }
        }
    }
}
