// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.IO.Hashing;
using System.Text;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// The canonical placement hash shared by the server and offline data loaders.
    /// </summary>
    /// <remarks>
    /// <c>bucket = XxHash64(UTF8(key), seed 0) % bucketCount</c>. The key is the Patient id for Patient and
    /// patient-placed resources, and <c>"{ResourceType}/{id}"</c> for every other resource. Ids are case-sensitive
    /// and hashed exactly as stored. Changing this function relocates every resource, so it must never change.
    /// </remarks>
    public static class ShardPlacementHash
    {
        /// <summary>
        /// The default number of buckets.
        /// </summary>
        public const int DefaultBucketCount = 16384;

        /// <summary>
        /// The largest bucket count; buckets are stored as <c>smallint</c>.
        /// </summary>
        public const int MaxBucketCount = short.MaxValue + 1;

        private const int StackallocThreshold = 512;

        /// <summary>
        /// Computes the 64-bit placement hash of a key.
        /// </summary>
        /// <param name="key">The placement key.</param>
        /// <returns>The hash.</returns>
        public static ulong Hash(string key)
        {
            ArgumentNullException.ThrowIfNull(key);

            int maxByteCount = Encoding.UTF8.GetMaxByteCount(key.Length);
            if (maxByteCount <= StackallocThreshold)
            {
                Span<byte> buffer = stackalloc byte[maxByteCount];
                int written = Encoding.UTF8.GetBytes(key, buffer);
                return XxHash64.HashToUInt64(buffer[..written], 0);
            }

            return XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(key), 0);
        }

        /// <summary>
        /// Computes the bucket of a key.
        /// </summary>
        /// <param name="key">The placement key.</param>
        /// <param name="bucketCount">The number of buckets.</param>
        /// <returns>The bucket, in <c>[0, bucketCount)</c>.</returns>
        public static short GetBucket(string key, int bucketCount = DefaultBucketCount)
        {
            ValidateBucketCount(bucketCount);
            return (short)(Hash(key) % (ulong)bucketCount);
        }

        /// <summary>
        /// Computes the bucket of a Patient id (Patient and patient-placed resources).
        /// </summary>
        /// <param name="patientId">The Patient id.</param>
        /// <param name="bucketCount">The number of buckets.</param>
        /// <returns>The bucket.</returns>
        public static short GetPatientBucket(string patientId, int bucketCount = DefaultBucketCount) => GetBucket(patientId, bucketCount);

        /// <summary>
        /// Computes the bucket of a hashed resource, keyed by <c>"{ResourceType}/{id}"</c>.
        /// </summary>
        /// <param name="resourceType">The resource type.</param>
        /// <param name="resourceId">The resource id.</param>
        /// <param name="bucketCount">The number of buckets.</param>
        /// <returns>The bucket.</returns>
        public static short GetResourceBucket(string resourceType, string resourceId, int bucketCount = DefaultBucketCount)
        {
            ArgumentNullException.ThrowIfNull(resourceType);
            ArgumentNullException.ThrowIfNull(resourceId);
            return GetBucket(string.Concat(resourceType, "/", resourceId), bucketCount);
        }

        internal static void ValidateBucketCount(int bucketCount)
        {
            if (bucketCount <= 0 || bucketCount > MaxBucketCount)
            {
                throw new ArgumentOutOfRangeException(nameof(bucketCount), bucketCount, $"The bucket count must be between 1 and {MaxBucketCount}.");
            }
        }
    }
}
