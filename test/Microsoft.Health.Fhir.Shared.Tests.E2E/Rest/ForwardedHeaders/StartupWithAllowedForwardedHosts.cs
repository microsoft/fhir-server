// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Extensions.Configuration;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest.ForwardedHeaders
{
    [RequiresAllowedForwardedHosts]
    public class StartupWithAllowedForwardedHosts : StartupBaseForCustomProviders
    {
        public StartupWithAllowedForwardedHosts(IConfiguration configuration)
            : base(configuration)
        {
        }
    }
}
