// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Net;
using System.Threading;
using Microsoft.Health.Fhir.Api.Features.Resources.Bundle;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Api.UnitTests.Features.Resources.Bundle
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Bundle)]
    public sealed class BundleTimeoutClassifierTests
    {
        [Fact]
        public async Task GivenAClientCancellationBeforeTheLimit_WhenTheEntryIsClassifiedAfterTheLimit_ThenItIsAClientCancellation()
        {
            using var cancellationTokenSource = new CancellationTokenSource();
            var classifier = new BundleTimeoutClassifier(
                Stopwatch.StartNew(),
                new BundleConfiguration { MaxExecutionTimeInSeconds = 1 },
                cancellationTokenSource.Token,
                CancellationToken.None);
            using CancellationTokenRegistration registration = cancellationTokenSource.Token.Register(classifier.RecordCancellation);

            await cancellationTokenSource.CancelAsync();

            // The entry finishes unwinding after the limit; the cancellation time, not the registration time, decides.
            await Task.Delay(TimeSpan.FromMilliseconds(1100));

            Assert.False(classifier.IsServiceTimeout(HttpStatusCode.RequestTimeout));
        }

        [Fact]
        public void GivenNoCancellation_WhenAnEntryTimesOut_ThenItIsAServiceTimeout()
        {
            var classifier = new BundleTimeoutClassifier(
                Stopwatch.StartNew(),
                new BundleConfiguration { MaxExecutionTimeInSeconds = 100 },
                CancellationToken.None,
                CancellationToken.None);

            Assert.True(classifier.IsServiceTimeout(HttpStatusCode.RequestTimeout));
            Assert.False(classifier.IsServiceTimeout(HttpStatusCode.BadRequest));
        }

        [Fact]
        public void GivenTheServiceIsStopping_WhenAnEarlyCancelledEntryTimesOut_ThenItIsAServiceTimeout()
        {
            var classifier = new BundleTimeoutClassifier(
                Stopwatch.StartNew(),
                new BundleConfiguration { MaxExecutionTimeInSeconds = 100 },
                new CancellationToken(canceled: true),
                new CancellationToken(canceled: true));

            Assert.True(classifier.IsServiceTimeout(HttpStatusCode.RequestTimeout));
        }

        [Theory]
        [InlineData(HttpStatusCode.RequestTimeout, false, 1, 5, false, true)] // Timed out without client cancellation.
        [InlineData(HttpStatusCode.RequestTimeout, true, 180, 100, false, true)] // Cancelled after the max execution time.
        [InlineData(HttpStatusCode.RequestTimeout, true, 4, 5, false, false)] // Client cancelled before the max execution time.
        [InlineData(HttpStatusCode.RequestTimeout, true, 4, 5, true, true)] // Aborted by service shutdown before the max execution time.
        [InlineData(HttpStatusCode.BadRequest, false, 180, 100, true, false)] // Not a timeout.
        public void GivenAnEntryStatus_WhenCheckingForServiceTimeout_ThenOnlyTimeoutsNotCausedByTheClientAreServiceTimeouts(HttpStatusCode httpStatusCode, bool isCancelled, int bundleElapsedTime, int maxExecutionTime, bool isApplicationStopping, bool expected)
        {
            var result = BundleTimeoutClassifier.IsServiceTimeout(
                httpStatusCode,
                TimeSpan.FromSeconds(bundleElapsedTime),
                new BundleConfiguration { MaxExecutionTimeInSeconds = maxExecutionTime },
                new CancellationToken(canceled: isCancelled),
                new CancellationToken(canceled: isApplicationStopping));

            Assert.Equal(expected, result);
        }
    }
}
