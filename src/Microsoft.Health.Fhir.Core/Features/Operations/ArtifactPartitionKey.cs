// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Microsoft.Health.Fhir.Core.Features.Operations
{
    internal static class ArtifactPartitionKey
    {
        public static string Create(string partitionId)
        {
            if (partitionId == null)
            {
                return null;
            }

            // Encode code units explicitly so distinct identifiers cannot share replacement characters.
            var bytes = new byte[checked(partitionId.Length * 2)];
            for (int i = 0; i < partitionId.Length; i++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2, 2), partitionId[i]);
            }

            // 128 bits leaves room for the group ID within Azure's 63-character container limit.
            return Convert.ToHexString(SHA256.HashData(bytes)).Substring(0, 32).ToLowerInvariant();
        }
    }
}
