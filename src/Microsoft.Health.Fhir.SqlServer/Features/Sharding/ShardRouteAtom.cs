// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// A fact that names the shards a search must query: a patient, whose compartment lives on its shard and the shards its
    /// pointers name, or a resource, which lives on its home shard.
    /// </summary>
    internal readonly record struct ShardRouteAtom(string PatientId, ShardResourceKey Resource)
    {
        public bool IsPatient => PatientId != null;

        public static ShardRouteAtom ForPatient(string patientId) => new(patientId, default);

        public static ShardRouteAtom ForResource(string resourceType, string resourceId) => new(null, new ShardResourceKey(resourceType, resourceId));
    }
}
