// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;
using System.Text.Json.Serialization;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class TargetConfig
    {
        public string Label { get; set; }

        /// <summary>Gets or sets "sharded" or "baseline"; used to pair results in the comparison report.</summary>
        public string Role { get; set; }

        public string Endpoint { get; set; }
    }
}
