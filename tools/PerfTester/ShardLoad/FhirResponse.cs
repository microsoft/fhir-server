// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// A FHIR response: status, the body parsed as JSON when possible, and the headers the tools use.
    /// </summary>
    internal sealed class FhirResponse : IDisposable
    {
        public int Status { get; init; }

        public bool IsSuccess => Status >= 200 && Status < 300;

        /// <summary>Gets the parsed body, or null when the body is empty or not JSON.</summary>
        public JsonDocument Json { get; init; }

        public string Text { get; init; }

        public string Location { get; init; }

        public string ETag { get; init; }

        public void Dispose()
        {
            Json?.Dispose();
        }
    }
}
