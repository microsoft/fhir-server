// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// A resource placed by a type-specific rule parameter rather than by compartment membership (Device by <c>patient</c>,
    /// Linkage by <c>source</c>). It has a locator, and every non-placing Patient its rule parameter references gets a pointer.
    /// </summary>
    internal sealed class SampleRulePlaced
    {
        public string Type { get; set; }

        public string Id { get; set; }

        /// <summary>Gets or sets the generator's case label, such as <c>localPatient</c> or <c>foreignPlusLocal</c>.</summary>
        public string Case { get; set; }

        public string RuleParam { get; set; }

        /// <summary>Gets or sets the search parameters that must find the resource for each of its patients.</summary>
        public List<string> SearchParams { get; set; } = new();

        public int? HomeBucket { get; set; }

        public int? HomeShard { get; set; }

        /// <summary>Gets or sets the placing patient, or null when the resource is placed by hashing its own id.</summary>
        public string PrimaryPatientId { get; set; }

        public bool Locator { get; set; }

        public bool CompartmentMember { get; set; }

        public List<SampleRulePlacedPatient> Patients { get; set; } = new();
    }
}
