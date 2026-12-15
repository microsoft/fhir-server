// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Microsoft.Health.Fhir.Web;

namespace Microsoft.Health.Fhir.Tests.E2E.Rest
{
    /// <summary>
    /// An attribute to be placed on a custom <see cref="Startup"/> type for in-proc E2E tests, when
    /// the in-proc server must only accept an X-Forwarded-Host value that matches a configured allowed host.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class RequiresAllowedForwardedHostsAttribute : Attribute
    {
        /// <summary>
        /// The only forwarded host accepted by the in-proc server.
        /// </summary>
        public const string AllowedHost = "allowed.example";
    }
}
