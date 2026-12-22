// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Diagnostics;
using EnsureThat;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Persistence.Orchestration;

namespace Microsoft.Health.Fhir.Api.Features.Filters.Metrics
{
    public abstract class BaseEndpointMetricEmitterAttribute : ActionFilterAttribute
    {
        private readonly RequestContextAccessor<IFhirRequestContext> _fhirRequestContextAccessor;
        private Stopwatch _stopwatch;

        protected BaseEndpointMetricEmitterAttribute(RequestContextAccessor<IFhirRequestContext> fhirRequestContextAccessor)
        {
            EnsureArg.IsNotNull(fhirRequestContextAccessor, nameof(fhirRequestContextAccessor));

            _fhirRequestContextAccessor = fhirRequestContextAccessor;
        }

        public override void OnActionExecuting(ActionExecutingContext context)
        {
            _stopwatch = Stopwatch.StartNew();

            base.OnActionExecuting(context);
        }

        public override void OnActionExecuted(ActionExecutedContext context)
        {
            base.OnActionExecuted(context);

            // Entries of a batch or transaction bundle are already covered by the bundle latency metric.
            if (IsBundleInnerRequest(_fhirRequestContextAccessor.RequestContext))
            {
                return;
            }

            EmitMetricOnActionExecuted(context, new ActionExecutedStatistics() { ElapsedMilliseconds = _stopwatch.ElapsedMilliseconds });
        }

        /// <summary>
        /// Determines whether the request runs as an entry of a bundle. Only the server-set request context state is used; HTTP headers are client controlled and must not be trusted.
        /// </summary>
        /// <param name="requestContext">The current request context.</param>
        /// <returns>True if the request is a bundle entry.</returns>
        internal static bool IsBundleInnerRequest(IFhirRequestContext requestContext)
        {
            return requestContext?.Properties.ContainsKey(BundleOrchestratorNamingConventions.HttpBundleInnerRequestExecutionContext) == true;
        }

        public abstract void EmitMetricOnActionExecuted(ActionExecutedContext context, ActionExecutedStatistics statistics);
    }
}
