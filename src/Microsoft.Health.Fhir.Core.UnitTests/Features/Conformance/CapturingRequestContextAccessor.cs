// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.Core.Features.Context;
using Microsoft.Health.Fhir.Core.Features.Context;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Conformance
{
    /// <summary>
    /// A request context accessor that uses a plain field (not AsyncLocal) to capture
    /// the last value set, regardless of which async execution context wrote it.
    /// This allows tests to observe writes made from SystemConformanceProvider's background tasks.
    /// </summary>
    public sealed class CapturingRequestContextAccessor : RequestContextAccessor<IFhirRequestContext>
    {
        private volatile IFhirRequestContext _current;

        /// <summary>
        /// Gets the last context that was set, regardless of execution context.
        /// </summary>
        public IFhirRequestContext LastSetContext { get; private set; }

        /// <inheritdoc />
        public override IFhirRequestContext RequestContext
        {
            get => _current;
            set
            {
                _current = value;
                LastSetContext = value;
            }
        }
    }
}
