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

        /// <summary>
        /// Gets or sets which inbound references {secondaryPatientId} and {inboundId} come from: comma-separated "Type" or "Type.param"
        /// (for example "Coverage.subscriber"); null for any.
        /// </summary>
        public string InboundType { get; set; }

        /// <summary>Gets or sets whether {secondaryPatientId} must come from an external (true) or local (false) reference; null for either.</summary>
        public bool? External { get; set; }

        /// <summary>
        /// Gets or sets the resource type for <see cref="CallKind.MultiPatientCreate"/> and <see cref="CallKind.MembershipUpdate"/>:
        /// Coverage, Group, Appointment, CareTeam or Communication.
        /// </summary>
        public string ResourceType { get; set; }

        /// <summary>Gets or sets the fewest patients a multi-patient resource or household references.</summary>
        public int MinPatients { get; set; } = 2;

        /// <summary>Gets or sets the most patients a multi-patient resource or household references.</summary>
        public int MaxPatients { get; set; } = 5;

        /// <summary>Gets or sets the number of harness-owned resource ids <see cref="CallKind.MembershipUpdate"/> cycles through.</summary>
        public int PoolSize { get; set; } = 5000;
    }
}
