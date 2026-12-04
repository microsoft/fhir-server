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

        /// <summary>
        /// Gets or sets the shard that actually holds the resource, from the server's ResourceLocator, when known. Placement is fixed at
        /// first write, so a resource first written without a local subject stays on its id-hash shard even after a later PUT.
        /// </summary>
        public int? HomeShard { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the resource has no locator and so is placed by hash("Observation/{id}"), not by its patient.
        /// </summary>
        public bool PlacedById { get; set; }

        /// <summary>Returns the shard that holds this Observation, given the shard of the patient it was sampled under.</summary>
        public int GetHomeShard(int patientShard, int shardCount)
        {
            return PlacedById ? ShardPlacement.GetShard("Observation/" + Id, shardCount) : HomeShard ?? patientShard;
        }
    }
}
