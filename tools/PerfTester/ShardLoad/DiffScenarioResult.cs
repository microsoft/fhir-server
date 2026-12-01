// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// The server-independent facts one write scenario observed on one server.
    /// </summary>
    internal sealed class DiffScenarioResult
    {
        public string Name { get; set; }

        public string Description { get; set; }

        public List<string> Facts { get; set; } = new();

        public string Error { get; set; }
    }
}
