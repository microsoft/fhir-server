// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Named weight overrides for the mix.
    /// </summary>
    internal sealed class WorkloadProfile
    {
        public string Description { get; set; }

        /// <summary>Gets or sets weights by mix entry name.</summary>
        public Dictionary<string, double> Weights { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Gets or sets the weight of entries not in <see cref="Weights"/>; null keeps their own weight.</summary>
        public double? DefaultWeight { get; set; }
    }
}
