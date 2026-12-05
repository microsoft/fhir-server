// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage
{
    internal static class RawResourceBlobName
    {
        internal static string ForTransaction(long transactionId)
        {
            var hashCode = 0;
            foreach (char character in transactionId.ToString(CultureInfo.InvariantCulture))
            {
                hashCode = unchecked((hashCode * 251) + character);
            }

            var bucket = Math.Abs((long)hashCode) % 512;
            return $"hash-{bucket.ToString("D3", CultureInfo.InvariantCulture)}/transaction-{transactionId.ToString(CultureInfo.InvariantCulture)}.ndjson";
        }
    }
}
