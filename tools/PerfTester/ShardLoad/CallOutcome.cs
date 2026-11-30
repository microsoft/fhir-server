// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// The outcome of one logical call, including any client retries. <see cref="ServerRetries"/> and
    /// <see cref="ReportedShards"/> are null when the server did not send the corresponding header.
    /// </summary>
    internal readonly record struct CallOutcome(
        string CallType,
        string Category,
        bool IsTransaction,
        double LatencyMs,
        int? StatusCode,
        string ErrorKind,
        int RetryAttempts,
        long? ServerRetries,
        int? IntendedShards = null,
        int? ReportedShards = null)
    {
        public bool Succeeded => StatusCode is >= 200 and < 300;

        /// <summary>Gets the key errors are grouped by: the HTTP status, or "timeout" / "network".</summary>
        public string ErrorKey => StatusCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ErrorKind ?? "unknown";
    }
}
