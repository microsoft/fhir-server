// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest
{
    /// <summary>
    /// Hosts the server with the SMART practitioner fallback for patient scopes enabled.
    /// </summary>
    [RequiresIsolatedDatabase]
    public class StartupWithSmartPractitionerFallback : StartupBaseForCustomProviders
    {
        public StartupWithSmartPractitionerFallback(IConfiguration configuration)
            : base(configuration)
        {
        }

        public override void ConfigureServices(IServiceCollection services)
        {
            Configuration["FhirServer:CoreFeatures:EnableSmartPatientScopePractitionerFallback"] = "true";

            base.ConfigureServices(services);
        }
    }
}
