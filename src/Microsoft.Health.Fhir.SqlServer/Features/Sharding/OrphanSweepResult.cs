// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// The rows one orphan cleanup cycle read and deleted on a shard.
    /// </summary>
    /// <param name="LocatorsScanned">The locators read.</param>
    /// <param name="LocatorsDeleted">The orphaned locators deleted.</param>
    /// <param name="PointersScanned">The compartment pointers read.</param>
    /// <param name="PointersDeleted">The orphaned compartment pointers deleted.</param>
    internal readonly record struct OrphanSweepResult(int LocatorsScanned, int LocatorsDeleted, int PointersScanned, int PointersDeleted);
}
