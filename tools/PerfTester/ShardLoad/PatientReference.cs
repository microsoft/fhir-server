// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// A Patient reference found in a compartment parameter, with the reference string as written.
    /// </summary>
    internal sealed record PatientReference(string Param, string PatientId, bool External, string Reference = null);
}
