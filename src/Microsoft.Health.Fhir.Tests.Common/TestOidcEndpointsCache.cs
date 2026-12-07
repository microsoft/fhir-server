// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using EnsureThat;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Security;

namespace Microsoft.Health.Fhir.Tests.Common
{
    /// <summary>
    /// Creates an <see cref="OidcEndpointsCache"/> whose discovery requests go to a stub handler.
    /// </summary>
    public static class TestOidcEndpointsCache
    {
        /// <summary>
        /// Creates the cache. By default every discovery request gets 404, so each authority uses the Entra ID URL pattern
        /// (<c>{authority}/oauth2/v2.0/authorize</c>, <c>/oauth2/v2.0/token</c>, <c>/v2.0</c>, <c>/discovery/v2.0/keys</c>).
        /// </summary>
        /// <param name="securityConfiguration">The security configuration, with the authentication authority.</param>
        /// <param name="smartIdentityProviderConfiguration">The SMART configuration, with the optional SMART authority.</param>
        /// <param name="handler">Answers the discovery requests; defaults to 404 Not Found.</param>
        /// <returns>The cache.</returns>
        public static OidcEndpointsCache Create(
            SecurityConfiguration securityConfiguration,
            SmartIdentityProviderConfiguration smartIdentityProviderConfiguration = null,
            StubHttpMessageHandler handler = null)
        {
            EnsureArg.IsNotNull(securityConfiguration, nameof(securityConfiguration));

            return new OidcEndpointsCache(
                (handler ?? StubHttpMessageHandler.NotFound).ToFactory(),
                Options.Create(securityConfiguration),
                Options.Create(smartIdentityProviderConfiguration ?? new SmartIdentityProviderConfiguration()),
                NullLogger<OidcEndpointsCache>.Instance);
        }
    }
}
