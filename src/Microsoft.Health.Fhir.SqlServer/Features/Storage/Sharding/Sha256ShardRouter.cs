// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using EnsureThat;
using Microsoft.Extensions.Options;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Deterministic shard router that hashes UTF-8 resource ID bytes using SHA-256 and maps modulo <see cref="ShardCount"/>.
    /// Guarantees cross-process and cross-restart stability (unlike <see cref="string.GetHashCode()"/>).
    /// </summary>
    public sealed class Sha256ShardRouter : IShardRouter
    {
        private const int StackAllocByteThreshold = 256;

        /// <summary>
        /// Initializes a new instance of the <see cref="Sha256ShardRouter"/> class.
        /// </summary>
        /// <param name="shardingConfiguration">The SQL Server sharding configuration.</param>
        public Sha256ShardRouter(IOptions<SqlServerShardingConfiguration> shardingConfiguration)
        {
            SqlServerShardingConfiguration config = EnsureArg.IsNotNull(shardingConfiguration?.Value, nameof(shardingConfiguration));
            config.Validate();

            IsEnabled = config.Enabled;
            ShardCount = config.EffectiveShardCount;
        }

        /// <inheritdoc />
        public bool IsEnabled { get; }

        /// <inheritdoc />
        public int ShardCount { get; }

        /// <inheritdoc />
        public int GetShardId(string resourceId)
        {
            EnsureArg.IsNotNullOrEmpty(resourceId, nameof(resourceId));

            if (!IsEnabled || ShardCount == 1)
            {
                return 0;
            }

            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            int maxByteCount = Encoding.UTF8.GetMaxByteCount(resourceId.Length);

            if (maxByteCount <= StackAllocByteThreshold)
            {
                Span<byte> utf8Bytes = stackalloc byte[maxByteCount];
                int written = Encoding.UTF8.GetBytes(resourceId.AsSpan(), utf8Bytes);
                SHA256.HashData(utf8Bytes.Slice(0, written), hash);
            }
            else
            {
                byte[] utf8Bytes = Encoding.UTF8.GetBytes(resourceId);
                SHA256.HashData(utf8Bytes, hash);
            }

            ulong hashValue = BinaryPrimitives.ReadUInt64LittleEndian(hash);
            return (int)(hashValue % (ulong)ShardCount);
        }
    }
}
