// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Enrichment
{
    /// <summary>
    /// Rates for the cross-patient enrichment. Per-patient rates are expected counts per seed patient; other rates are the
    /// fraction of matching seed resources that are changed. Every value can be overridden from a JSON profile file.
    /// </summary>
    internal sealed class EnrichmentProfile
    {
        public static readonly JsonSerializerOptions SerializerOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public string Name { get; set; } = "stress";

        public int Seed { get; set; } = 2611;

        public HouseholdProfile Households { get; set; } = new();

        /// <summary>Gets or sets the fraction of patients paired with another patient through <c>Patient.link</c>.</summary>
        public double PatientLinkRate { get; set; } = 0.10;

        public double RelatedPersonsPerPatient { get; set; } = 0.20;

        public List<GroupTier> Groups { get; set; } =
        [
            new() { Name = "small", Count = 300, MinSize = 2, MaxSize = 50 },
            new() { Name = "medium", Count = 10, MinSize = 1000, MaxSize = 1000 },
            new() { Name = "large", Count = 2, MinSize = 10000, MaxSize = 10000, SpanCopies = true },
        ];

        public double AppointmentsPerPatient { get; set; } = 2.0;

        public int AppointmentMinPatients { get; set; } = 2;

        public int AppointmentMaxPatients { get; set; } = 5;

        /// <summary>Gets or sets the fraction of appointment patient actors that also get an AppointmentResponse.</summary>
        public double AppointmentResponseRate { get; set; } = 1.0;

        public double CareTeamsPerPatient { get; set; } = 0.5;

        public int CareTeamMaxPatientMembers { get; set; } = 3;

        public double CommunicationsPerPatient { get; set; } = 2.0;

        public double CommunicationRequestsPerPatient { get; set; } = 0.5;

        public double ConsentsPerPatient { get; set; } = 0.3;

        public double QuestionnaireResponsesPerPatient { get; set; } = 1.0;

        /// <summary>Gets or sets the fraction of Observations whose <c>performer</c> becomes another Patient.</summary>
        public double ObservationPerformerRate { get; set; } = 0.15;

        /// <summary>Gets or sets the fraction of DocumentReferences that get another Patient as an author.</summary>
        public double DocumentReferenceAuthorRate { get; set; } = 0.30;

        /// <summary>
        /// Gets or sets the fraction of multi-patient resources where the secondary patient is written before the primary in
        /// the JSON, so the parameter priority (not document order) must decide placement.
        /// </summary>
        public double SecondaryFirstRate { get; set; } = 0.5;

        /// <summary>
        /// Gets or sets the largest cohort Group as a fraction of the available patients, so small seeds do not put every
        /// patient in every large group.
        /// </summary>
        public double MaxGroupFraction { get; set; } = 0.25;

        /// <summary>Gets or sets the "messy" (ungrouped customer data) cases; null disables them.</summary>
        public MessyProfile Messy { get; set; }

        /// <summary>Returns a built-in profile (<c>stress</c> or <c>messy</c>) or loads a JSON file.</summary>
        public static EnrichmentProfile Load(string nameOrPath)
        {
            switch (nameOrPath ?? "stress")
            {
                case "stress":
                    return new EnrichmentProfile();
                case "messy":
                    return new EnrichmentProfile { Name = "messy", Messy = new MessyProfile() };
                default:
                    if (!File.Exists(nameOrPath))
                    {
                        throw new ArgumentException($"Profile '{nameOrPath}' is not 'stress', 'messy' or an existing JSON file.");
                    }

                    return JsonSerializer.Deserialize<EnrichmentProfile>(File.ReadAllText(nameOrPath), SerializerOptions)
                        ?? throw new ArgumentException($"Profile '{nameOrPath}' is empty.");
            }
        }
    }

    /// <summary>Family coverage: a subscriber and dependents, each with a Coverage.</summary>
    internal sealed class HouseholdProfile
    {
        /// <summary>Gets or sets the fraction of patients that belong to a household.</summary>
        public double PatientRate { get; set; } = 0.7;

        public int MinSize { get; set; } = 2;

        public int MaxSize { get; set; } = 6;

        /// <summary>Gets or sets the fraction of households whose members share the subscriber's shard (control group).</summary>
        public double SameShardRate { get; set; } = 0.10;

        /// <summary>Gets or sets the fraction of a dependent's Claims and EOBs that name the subscriber as payee.</summary>
        public double DependentClaimPayeeRate { get; set; } = 1.0;
    }

    /// <summary>A tier of cohort Groups.</summary>
    internal sealed class GroupTier
    {
        public string Name { get; set; }

        public int Count { get; set; }

        public int MinSize { get; set; }

        public int MaxSize { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether members are drawn from every planned copy (<c>--copies</c>) so the group
        /// can exceed the seed's patient count. Such groups are written once, to a copy-0-only file.
        /// </summary>
        public bool SpanCopies { get; set; }
    }

    /// <summary>Ungrouped, realistic customer data: references that do not name a patient directly.</summary>
    internal sealed class MessyProfile
    {
        public string ForeignBaseUrl { get; set; } = "https://other.example.org/fhir/";

        public double ObservationEncounterOnlyRate { get; set; } = 0.02;

        public double ObservationViaSpecimenRate { get; set; } = 0.01;

        public double DiagnosticReportEncounterOnlyRate { get; set; } = 0.03;

        public double DocumentReferenceEncounterOnlyRate { get; set; } = 0.03;

        public double ClaimEncounterOnlyRate { get; set; } = 0.02;

        public double SpecimensWithoutSubjectPerPatient { get; set; } = 0.2;

        public double MediaEncounterOnlyPerPatient { get; set; } = 0.3;

        public double ProvenancePerObservationRate { get; set; } = 0.005;

        /// <summary>Gets or sets the fraction of Observations whose subject is an absolute URL under the target server's base.</summary>
        public double ServerBaseUrlRate { get; set; } = 0.02;

        /// <summary>Gets or sets the fraction of Observations whose subject is a foreign URL with a local patient's id.</summary>
        public double ExternalCollidingRate { get; set; } = 0.01;

        /// <summary>Gets or sets the fraction of Observations whose subject is a foreign URL with an id unknown locally.</summary>
        public double ExternalNewIdRate { get; set; } = 0.01;

        /// <summary>Gets or sets the fraction of Observations that get a foreign-URL performer naming another local patient's id.</summary>
        public double ExternalPerformerRate { get; set; } = 0.01;

        public double ContainedPatientRate { get; set; } = 0.005;

        public double MissingPatientRate { get; set; } = 0.005;

        /// <summary>Gets or sets the number of post-load updates that move an Observation to another patient.</summary>
        public int SubjectChangeUpdates { get; set; } = 200;

        /// <summary>Gets or sets the number of post-load Patient deletes (their resources stay).</summary>
        public int PatientDeletes { get; set; } = 20;

        /// <summary>Gets or sets the number of post-load transaction bundles with urn:uuid and conditional references.</summary>
        public int TransactionBundles { get; set; } = 50;
    }
}
