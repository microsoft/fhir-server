// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;
using System.Text.Json.Serialization;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal enum CallKind
    {
        /// <summary>GET of an expanded URL template (searches, reads, $everything).</summary>
        Get,

        /// <summary>POST of a new Observation for a sampled patient.</summary>
        Create,

        /// <summary>PUT of a sampled Observation, keeping its subject and code.</summary>
        Update,

        /// <summary>POST of a transaction bundle; reported as name.SameShard or name.CrossShard.</summary>
        Transaction,
    }
}
