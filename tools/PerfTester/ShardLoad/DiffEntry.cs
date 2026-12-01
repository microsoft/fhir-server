// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// A resource in a collected result: "Type/id" (plus "/_history/v" for history), version, content hash, and sort value.
    /// </summary>
    internal sealed record DiffEntry(string Key, string VersionId, string Hash, string SortValue);
}
