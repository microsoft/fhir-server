// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using Hl7.Fhir.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Health.Fhir.Api.Features.Bundle;
using Microsoft.Health.Fhir.Api.Features.Resources.Bundle;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;
using static Hl7.Fhir.Model.Bundle;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Api.UnitTests.Features.Resources.Bundle
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Bundle)]
    public class BundleHandlerRuntimeTests
    {
        private readonly BundleConfiguration _bundleConfiguration = new BundleConfiguration();

        [Theory]
        [InlineData("201", null, false)]
        [InlineData("201", "information", false)]
        [InlineData("200", "warning", false)]
        [InlineData("204", "information,warning", false)]
        [InlineData("201", "information,error", true)]
        [InlineData("200", "fatal", true)]
        [InlineData("400", "warning", true)]
        [InlineData("412", "error", true)]
        [InlineData("not-a-status", "warning", true)]
        [InlineData("201", "", true)]
        public void IsFailedTransactionEntry_ReturnsTrueOnlyForUnsuccessfulStatusesOrErrorOutcomes(string status, string severities, bool expected)
        {
            var entry = new EntryComponent { Response = new ResponseComponent { Status = status } };
            if (severities != null)
            {
                var outcome = new OperationOutcome();
                foreach (string severity in severities.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    outcome.Issue.Add(new OperationOutcome.IssueComponent { Severity = Enum.Parse<OperationOutcome.IssueSeverity>(severity, ignoreCase: true), Code = OperationOutcome.IssueType.Informational });
                }

                entry.Response.Outcome = outcome;
            }

            HttpStatusCode statusCode = Enum.TryParse(status, out HttpStatusCode parsed) ? parsed : HttpStatusCode.BadRequest;

            Assert.Equal(expected, BundleHandlerRuntime.IsFailedTransactionEntry(entry, statusCode));
        }

        [Theory]
        [InlineData(BundleType.Transaction, BundleProcessingLogic.Parallel)]
        [InlineData(BundleType.Batch, BundleProcessingLogic.Sequential)]
        public void GetDefaultBundleProcessingLogic_BatchAndTransaction_ReturnsExpectedProcessingLogic(
            BundleType bundleType,
            BundleProcessingLogic expectedDefaultProcessingLogic)
        {
            // Arrange an empty HttpContext
            var httpContext = GetHttpContext();

            // Act
            var result = BundleHandlerRuntime.GetBundleProcessingLogic(_bundleConfiguration, httpContext, bundleType);

            // Assert
            Assert.Equal(expectedDefaultProcessingLogic, result);
        }

        [Fact]
        public void GetBundleProcessingLogic_NullBundleType_ReturnsSequential()
        {
            // Arrange
            var httpContext = GetHttpContext();

            // Act
            var result = BundleHandlerRuntime.GetBundleProcessingLogic(_bundleConfiguration, httpContext, null);

            // Assert
            Assert.Equal(BundleProcessingLogic.Sequential, result);
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("parallel")]
        [InlineData("sequential")]
        [InlineData("   PaRaLlEl   ")]
        [InlineData("   SeQuentiAl   ")]
        public void IsBundleProcessingLogicSetValid_DelegatesToHttpContext(string input)
        {
            // Arrange
            var httpContext = GetHttpContext();
            httpContext.Request.Headers.Append(BundleOrchestratorNamingConventions.HttpHeaderBundleProcessingLogic, new StringValues(input));

            // Act
            var result = BundleHandlerRuntime.IsBundleProcessingLogicValid(httpContext);

            // Assert
            Assert.True(result);
        }

        [Theory]
        [InlineData("para llel")]
        [InlineData("sequential.")]
        [InlineData("   x   ")]
        [InlineData("test")]
        public void IsBundleProcessingLogicSetValid_DelegatesToHttpContext_HandleInvalid(string input)
        {
            // Arrange
            var httpContext = GetHttpContext();
            httpContext.Request.Headers.Append(BundleOrchestratorNamingConventions.HttpHeaderBundleProcessingLogic, new StringValues(input));

            // Act
            var result = BundleHandlerRuntime.IsBundleProcessingLogicValid(httpContext);

            // Assert
            Assert.False(result);
        }

        [Fact]
        public void GetBundleProcessingLogic_NullHttpContext_Throws()
        {
            // Act & Assert
            Assert.Throws<ArgumentNullException>(() => BundleHandlerRuntime.GetBundleProcessingLogic(_bundleConfiguration, null, BundleType.Batch));
        }

        [Fact]
        public void IsTransactionCancelledByClient_WhenTrue()
        {
            const int timeWhenCustomerCancelledTheOperation = 4;
            const int maxTransactionExecutionTimeInSeconds = 5;

            var result = BundleHandlerRuntime.HasCancellationHappenedBeforeMaxExecutionTime(
                TimeSpan.FromSeconds(timeWhenCustomerCancelledTheOperation),
                new BundleConfiguration { MaxExecutionTimeInSeconds = maxTransactionExecutionTimeInSeconds },
                new CancellationToken(canceled: true));

            Assert.True(result);
        }

        [Theory]
        [InlineData(false, 10, 5)]
        [InlineData(true, 5, 5)]
        public void IsTransactionCancelledByClient_WhenFalse(bool isCancelled, int transactionElapsedTime, int maxTransactionExecutionTime)
        {
            var result = BundleHandlerRuntime.HasCancellationHappenedBeforeMaxExecutionTime(
                TimeSpan.FromSeconds(transactionElapsedTime),
                new BundleConfiguration { MaxExecutionTimeInSeconds = maxTransactionExecutionTime },
                new CancellationToken(canceled: isCancelled));

            Assert.False(result);
        }

        [Theory]
        [InlineData(HttpStatusCode.RequestTimeout, false, 1, 5, false, true)] // Timed out without client cancellation.
        [InlineData(HttpStatusCode.RequestTimeout, true, 180, 100, false, true)] // Cancelled after the max execution time.
        [InlineData(HttpStatusCode.RequestTimeout, true, 4, 5, false, false)] // Client cancelled before the max execution time.
        [InlineData(HttpStatusCode.RequestTimeout, true, 4, 5, true, true)] // Aborted by service shutdown before the max execution time.
        [InlineData(HttpStatusCode.BadRequest, false, 180, 100, true, false)] // Not a timeout.
        public void GivenAnEntryStatus_WhenCheckingForServiceTimeout_ThenOnlyTimeoutsNotCausedByTheClientAreServiceTimeouts(HttpStatusCode httpStatusCode, bool isCancelled, int bundleElapsedTime, int maxExecutionTime, bool isApplicationStopping, bool expected)
        {
            var result = BundleHandlerRuntime.IsServiceTimeout(
                httpStatusCode,
                TimeSpan.FromSeconds(bundleElapsedTime),
                new BundleConfiguration { MaxExecutionTimeInSeconds = maxExecutionTime },
                new CancellationToken(canceled: isCancelled),
                new CancellationToken(canceled: isApplicationStopping));

            Assert.Equal(expected, result);
        }

        [Fact]
        public async Task GetPrioritizedClientException_WhenMultipleExceptionsHappened_ThenPrioritizeExceptionsWithClientErrors()
        {
            // This test ensures that FhirTransactionFailedExceptions with client errors are prioritized over other possible exceptions.

            List<Task> tasks = new List<Task>();

            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test1"); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test2"); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test3"); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionFailedException("test4", HttpStatusCode.FailedDependency); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionFailedException("test5", HttpStatusCode.FailedDependency); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionFailedException("test6", HttpStatusCode.PreconditionFailed); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test7"); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionFailedException("test8", HttpStatusCode.FailedDependency); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionFailedException("test9", HttpStatusCode.FailedDependency); }));

            Task mainTask = Task.WhenAll(tasks);

            try
            {
                await mainTask;
            }
            catch (Exception)
            {
                FhirTransactionFailedException ftfe = BundleHandlerRuntime.GetPrioritizedClientException(mainTask.Exception);

                Assert.NotNull(ftfe);
                Assert.Equal(HttpStatusCode.PreconditionFailed, ftfe.ResponseStatusCode);
            }
        }

        [Fact]
        public async Task GetPrioritizedClientException_WhenMultipleExceptionsHappened_ThenPrioritizeNonCancelledExceptions()
        {
            // This test ensures that FhirTransactionFailedException have priority over FhirTransactionCancelledException.

            List<Task> tasks = new List<Task>();

            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test1"); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test2"); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test3"); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionFailedException("test4", HttpStatusCode.FailedDependency); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test6"); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test7"); }));

            Task mainTask = Task.WhenAll(tasks);

            try
            {
                await mainTask;
            }
            catch (Exception)
            {
                FhirTransactionFailedException ftfe = BundleHandlerRuntime.GetPrioritizedClientException(mainTask.Exception);

                Assert.NotNull(ftfe);
                Assert.Equal(HttpStatusCode.FailedDependency, ftfe.ResponseStatusCode);
            }
        }

        [Fact]
        public async Task GetPrioritizedClientException_WhenNoBaseFhirTransactionExceptionsHappened_ThenHandleException()
        {
            // This test ensures that when there are no FhirTransactionFailedException, "GetPrioritizedClientException" returns null.

            List<Task> tasks = new List<Task>();

            tasks.Add(Task.Run(() => { throw new InvalidOperationException("test1"); }));

            Task mainTask = Task.WhenAll(tasks);

            try
            {
                await mainTask;
            }
            catch (Exception e)
            {
                FhirTransactionFailedException ftfe = BundleHandlerRuntime.GetPrioritizedClientException(mainTask.Exception);

                Assert.Null(ftfe);
                Assert.True(e is InvalidOperationException);
            }
        }

        [Fact]
        public async Task GetPrioritizedClientException_WhenMultipleCancelledExceptionsHappened_ThenThereIsNoPrioritizeException()
        {
            // This test ensures that when there are no FhirTransactionFailedException, even if there is a FhirTransactionCancelledException, "GetPrioritizedClientException" returns null.

            List<Task> tasks = new List<Task>();

            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test1"); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test2"); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test3"); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test4"); }));
            tasks.Add(Task.Run(() => { throw new FhirTransactionCancelledException("test5"); }));

            Task mainTask = Task.WhenAll(tasks);

            try
            {
                await mainTask;
            }
            catch (Exception e)
            {
                FhirTransactionFailedException ftfe = BundleHandlerRuntime.GetPrioritizedClientException(mainTask.Exception);

                Assert.Null(ftfe);

                Assert.True(e is FhirTransactionCancelledException);
            }
        }

        [Fact]
        public void IsConditionalOperation_WhenIfNoneExistIsSet_ReturnsTrue()
        {
            var request = new RequestComponent
            {
                Method = HTTPVerb.POST,
                Url = "Patient",
                IfNoneExist = "identifier=12345",
            };

            Assert.True(request.IsConditionalOperation());
        }

        [Theory]
        [InlineData("Patient?identifier=12345")]
        [InlineData("Patient?_id=abc&name=John")]
        public void IsConditionalOperation_WhenUrlHasSearchQueryParameters_ReturnsTrue(string url)
        {
            var request = new RequestComponent
            {
                Method = HTTPVerb.PUT,
                Url = url,
            };

            Assert.True(request.IsConditionalOperation());
        }

        [Theory]
        [InlineData("Patient")]
        [InlineData("Patient/123")]
        [InlineData(null)]
        [InlineData("")]
        public void IsConditionalOperation_WhenUrlHasNoQueryStringAndNoIfNoneExist_ReturnsFalse(string url)
        {
            var request = new RequestComponent
            {
                Method = HTTPVerb.PUT,
                Url = url,
            };

            Assert.False(request.IsConditionalOperation());
        }

        [Fact]
        public void IsConditionalOperation_WhenUrlOnlyContainsNonConditionalQueryParameters_ReturnsFalse()
        {
            var request = new RequestComponent
            {
                Method = HTTPVerb.GET,
                Url = "Patient/123?_meta-history",
            };

            Assert.False(request.IsConditionalOperation());
        }

        [Fact]
        public void IsConditionalOperation_WhenNullRequest_Throws()
        {
            RequestComponent request = null;

            Assert.Throws<ArgumentNullException>(() => request.IsConditionalOperation());
        }

        private static HttpContext GetHttpContext()
        {
            var httpContext = new DefaultHttpContext()
            {
                Request =
                {
                    Scheme = "https",
                    Host = new HostString("localhost"),
                    PathBase = new PathString("/"),
                },
            };

            return httpContext;
        }
    }
}
