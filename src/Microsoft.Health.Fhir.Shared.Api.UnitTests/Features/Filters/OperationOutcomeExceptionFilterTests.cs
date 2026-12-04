// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using FluentValidation.Results;
using Hl7.Fhir.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Api.Features.Audit;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Api.Features.ActionResults;
using Microsoft.Health.Fhir.Api.Features.Bundle;
using Microsoft.Health.Fhir.Api.Features.Exceptions;
using Microsoft.Health.Fhir.Api.Features.Filters;
using Microsoft.Health.Fhir.Api.Features.Routing;
using Microsoft.Health.Fhir.Core.Exceptions;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.ConvertData.Models;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Validation;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Core.UnitTests.Features.Context;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Microsoft.Net.Http.Headers;
using NSubstitute;
using Xunit;

namespace Microsoft.Health.Fhir.Api.UnitTests.Features.Filters
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Web)]
    public class OperationOutcomeExceptionFilterTests
    {
        private readonly ActionExecutedContext _context;
        private readonly RequestContextAccessor<IFhirRequestContext> _fhirRequestContextAccessor = Substitute.For<RequestContextAccessor<IFhirRequestContext>>();
        private readonly DefaultFhirRequestContext _fhirRequestContext = new DefaultFhirRequestContext();
        private readonly ILogger<OperationOutcomeExceptionFilterAttribute> _logger = Substitute.For<ILogger<OperationOutcomeExceptionFilterAttribute>>();
        private readonly string _correlationId = Guid.NewGuid().ToString();

        public OperationOutcomeExceptionFilterTests()
        {
            _context = new ActionExecutedContext(
                new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()),
                new List<IFilterMetadata>(),
                FilterTestsHelper.CreateMockFhirController());

            _fhirRequestContext.CorrelationId = _correlationId;
            _fhirRequestContextAccessor.RequestContext.Returns(_fhirRequestContext);
        }

        [Fact]
        public void GivenAFhirBasedException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            var filter = new OperationOutcomeExceptionFilterAttribute(_fhirRequestContextAccessor, _logger);

            _context.Exception = Substitute.For<FhirException>();

            filter.OnActionExecuted(_context);

            var result = _context.Result as OperationOutcomeResult;

            Assert.NotNull(result);
            Assert.Equal(_correlationId, result.Result.Id);
        }

        [Fact]
        public void GivenAResourceGoneExceptionException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            var filter = new OperationOutcomeExceptionFilterAttribute(_fhirRequestContextAccessor, _logger);

            _context.Exception = new ResourceGoneException(new ResourceKey<Observation>("id1", "version2"));

            filter.OnActionExecuted(_context);

            var result = _context.Result as OperationOutcomeResult;

            Assert.NotNull(result);
            Assert.Equal(HttpStatusCode.Gone, result.StatusCode);
            Assert.Equal("W/\"version2\"", result.Headers[HeaderNames.ETag]);

            var operation = result.Result;
            Assert.NotNull(operation);
            Assert.Equal(_correlationId, result.Result.Id);
        }

        [Fact]
        public void GivenAResourceNotFoundExceptionException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new ResourceNotFoundException("Exception"), HttpStatusCode.NotFound);
        }

        [Fact]
        public void GivenAFhirBasedExceptionWithIssueMessage_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcomeWithIssueComponent()
        {
            var reason = "This is a test reason.";

            var operation = ValidateOperationOutcome(
                Substitute.For<FhirException>(new OperationOutcomeIssue(
                    OperationOutcomeConstants.IssueSeverity.Error,
                    OperationOutcomeConstants.IssueType.Invalid,
                    reason)),
                HttpStatusCode.BadRequest).Result;

            Assert.Equal(reason, operation.Issue[0].Diagnostics);
        }

        [Fact]
        public void GivenAResourceNotValidExceptionException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            var propertyName = "test";
            var reason = "This is a test reason.";

            OperationOutcome operation = ValidateOperationOutcome(
                new ResourceNotValidException(new List<ValidationFailure>
                {
                    new ValidationFailure(propertyName, reason),
                }),
                HttpStatusCode.BadRequest).Result;

            Assert.Equal(reason, operation.Issue[0].Diagnostics);
        }

        [Fact]
        public void GivenAnUnsupportedMediaExceptionException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new UnsupportedMediaTypeException("Unsupported Media"), HttpStatusCode.UnsupportedMediaType);
        }

        [Fact]
        public void GivenAnInvalidSearchOperationException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new InvalidSearchOperationException("Invalid search parameter."), HttpStatusCode.Forbidden);
        }

        [Fact]
        public void GivenASearchOperationNotSupportedException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new SearchOperationNotSupportedException("Not supported."), HttpStatusCode.Forbidden);
        }

        [Fact]
        public void GivenARequestRateExceededException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            TimeSpan retryAfter = TimeSpan.FromSeconds(1.5);

            OperationOutcomeResult result = ValidateOperationOutcome(new RequestRateExceededException(retryAfter), (HttpStatusCode)429);

            Assert.Contains(
                result.Headers,
                h => string.Equals(h.Key, "x-ms-retry-after-ms", StringComparison.Ordinal) && string.Equals(h.Value, "1500", StringComparison.Ordinal));
        }

        [Fact]
        public void GivenARequestNotValidException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new RequestNotValidException("Invalid request."), HttpStatusCode.BadRequest);
        }

        [Fact]
        public void GivenAnOperationNotImplementedException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new OperationNotImplementedException("Not implemented."), HttpStatusCode.MethodNotAllowed);
        }

        [Fact]
        public void GivenAJobNotFoundException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new JobNotFoundException("Job not found."), HttpStatusCode.NotFound);
        }

        [Theory]
        [InlineData(HttpStatusCode.BadRequest)]
        [InlineData(HttpStatusCode.InternalServerError)]
        public void GivenAnOperationFailedException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome(HttpStatusCode statusCode)
        {
            ValidateOperationOutcome(new OperationFailedException("Operation failed.", statusCode), statusCode);
        }

        [Theory]
        [InlineData(HttpStatusCode.BadRequest)]
        [InlineData(HttpStatusCode.PreconditionFailed)]
        [InlineData(HttpStatusCode.NotFound)]
        public void GivenATransactionFailedException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome(HttpStatusCode statusCode)
        {
            ValidateOperationOutcome(new FhirTransactionFailedException("Transaction failed.", statusCode, Array.Empty<OperationOutcomeIssue>()), statusCode);
        }

        [Theory]
        [InlineData(7, "7")]
        [InlineData(null, "1")]
        public void GivenAThrottledTransactionFailedException_WhenExecutingAnAction_ThenTheResponseHasRetryAfter(int? retryAfterSeconds, string expectedRetryAfter)
        {
            TimeSpan? retryAfter = retryAfterSeconds.HasValue ? TimeSpan.FromSeconds(retryAfterSeconds.Value) : null;

            OperationOutcomeResult result = ValidateOperationOutcome(
                new FhirTransactionFailedException("Transaction failed.", HttpStatusCode.TooManyRequests, Array.Empty<OperationOutcomeIssue>(), retryAfter),
                HttpStatusCode.TooManyRequests);

            Assert.Contains(result.Headers, h => string.Equals(h.Key, "Retry-After", StringComparison.OrdinalIgnoreCase) && string.Equals(h.Value, expectedRetryAfter, StringComparison.Ordinal));
        }

        [Fact]
        public void GivenANonThrottledTransactionFailedException_WhenExecutingAnAction_ThenTheResponseHasNoRetryAfter()
        {
            OperationOutcomeResult result = ValidateOperationOutcome(
                new FhirTransactionFailedException("Transaction failed.", HttpStatusCode.BadRequest, Array.Empty<OperationOutcomeIssue>(), TimeSpan.FromSeconds(7)),
                HttpStatusCode.BadRequest);

            Assert.DoesNotContain(result.Headers, h => string.Equals(h.Key, "Retry-After", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void GivenANotAcceptableException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new NotAcceptableException("Not acceptable."), HttpStatusCode.NotAcceptable);
        }

        [Fact]
        public void GivenARequestEntityTooLargeException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new RequestEntityTooLargeException(), HttpStatusCode.RequestEntityTooLarge);
        }

        [Fact]
        public void GivenCustomerManagedKeyException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new CustomerManagedKeyException("A customer-managed key error message"), HttpStatusCode.Forbidden);
        }

        [Fact]
        public void GivenABundleEntryLimitExceededException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new BundleEntryLimitExceededException("Bundle entry limit exceeded."), HttpStatusCode.BadRequest);
        }

        [Fact]
        public void GivenATransactionFailedExceptionException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new TransactionFailedException(), HttpStatusCode.InternalServerError);
        }

        [Fact]
        public void GivenAFormatException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new FormatException("Invalid format"), HttpStatusCode.BadRequest);
        }

        [Fact]
        public void GivenAnUnrecognizedException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new Exception(), HttpStatusCode.InternalServerError);
        }

        [Fact]
        public void GivenALoginFailedForUserException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new LoginFailedForUserException(Core.Resources.InternalServerError), HttpStatusCode.Unauthorized);
        }

        [Fact]
        public void GivenAnUnrecognizedExceptionAndInnerException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new Exception(null, new Exception()), HttpStatusCode.InternalServerError);
        }

        [Fact]
        public void GivenARequestRateExceededExceptionAsAnInnerException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new Exception(null, new RequestRateExceededException(null)), HttpStatusCode.TooManyRequests);
        }

        [Fact]
        public void GivenATransactionDeadlockException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new TransactionDeadlockException(Core.Resources.TransactionDeadlock), HttpStatusCode.Conflict);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenCancellationOnlyNestedDeleteFailures_WhenExecutingAnAction_ThenTimeoutPreservesTheExceptionAndPartialResults(bool clientDisconnected)
        {
            // Arrange
            _context.HttpContext.RequestAborted = new System.Threading.CancellationToken(clientDisconnected);
            var partialResults = new Dictionary<string, long> { ["Patient"] = 2 };
            var exception = new IncompleteOperationException<IDictionary<string, long>>(
                new AggregateException(
                    new IncompleteOperationException<Dictionary<string, long>>(
                        new System.Threading.Tasks.TaskCanceledException(), partialResults),
                    new AggregateException(
                        new System.OperationCanceledException(),
                        new IncompleteOperationException<IDictionary<string, long>>(
                            new System.OperationCanceledException(), partialResults))),
                partialResults);

            // Act
            var result = ValidateOperationOutcome(exception, HttpStatusCode.RequestTimeout);

            // Assert
            var issue = Assert.Single(result.Result.Issue);
            Assert.Equal(OperationOutcome.IssueSeverity.Error, issue.Severity);
            Assert.Equal(OperationOutcome.IssueType.Timeout, issue.Code);
            Assert.Equal(Core.Resources.OperationCanceled, issue.Diagnostics);
            Assert.True(_context.ExceptionHandled);
            Assert.Same(exception, _context.Exception);
            Assert.Same(partialResults, exception.PartialResults);
            Assert.Equal(2, exception.PartialResults["Patient"]);
            var log = Assert.Single(_logger.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ILogger.Log)).GetArguments();
            Assert.Equal(LogLevel.Warning, log[0]);
            Assert.Same(exception, log[3]);
            Assert.Contains(new KeyValuePair<string, object>("ClientDisconnected", clientDisconnected), (IReadOnlyList<KeyValuePair<string, object>>)log[2]);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(6)]
        [InlineData(7)]
        public void GivenRealOrUnknownDeleteFailures_WhenExecutingAnAction_ThenCancellationDoesNotHideTheFailure(int failureKind)
        {
            // Arrange
            _context.HttpContext.RequestAborted = new System.Threading.CancellationToken(canceled: true);
            Exception failure = failureKind switch
            {
                0 => new InvalidOperationException("Storage failure."),
                1 => new AggregateException(new System.OperationCanceledException(), new InvalidOperationException("Storage failure.")),
                2 => new AggregateException(new InvalidOperationException("Storage failure."), new System.OperationCanceledException()),
                3 => new AggregateException(),
                4 => new Exception("Unknown wrapper.", new System.OperationCanceledException()),
                5 => new AggregateException(new System.OperationCanceledException(), new AggregateException()),
                6 => new IncompleteOperationException<int>(new System.OperationCanceledException(), 0),
                7 => new BundleOrchestratorOperationCanceledException("Bundle cancellation."),
                _ => throw new ArgumentOutOfRangeException(nameof(failureKind)),
            };
            var partialResults = new Dictionary<string, long> { ["Patient"] = 2 };
            var exception = new IncompleteOperationException<IDictionary<string, long>>(
                new AggregateException(new IncompleteOperationException<Dictionary<string, long>>(failure, partialResults)),
                partialResults);

            // Act
            var result = ValidateOperationOutcome(exception, HttpStatusCode.InternalServerError);

            // Assert
            Assert.Equal(OperationOutcome.IssueType.Unknown, Assert.Single(result.Result.Issue).Code);
            Assert.Same(exception, _context.Exception);
            Assert.Equal(2, exception.PartialResults["Patient"]);
            var log = Assert.Single(_logger.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ILogger.Log)).GetArguments();
            Assert.Equal(LogLevel.Error, log[0]);
            Assert.Same(exception, log[3]);
        }

        [Fact]
        public void GivenAnUnrelatedIncompleteOperationCanceled_WhenExecutingAnAction_ThenItsClassificationIsUnchanged()
        {
            // Arrange
            var exception = new IncompleteOperationException<int>(new System.OperationCanceledException(), 1);

            // Act
            var result = ValidateOperationOutcome(exception, HttpStatusCode.InternalServerError);

            // Assert
            Assert.Equal(OperationOutcome.IssueType.Unknown, Assert.Single(result.Result.Issue).Code);
        }

        [Fact]
        public void GivenAnOperationCanceledException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(new System.OperationCanceledException(), HttpStatusCode.RequestTimeout);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GivenABundleOrchestratorOperationCanceledException_WhenExecutingAnAction_ThenTheResponseShouldBeFailedDependency(bool wrapped)
        {
            var exception = new BundleOrchestratorOperationCanceledException("The bundle operation was canceled.");

            OperationOutcomeResult result = ValidateOperationOutcome(wrapped ? new Exception(null, exception) : exception, HttpStatusCode.FailedDependency);

            OperationOutcome.IssueComponent issue = Assert.Single(result.Result.Issue);
            Assert.Equal(OperationOutcome.IssueType.Processing, issue.Code);
            Assert.Equal(Core.Resources.TransactionEntryFailedDependency, issue.Diagnostics);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public void GivenAnOperationCanceledException_WhenExecutingAnAction_ThenTheCancellationShouldBeLoggedOnceWithClientDisconnected(bool clientDisconnected, bool wrapped)
        {
            _context.HttpContext.RequestAborted = new System.Threading.CancellationToken(clientDisconnected);
            var exception = new System.OperationCanceledException();

            OperationOutcomeResult result = ValidateOperationOutcome(wrapped ? new Exception(null, exception) : exception, HttpStatusCode.RequestTimeout);

            Assert.Equal(OperationOutcome.IssueType.Timeout, Assert.Single(result.Result.Issue).Code);
            object[] logArgs = Assert.Single(_logger.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ILogger.Log)).GetArguments();
            Assert.Equal(LogLevel.Warning, logArgs[0]);
            Assert.Same(exception, logArgs[3]);
            Assert.Contains(new KeyValuePair<string, object>("ClientDisconnected", clientDisconnected), (IReadOnlyList<KeyValuePair<string, object>>)logArgs[2]);
        }

        [Fact]
        public void GivenAFhirTransactionCancelledException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(
                new FhirTransactionCancelledException(
                    Guid.NewGuid().ToString(),
                    new List<OperationOutcomeIssue>()),
                HttpStatusCode.RequestTimeout);
        }

        [Fact]
        public void GivenAnAzureContainerRegistryTokenException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(
                new AzureContainerRegistryTokenException(
                    Guid.NewGuid().ToString(),
                    HttpStatusCode.Unauthorized),
                HttpStatusCode.Unauthorized);
        }

        [Fact]
        public void GivenAnOverflowException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome()
        {
            ValidateOperationOutcome(
                new OverflowException(Guid.NewGuid().ToString()),
                HttpStatusCode.BadRequest);
        }

        [Fact]
        public void GivenANullException_WhenExecutingAnAction_ThenTheResponseShouldBeNull()
        {
            var filter = new OperationOutcomeExceptionFilterAttribute(
                _fhirRequestContextAccessor,
                _logger);
            _context.Exception = null;
            _context.Result = null;

            filter.OnActionExecuted(_context);
            Assert.Null(_context.Result);
        }

        [Theory]
        [InlineData(HttpStatusCode.BadRequest, true)]
        [InlineData(HttpStatusCode.InternalServerError, false)]
        public void GivenAnEverythingOperationException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome(
            HttpStatusCode statusCode,
            bool addContentLocation)
        {
            var contentLocation = default(string);
            if (addContentLocation)
            {
                contentLocation = "http://example.com/fhir/location";
            }

            var result = ValidateOperationOutcome(
                new EverythingOperationException(
                    Guid.NewGuid().ToString(),
                    statusCode,
                    contentLocation),
                statusCode);
            if (addContentLocation)
            {
                Assert.Contains(
                    result.Headers,
                    x =>
                    {
                        return string.Equals(x.Key, HeaderNames.ContentLocation, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(x.Value, contentLocation, StringComparison.OrdinalIgnoreCase);
                    });
            }
            else
            {
                Assert.DoesNotContain(
                    result.Headers,
                    x =>
                    {
                        return string.Equals(x.Key, HeaderNames.ContentLocation, StringComparison.OrdinalIgnoreCase);
                    });
            }
        }

        [Theory]
        [InlineData(true, "Validate", HttpStatusCode.OK)]
        [InlineData(true, "Fhir", HttpStatusCode.BadRequest)]
        [InlineData(false, null, HttpStatusCode.BadRequest)]
        public void GivenAResourceNotValidException_WhenExecutingAnAction_ThenTheResponseShouldBeAnOperationOutcome(
            bool controllerDescriptor,
            string controllerName,
            HttpStatusCode statusCode)
        {
            _context.Exception = new ResourceNotValidException(new List<ValidationFailure>());
            if (controllerDescriptor)
            {
                _context.ActionDescriptor = new ControllerActionDescriptor
                {
                    ControllerName = controllerName,
                };
            }

            var filter = new OperationOutcomeExceptionFilterAttribute(
                _fhirRequestContextAccessor,
                _logger);
            filter.OnActionExecuted(_context);

            var result = Assert.IsType<OperationOutcomeResult>(_context.Result);
            Assert.NotNull(result);
            Assert.Equal(statusCode, result.StatusCode);
            Assert.Equal(_correlationId, result.Result.Id);
        }

        [Fact]
        public void GivenAFhirException_WhenHandling_ThenTheResponseShouldHaveTheCorrectStatusCode()
        {
            var exceptionsToStatusCodes = new Dictionary<Type, HttpStatusCode>
            {
                [typeof(UnauthorizedFhirActionException)] = HttpStatusCode.Forbidden,
                [typeof(ResourceGoneException)] = HttpStatusCode.Gone,
                [typeof(ResourceNotFoundException)] = HttpStatusCode.NotFound,
                [typeof(JobNotFoundException)] = HttpStatusCode.NotFound,
                [typeof(JobConflictException)] = HttpStatusCode.Conflict,
                [typeof(MethodNotAllowedException)] = HttpStatusCode.MethodNotAllowed,
                [typeof(OpenIdConfigurationException)] = HttpStatusCode.ServiceUnavailable,
                [typeof(ResourceNotValidException)] = HttpStatusCode.BadRequest,
                [typeof(IncompleteDeleteException)] = HttpStatusCode.RequestEntityTooLarge,
                [typeof(BadRequestException)] = HttpStatusCode.BadRequest,
                [typeof(RequestNotValidException)] = HttpStatusCode.BadRequest,
                [typeof(BundleEntryLimitExceededException)] = HttpStatusCode.BadRequest,
                [typeof(ProvenanceHeaderException)] = HttpStatusCode.BadRequest,
                [typeof(RequestTooCostlyException)] = HttpStatusCode.BadRequest,
                [typeof(TransactionDeadlockException)] = HttpStatusCode.Conflict,
                [typeof(ResourceConflictException)] = HttpStatusCode.Conflict,
                [typeof(PreconditionFailedException)] = HttpStatusCode.PreconditionFailed,
                [typeof(InvalidSearchOperationException)] = HttpStatusCode.Forbidden,
                [typeof(SearchOperationNotSupportedException)] = HttpStatusCode.Forbidden,
                [typeof(CustomerManagedKeyException)] = HttpStatusCode.Forbidden,
                [typeof(ServerSideRequestForgeryException)] = HttpStatusCode.Forbidden,
                [typeof(UnsupportedConfigurationException)] = HttpStatusCode.InternalServerError,
                [typeof(OperationNotImplementedException)] = HttpStatusCode.MethodNotAllowed,
                [typeof(NotAcceptableException)] = HttpStatusCode.NotAcceptable,
                [typeof(RequestEntityTooLargeException)] = HttpStatusCode.RequestEntityTooLarge,
                [typeof(ResourceSqlException)] = HttpStatusCode.InternalServerError,
                [typeof(ResourceSqlTruncateException)] = HttpStatusCode.BadRequest,
                [typeof(ConvertDataFailedException)] = HttpStatusCode.BadRequest,
                [typeof(FetchTemplateCollectionFailedException)] = HttpStatusCode.InternalServerError,
                [typeof(ConvertDataUnhandledException)] = HttpStatusCode.InternalServerError,
                [typeof(ConvertDataTimeoutException)] = HttpStatusCode.GatewayTimeout,
                [typeof(ConfigureCustomSearchException)] = HttpStatusCode.FailedDependency,
                [typeof(MemberMatchMatchingException)] = HttpStatusCode.UnprocessableEntity,
                [typeof(RequestTimeoutException)] = HttpStatusCode.RequestTimeout,
                [typeof(LoginFailedForUserException)] = HttpStatusCode.Unauthorized,
            };

            foreach (var type in exceptionsToStatusCodes.Keys)
            {
                var exception = default(Exception);
                try
                {
                    exception = (Exception)CreateObject(
                        type,
                        type == typeof(RequestNotValidException) ? "Invalid" : null);
                }
                catch (Exception ex)
                {
                    Assert.Fail($"Failed to create an exception of type {type.FullName}: {ex}");
                }

                ValidateOperationOutcome(exception, exceptionsToStatusCodes[type]);
            }
        }

        [Fact]
        public void GivenAHealthException_WhenHandling_ThenTheResponseShouldHaveTheCorrectStatusCode()
        {
            var exceptionsToStatusCodes = new Dictionary<Type, HttpStatusCode>
            {
                [typeof(RequestRateExceededException)] = HttpStatusCode.TooManyRequests,
                [typeof(UnsupportedMediaTypeException)] = HttpStatusCode.UnsupportedMediaType,
                [typeof(ServiceUnavailableException)] = HttpStatusCode.ServiceUnavailable,
                [typeof(TransactionFailedException)] = HttpStatusCode.InternalServerError,
                [typeof(AuditException)] = HttpStatusCode.BadRequest,
                [typeof(AuditHeaderCountExceededException)] = HttpStatusCode.RequestHeaderFieldsTooLarge,
                [typeof(AuditHeaderTooLargeException)] = HttpStatusCode.RequestHeaderFieldsTooLarge,
                [typeof(MicrosoftHealthException)] = HttpStatusCode.InternalServerError,
            };

            foreach (var type in exceptionsToStatusCodes.Keys)
            {
                var exception = default(Exception);
                try
                {
                    exception = (Exception)CreateObject(type);
                }
                catch (Exception ex)
                {
                    Assert.Fail($"Failed to create an exception of type {type.FullName}: {ex}");
                }

                ValidateOperationOutcome(exception, exceptionsToStatusCodes[type]);
            }
        }

        [Fact]
        public void GivenAPreconditionFailedExceptionAndALongUriWarning_WhenExecutingAnAction_ThenTheWarningIsAddedOnce()
        {
            OperationOutcomeIssue warning = LongUriSearchValueIssue.Create(new[] { "_profile" }, 256);
            _fhirRequestContext.BundleIssues.Add(warning);
            _fhirRequestContext.BundleIssues.Add(LongUriSearchValueIssue.Create(new[] { "_profile" }, 256));
            _fhirRequestContext.BundleIssues.Add(new OperationOutcomeIssue(OperationOutcomeConstants.IssueSeverity.Warning, OperationOutcomeConstants.IssueType.Informational, "unrelated"));

            OperationOutcomeResult result = ValidateOperationOutcome(new PreconditionFailedException("multiple matches"), HttpStatusCode.PreconditionFailed);

            Assert.Collection(
                result.Result.Issue,
                i => Assert.Equal("multiple matches", i.Diagnostics),
                i =>
                {
                    Assert.Equal(OperationOutcome.IssueSeverity.Warning, i.Severity);
                    Assert.Equal(warning.Diagnostics, i.Diagnostics);
                });
        }

        [Fact]
        public void GivenABadRequestExceptionAndALongUriWarning_WhenExecutingAnAction_ThenTheWarningIsNotAdded()
        {
            _fhirRequestContext.BundleIssues.Add(LongUriSearchValueIssue.Create(new[] { "_profile" }, 256));

            OperationOutcomeResult result = ValidateOperationOutcome(new BadRequestException("bad"), HttpStatusCode.BadRequest);

            Assert.Equal("bad", Assert.Single(result.Result.Issue).Diagnostics);
        }

        private OperationOutcomeResult ValidateOperationOutcome(Exception exception, HttpStatusCode expectedStatusCode)
        {
            var filter = new OperationOutcomeExceptionFilterAttribute(_fhirRequestContextAccessor, _logger);

            _context.Exception = exception;

            filter.OnActionExecuted(_context);

            var result = _context.Result as OperationOutcomeResult;

            Assert.NotNull(result);
            Assert.Equal(expectedStatusCode, result.StatusCode);
            Assert.Equal(_correlationId, result.Result.Id);

            Assert.IsType<OperationOutcomeResult>(result);

            return result;
        }

        private static object CreateObject(Type type, string defaultStringValue = null)
        {
            if (type == null)
            {
                return null;
            }

            switch (type)
            {
                case Type t when t == typeof(string):
                    return defaultStringValue ?? Guid.NewGuid().ToString();

                case Type t when t == typeof(ResourceKey):
                    return new ResourceKey(KnownResourceTypes.Parameters, Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

                case Type t when t.IsArray:
                    return Array.CreateInstance(t.GetElementType(), 0);

                case Type t when t.IsGenericType && t.GetInterfaces().Any(x => x.GetGenericTypeDefinition() == typeof(IEnumerable<>)):
                    var listType = typeof(List<>).MakeGenericType(t.GetGenericArguments());
                    return Activator.CreateInstance(listType);

                default:
                    break;
            }

            var bindingFlags = BindingFlags.Instance | BindingFlags.Public;
            var ctors = type.GetConstructors().OrderBy(x => x.GetParameters().Length).ToList();
            if (!ctors.Any())
            {
                bindingFlags = BindingFlags.Instance | BindingFlags.NonPublic;
                ctors = type.GetConstructors(bindingFlags).OrderBy(x => x.GetParameters().Length).ToList();
            }

            foreach (var ctor in ctors)
            {
                var parameters = new List<object>();
                foreach (var p in ctor.GetParameters())
                {
                    parameters.Add(CreateObject(p.ParameterType, defaultStringValue));
                }

                return Activator.CreateInstance(type, bindingFlags, null, parameters.ToArray(), null);
            }

            return null;
        }
    }
}
