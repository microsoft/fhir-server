// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using EnsureThat;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Logging.Metrics;

namespace Microsoft.Health.Fhir.Api.Features.Filters.Metrics
{
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class CrudEndpointMetricEmitterAttribute : BaseEndpointMetricEmitterAttribute
    {
        private readonly ICrudMetricHandler _metricHandler;

        public CrudEndpointMetricEmitterAttribute(ICrudMetricHandler metricHandler, RequestContextAccessor<IFhirRequestContext> fhirRequestContextAccessor)
            : base(fhirRequestContextAccessor)
        {
            EnsureArg.IsNotNull(metricHandler, nameof(metricHandler));

            _metricHandler = metricHandler;
        }

        // Not invoked for bundle entries; see BaseEndpointMetricEmitterAttribute.
        public override void EmitMetricOnActionExecuted(ActionExecutedContext context, ActionExecutedStatistics statistics)
        {
            _metricHandler.EmitLatency(new CrudMetricNotification { ElapsedMilliseconds = statistics.ElapsedMilliseconds });
        }
    }
}
