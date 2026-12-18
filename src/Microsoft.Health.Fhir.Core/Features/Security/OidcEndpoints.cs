// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;

namespace Microsoft.Health.Fhir.Core.Features.Security
{
    /// <summary>
    /// The endpoints an identity provider publishes in its OpenID Connect discovery document.
    /// </summary>
    /// <param name="AuthorizationEndpoint">The OAuth2 authorization endpoint.</param>
    /// <param name="TokenEndpoint">The OAuth2 token endpoint.</param>
    /// <param name="Issuer">The issuer of the tokens.</param>
    /// <param name="JwksUri">Where the token signing keys are published; passed to the SMART configuration as published.</param>
#pragma warning disable CA1056 // JwksUri is passed through as published and may be missing.
    public sealed record OidcEndpoints(Uri AuthorizationEndpoint, Uri TokenEndpoint, string Issuer, string JwksUri);
#pragma warning restore CA1056
}
