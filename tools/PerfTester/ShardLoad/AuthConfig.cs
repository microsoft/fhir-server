// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;
using System.Text.Json.Serialization;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class AuthConfig
    {
        /// <summary>Gets or sets "none", "bearer" (token below or env FHIR_BEARER_TOKEN) or "azure" (DefaultAzureCredential).</summary>
        public string Mode { get; set; } = "none";

        public string Token { get; set; }

        /// <summary>Gets or sets the token scope for azure mode; defaults to "{endpoint}/.default".</summary>
        public string Scope { get; set; }
    }
}
