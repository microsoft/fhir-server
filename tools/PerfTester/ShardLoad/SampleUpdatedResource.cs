// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json.Serialization;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// A resource whose subject was changed after the load.
    /// </summary>
    internal sealed class SampleUpdatedResource
    {
        public string Type { get; set; }

        public string Id { get; set; }

        /// <summary>Gets or sets the new subject: a patient id, or a "Patient/{id}" reference.</summary>
        public string Subject { get; set; }

        /// <summary>Gets the new subject's patient id, without a "Patient/" prefix.</summary>
        [JsonIgnore]
        public string SubjectPatientId =>
            Subject != null && Subject.StartsWith("Patient/", StringComparison.Ordinal) ? Subject["Patient/".Length..] : Subject;
    }
}
