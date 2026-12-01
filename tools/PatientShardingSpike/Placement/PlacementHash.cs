// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.IO.Hashing;
using System.Text;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement
{
    /// <summary>
    /// Placement hash contract (ADR 2611, section 1):
    /// <c>bucket = XxHash64(UTF8(key), seed 0) % 16384</c> and <c>shard = bucket * N / 16384</c>.
    /// Keys are case-sensitive and hashed exactly as stored.
    /// </summary>
    /// <remarks>
    /// The canonical implementation lives in Microsoft.Health.Fhir.SqlServer. This copy must stay byte-for-byte
    /// identical; the unit tests pin it with golden vectors.
    /// </remarks>
    internal static class PlacementHash
    {
        public const int BucketCount = 16384;

        private const int StackBufferSize = 256;

        /// <summary>Bucket for a patient id (used by Patient and by patient-placed resources).</summary>
        public static short BucketForPatient(string patientId) => ComputeBucket(patientId);

        /// <summary>Bucket for a resource hashed by its own type and id.</summary>
        public static short BucketForResource(string resourceType, string resourceId) => ComputeBucket(string.Concat(resourceType, "/", resourceId));

        /// <summary>Computes the bucket of an arbitrary placement key.</summary>
        public static short ComputeBucket(string key)
        {
            ArgumentNullException.ThrowIfNull(key);

            int maxBytes = Encoding.UTF8.GetMaxByteCount(key.Length);
            byte[] rented = null;
            Span<byte> buffer = maxBytes <= StackBufferSize ? stackalloc byte[StackBufferSize] : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
            try
            {
                int length = Encoding.UTF8.GetBytes(key, buffer);
                ulong hash = XxHash64.HashToUInt64(buffer[..length], 0);
                return (short)(hash % BucketCount);
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        /// <summary>Default bucket-to-shard map for <paramref name="shardCount"/> shards.</summary>
        public static short ShardForBucket(int bucket, int shardCount)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(bucket);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(bucket, BucketCount);
            ArgumentOutOfRangeException.ThrowIfLessThan(shardCount, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(shardCount, BucketCount);

            return (short)(bucket * shardCount / BucketCount);
        }
    }
}
