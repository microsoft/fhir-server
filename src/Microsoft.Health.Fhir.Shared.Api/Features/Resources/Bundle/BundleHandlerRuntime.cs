// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using EnsureThat;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Fhir.Api.Features.Bundle;
using Microsoft.Health.Fhir.Api.Features.Headers;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features;
using Microsoft.Health.Fhir.Core.Models;
using static Hl7.Fhir.Model.Bundle;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Api.Features.Resources.Bundle
{
    /// <summary>
    /// Set of static methods used as part of the bundle handling logic.
    /// </summary>
    public static class BundleHandlerRuntime
    {
        /// <summary>
        /// Query parameters that do not make a bundle entry conditional.
        /// </summary>
        public static readonly string[] NonConditionalQueryParameters = new string[]
        {
            KnownQueryParameterNames.MetaHistory,
        };

        /// <summary>
        /// Determines whether a bundle entry represents a conditional operation.
        /// </summary>
        /// <param name="request">The bundle entry's request component.</param>
        /// <returns>Whether the request has conditional search criteria.</returns>
        public static bool IsConditionalOperation(this RequestComponent request)
        {
            EnsureArg.IsNotNull(request, nameof(request));

            if (!string.IsNullOrWhiteSpace(request.IfNoneExist))
            {
                return true;
            }

            bool isConditionalWrite = request.Method == HTTPVerb.PUT || request.Method == HTTPVerb.DELETE;
#if !STU3
            isConditionalWrite = isConditionalWrite || request.Method == HTTPVerb.PATCH;
#endif

            if (!isConditionalWrite || string.IsNullOrWhiteSpace(request.Url) || !request.Url.Contains('?', StringComparison.Ordinal))
            {
                return false;
            }

            string queryString = request.Url.Split('?').Last();
            IEnumerable<string> queryParameters = queryString.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(parameter => parameter.Split('=', 2)[0]);

            return queryParameters.Any(parameter => !NonConditionalQueryParameters.Contains(parameter));
        }

        /// <summary>
        /// Delay logic used in case of retry operations.
        /// </summary>
        public static async Task DelayWithRetryAfterAsync(HttpContext httpContext, CancellationToken cancellationToken)
        {
            int retryDelay = 2;

            var retryAfterValues = httpContext.Response.Headers.GetCommaSeparatedValues("Retry-After");
            if (retryAfterValues != StringValues.Empty && int.TryParse(retryAfterValues[0], out var retryHeaderValue))
            {
                if (retryHeaderValue > 0 && retryHeaderValue <= 15)
                {
                    retryDelay = retryHeaderValue;
                }
            }

            await Task.Delay(retryDelay * 1000, cancellationToken); // multiply by 1000 as retry-header specifies delay in seconds
        }

        /// <summary>
        /// Prepares a bundle entry's <see cref="HttpContext"/> to be invoked again after a throttled attempt.
        /// The request body is rewound so the retry reads the full payload, and the response body, status code
        /// and headers written by the previous attempt are discarded so they don't leak into the retry's response.
        /// </summary>
        /// <param name="httpContext">The bundle entry's HTTP context.</param>
        public static void ResetHttpContextForRetry(HttpContext httpContext)
        {
            EnsureArg.IsNotNull(httpContext, nameof(httpContext));

            if (httpContext.Request.Body != null && httpContext.Request.Body.CanSeek)
            {
                httpContext.Request.Body.Seek(0, SeekOrigin.Begin);
            }

            httpContext.Response.Body?.Dispose();
            httpContext.Response.Body = new MemoryStream();

            // Cleared in place: the entry's FHIR request context holds a reference to this dictionary.
            httpContext.Response.Headers.Clear();
            httpContext.Response.StatusCode = StatusCodes.Status200OK;

            IHttpResponseFeature responseFeature = httpContext.Features.Get<IHttpResponseFeature>();
            if (responseFeature != null)
            {
                responseFeature.ReasonPhrase = null;
            }
        }

        /// <summary>
        /// Reads the Retry-After value, in seconds, that a bundle entry returned.
        /// </summary>
        /// <param name="httpContext">The bundle entry's HTTP context.</param>
        /// <returns>The retry-after interval, or <c>null</c> if the entry didn't return a valid one.</returns>
        public static TimeSpan? GetRetryAfter(HttpContext httpContext)
        {
            if (httpContext?.Response?.Headers == null)
            {
                return null;
            }

            StringValues retryAfterValues = httpContext.Response.Headers.GetCommaSeparatedValues(KnownHeaders.RetryAfter);
            if (retryAfterValues != StringValues.Empty && int.TryParse(retryAfterValues[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int retryAfterSeconds) && retryAfterSeconds > 0)
            {
                return TimeSpan.FromSeconds(retryAfterSeconds);
            }

            return null;
        }

        /// <summary>
        /// Given a list of exceptions raised during a bundle execution, prioritizes the exceptions of type <see cref="FhirTransactionFailedException"/>, based on their status code, to determine which exception should be returned to the customer.
        /// </summary>
        public static FhirTransactionFailedException GetPrioritizedClientException(Exception exception)
        {
            if (exception == null)
            {
                return null;
            }

            // Scenario 1 - When the exception is an AggregateException and there are inner exceptions to be analized.
            if (exception is AggregateException aggregateException && aggregateException.InnerExceptions != null && aggregateException.InnerExceptions.Any())
            {
                IEnumerable<FhirTransactionFailedException> failedTransactionExceptions = aggregateException.Flatten().InnerExceptions.OfType<FhirTransactionFailedException>().ToList();

                if (failedTransactionExceptions.Any())
                {
                    // Ensure that, if a transaction fails with a client error, then the exception with the customer error is prioritized.
                    FhirTransactionFailedException customerException = failedTransactionExceptions
                        .FirstOrDefault(e =>
                            e.ResponseStatusCode != HttpStatusCode.FailedDependency &&
                            e.ResponseStatusCode != HttpStatusCode.RequestTimeout);

                    if (customerException != null)
                    {
                        return customerException;
                    }

                    // At this point, prioritize other types of client errors.
                    return failedTransactionExceptions.FirstOrDefault();
                }
            }

            // Scenario 2 - When the exception is not an AggregateException.
            if (exception is FhirTransactionFailedException transactionFailedException)
            {
                return transactionFailedException;
            }

            return null;
        }

        /// <summary>
        /// Returns the Bundle Processing Logic to be used for the current request, based on the presence of the Bundle-Processing-Logic header and the validity of its value.
        /// </summary>
        public static BundleProcessingLogic GetBundleProcessingLogic(BundleConfiguration bundleConfiguration, HttpContext outerHttpContext, BundleType? bundleType)
        {
            EnsureArg.IsNotNull(outerHttpContext, nameof(outerHttpContext));

            if (bundleType.HasValue)
            {
                if (bundleType.Value == BundleType.Transaction)
                {
                    // For transactions, the default processing logic is parallel.
                    return outerHttpContext.GetBundleProcessingLogic(bundleConfiguration.TransactionDefaultProcessingLogic);
                }
                else if (bundleType.Value == BundleType.Batch)
                {
                    // For batch, the default processing logic is parallel.
                    return outerHttpContext.GetBundleProcessingLogic(bundleConfiguration.BatchDefaultProcessingLogic);
                }
            }

            // Reaching this part of the code means that the bundle type is not set or it's using an invalid value.
            // Returning sequential as the default processing logic for both cases.
            return BundleProcessingLogic.Sequential;
        }

        /// <summary>
        /// Determines whether a bundle has been cancelled by the client.
        /// If the cancellation is requested and the elapsed time is less than the max bundle execution time, it is assumed that the client cancelled the request.
        /// </summary>
        public static bool HasCancellationHappenedBeforeMaxExecutionTime(TimeSpan elapsedTime, BundleConfiguration bundleConfiguration, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(bundleConfiguration, nameof(bundleConfiguration));

            return cancellationToken.IsCancellationRequested && elapsedTime.TotalSeconds < bundleConfiguration.MaxExecutionTimeInSeconds;
        }

        /// <summary>
        /// Determines whether a transaction entry failed. An entry fails when its status isn't successful, or when its
        /// <c>response.outcome</c> has an error or fatal issue. A successful entry whose outcome has only information or warning
        /// issues, for example when the client sent <c>Prefer: return=OperationOutcome</c>, doesn't fail the transaction.
        /// </summary>
        /// <param name="entryComponent">The entry returned for the request.</param>
        /// <param name="httpStatusCode">The final status code of the entry.</param>
        /// <returns><c>true</c> if the transaction must fail.</returns>
        public static bool IsFailedTransactionEntry(EntryComponent entryComponent, HttpStatusCode httpStatusCode)
        {
            EnsureArg.IsNotNull(entryComponent, nameof(entryComponent));

            if (entryComponent.Response?.Outcome == null)
            {
                return false;
            }

            if ((int)httpStatusCode < 200 || (int)httpStatusCode > 299)
            {
                return true;
            }

            if (entryComponent.Response.Outcome is not Hl7.Fhir.Model.OperationOutcome outcome)
            {
                return true;
            }

            return outcome.Issue.Count == 0 || outcome.Issue.Any(issue =>
                issue.Severity != Hl7.Fhir.Model.OperationOutcome.IssueSeverity.Information &&
                issue.Severity != Hl7.Fhir.Model.OperationOutcome.IssueSeverity.Warning);
        }

        internal static bool IsBundleProcessingLogicValid(HttpContext outerHttpContext)
        {
            EnsureArg.IsNotNull(outerHttpContext, nameof(outerHttpContext));

            return outerHttpContext.IsBundleProcessingLogicValid();
        }
    }
}
