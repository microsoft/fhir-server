// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;
using System.Text.Json.Serialization;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    internal sealed class MixEntry
    {
        /// <summary>Gets or sets the call type name used in reports.</summary>
        public string Name { get; set; }

        /// <summary>Gets or sets the report group: SinglePatient, CrossPatient, Broad, Write or Bundle.</summary>
        public string Category { get; set; }

        public CallKind Kind { get; set; } = CallKind.Get;

        public double Weight { get; set; }

        /// <summary>
        /// Gets or sets the relative URL for <see cref="CallKind.Get"/>. Placeholders: {patientId}, {identifier}, {code},
        /// {codeSystem}, {codeValue}, {observationId}, {date}, {dateFrom}, {dateTo}.
        /// </summary>
        public string Query { get; set; }

        /// <summary>Gets or sets the width of the {dateFrom}..{dateTo} window, centered on a sampled date.</summary>
        public double DateWindowHours { get; set; } = 24;
    }
}
