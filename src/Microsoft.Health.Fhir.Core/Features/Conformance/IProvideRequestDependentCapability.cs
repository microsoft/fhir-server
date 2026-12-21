// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.Core.Features.Conformance
{
    /// <summary>
    /// Marks a capability provider whose output depends on the incoming HTTP request, such as absolute URLs.
    /// These providers are excluded from the startup warmup. They run whenever a CapabilityStatement is completed:
    /// on the first request, or in a background job's uncached build.
    /// </summary>
    public interface IProvideRequestDependentCapability : IProvideCapability
    {
    }
}
