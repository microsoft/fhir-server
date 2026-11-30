// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.IO.Hashing;
using System.Text;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Client-side copy of the patient placement contract (ADR 2611), used only to pick same-shard and cross-shard patients.
    /// bucket = XxHash64(UTF8(patientId), seed 0) % 16384; shard = bucket * N / 16384.
    /// </summary>
    internal static class ShardPlacement
    {
        public const int BucketCount = 16384;

        public static int GetBucket(string patientId)
        {
            ArgumentException.ThrowIfNullOrEmpty(patientId);
            ulong hash = XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(patientId), 0);
            return (int)(hash % BucketCount);
        }

        public static int GetShard(string patientId, int shardCount)
        {
            return GetShardForBucket(GetBucket(patientId), shardCount);
        }

        public static int GetShardForBucket(int bucket, int shardCount)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(bucket);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(bucket, BucketCount);
            ArgumentOutOfRangeException.ThrowIfLessThan(shardCount, 1);
            return (int)((long)bucket * shardCount / BucketCount);
        }
    }
}
