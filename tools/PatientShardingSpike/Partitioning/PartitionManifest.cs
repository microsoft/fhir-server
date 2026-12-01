// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Partitioning
{
    /// <summary>Summary of a partition run, written to <c>_manifests/partition-{tag}.json</c>.</summary>
    internal sealed class PartitionManifest
    {
        public static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

        public int ShardCount { get; init; }

        public int BucketCount { get; init; }

        public int FirstCopy { get; init; }

        public int LastCopy { get; init; }

        public bool ReplicateReferenceTypes { get; init; }

        public int InputFiles { get; init; }

        public long InputBytes { get; init; }

        public double ElapsedSeconds { get; init; }

        public long SkippedSharedInCopies { get; init; }

        public long TotalResources { get; init; }

        public long TotalBytes { get; init; }

        public IDictionary<string, long> Reasons { get; init; }

        public IDictionary<string, TargetManifest> Targets { get; init; }
    }

    /// <summary>Counts for one output folder (<c>shard-NN</c> or <c>shared</c>).</summary>
    internal sealed class TargetManifest
    {
        public long Resources { get; init; }

        public long Bytes { get; init; }

        public long LocatorRows { get; init; }

        public long PointerRows { get; init; }

        public IDictionary<string, TypeManifest> Types { get; init; }
    }

    /// <summary>Counts for one resource type in one output folder.</summary>
    internal sealed class TypeManifest
    {
        public long Resources { get; init; }

        public long Bytes { get; init; }
    }
}
