// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Net;
using System.Threading;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Configs;

namespace Microsoft.Health.Fhir.Api.Features.Resources.Bundle
{
    /// <summary>
    /// Classifies bundle entries that return HTTP 408 as caused by the service or by the client, for one bundle request.
    /// Register <see cref="RecordCancellation"/> on the bundle request cancellation token.
    /// </summary>
    internal sealed class BundleTimeoutClassifier
    {
        private const long NotCancelled = -1;

        private readonly Stopwatch _bundleStopwatch;
        private readonly BundleConfiguration _bundleConfiguration;
        private readonly CancellationToken _requestCancellationToken;
        private readonly CancellationToken _applicationStoppingToken;
        private long _cancelledAtTicks = NotCancelled;

        /// <summary>
        /// Initializes a new instance of the <see cref="BundleTimeoutClassifier"/> class.
        /// </summary>
        /// <param name="bundleStopwatch">Stopwatch started when the bundle request started processing.</param>
        /// <param name="bundleConfiguration">The bundle configuration.</param>
        /// <param name="requestCancellationToken">The cancellation token of the outer bundle request.</param>
        /// <param name="applicationStoppingToken">Token that is cancelled when the service starts shutting down.</param>
        public BundleTimeoutClassifier(Stopwatch bundleStopwatch, BundleConfiguration bundleConfiguration, CancellationToken requestCancellationToken, CancellationToken applicationStoppingToken)
        {
            _bundleStopwatch = EnsureArg.IsNotNull(bundleStopwatch, nameof(bundleStopwatch));
            _bundleConfiguration = EnsureArg.IsNotNull(bundleConfiguration, nameof(bundleConfiguration));
            _requestCancellationToken = requestCancellationToken;
            _applicationStoppingToken = applicationStoppingToken;
        }

        /// <summary>
        /// Records when the bundle request was cancelled, so entries that finish unwinding later are classified by the cancellation time.
        /// Only the first call is recorded.
        /// </summary>
        public void RecordCancellation()
        {
            Interlocked.CompareExchange(ref _cancelledAtTicks, _bundleStopwatch.Elapsed.Ticks, NotCancelled);
        }

        /// <summary>
        /// Determines whether an entry with the given final status code timed out because of the service.
        /// </summary>
        /// <param name="httpStatusCode">The final status code of the entry.</param>
        /// <returns><c>true</c> if the entry returned HTTP 408 and the client did not cancel it.</returns>
        public bool IsServiceTimeout(HttpStatusCode httpStatusCode)
        {
            long cancelledAtTicks = Interlocked.Read(ref _cancelledAtTicks);
            TimeSpan bundleElapsedTime = cancelledAtTicks == NotCancelled ? _bundleStopwatch.Elapsed : TimeSpan.FromTicks(cancelledAtTicks);

            return IsServiceTimeout(httpStatusCode, bundleElapsedTime, _bundleConfiguration, _requestCancellationToken, _applicationStoppingToken);
        }

        /// <summary>
        /// Determines whether a bundle entry timed out because of the service, rather than being cancelled by the client.
        /// An HTTP 408 entry is a service timeout when the service is shutting down, or when the client did not cancel the
        /// bundle before the max bundle execution time.
        /// </summary>
        /// <param name="httpStatusCode">The final status code of the entry.</param>
        /// <param name="bundleElapsedTime">The time elapsed since the bundle started processing.</param>
        /// <param name="bundleConfiguration">The bundle configuration.</param>
        /// <param name="cancellationToken">The bundle cancellation token.</param>
        /// <param name="applicationStoppingToken">Token that is cancelled when the service starts shutting down.</param>
        /// <returns><c>true</c> if the entry returned HTTP 408 and the client did not cancel it.</returns>
        internal static bool IsServiceTimeout(HttpStatusCode httpStatusCode, TimeSpan bundleElapsedTime, BundleConfiguration bundleConfiguration, CancellationToken cancellationToken, CancellationToken applicationStoppingToken)
        {
            EnsureArg.IsNotNull(bundleConfiguration, nameof(bundleConfiguration));

            if (httpStatusCode != HttpStatusCode.RequestTimeout)
            {
                return false;
            }

            // During shutdown (for example, a rollout or scale-in), in-flight requests are aborted by the service, not the client.
            return applicationStoppingToken.IsCancellationRequested
                || !BundleHandlerRuntime.HasCancellationHappenedBeforeMaxExecutionTime(bundleElapsedTime, bundleConfiguration, cancellationToken);
        }
    }
}
