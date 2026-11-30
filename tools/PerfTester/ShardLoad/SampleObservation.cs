// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Identity;
using Azure.Storage.Blobs;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class SampleObservation
    {
        public string Id { get; set; }

        /// <summary>Gets or sets the first coding as a "system|code" search token, or null when uncoded.</summary>
        public string Code { get; set; }

        public DateTimeOffset? Date { get; set; }
    }
}
