// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement
{
    /// <summary>
    /// Placement rules shared with the shard coordinator (ADR 2611, section 1).
    /// </summary>
    internal static class PlacementRules
    {
        /// <summary>
        /// Types replicated to every shard. Their home bucket is <c>hash("{Type}/{id}")</c>.
        /// Replication wins over Patient compartment membership.
        /// </summary>
        public static readonly FrozenSet<string> ReplicatedTypes = new[]
        {
            "Practitioner",
            "PractitionerRole",
            "Organization",
            "Location",
            "HealthcareService",
            "Medication",
            "Substance",
            "StructureDefinition",
            "ValueSet",
            "CodeSystem",
            "ConceptMap",
            "SearchParameter",
            "OperationDefinition",
            "CompartmentDefinition",
            "CapabilityStatement",
            "NamingSystem",
            "ImplementationGuide",
        }.ToFrozenSet(StringComparer.Ordinal);

        /// <summary>
        /// Contract priority of compartment parameters when choosing the primary patient.
        /// Parameters not listed keep their CompartmentDefinition order after these.
        /// </summary>
        public static readonly IReadOnlyList<string> ParamPriority = ["subject", "patient", "beneficiary"];

        /// <summary>
        /// R4 Patient CompartmentDefinition parameters and their element paths, in definition order.
        /// Only Patient references reached through these paths count. Device is not listed: R4 gives it no Patient
        /// compartment parameters, so it is placed by <see cref="RulePlacement"/> instead.
        /// </summary>
        private static readonly (string Type, (string Param, string[] Paths)[] Params)[] Definition =
        [
            ("Account", [("subject", ["subject"])]),
            ("AdverseEvent", [("subject", ["subject"])]),
            ("AllergyIntolerance", [("patient", ["patient"]), ("recorder", ["recorder"]), ("asserter", ["asserter"])]),
            ("Appointment", [("actor", ["participant.actor"])]),
            ("AppointmentResponse", [("actor", ["actor"])]),
            ("AuditEvent", [("patient", ["agent.who", "entity.what"])]),
            ("Basic", [("patient", ["subject"]), ("author", ["author"])]),
            ("BodyStructure", [("patient", ["patient"])]),
            ("CarePlan", [("patient", ["subject"]), ("performer", ["activity.detail.performer"])]),
            ("CareTeam", [("patient", ["subject"]), ("participant", ["participant.member"])]),
            ("ChargeItem", [("subject", ["subject"])]),
            ("Claim", [("patient", ["patient"]), ("payee", ["payee.party"])]),
            ("ClaimResponse", [("patient", ["patient"])]),
            ("ClinicalImpression", [("subject", ["subject"])]),
            ("Communication", [("subject", ["subject"]), ("sender", ["sender"]), ("recipient", ["recipient"])]),
            ("CommunicationRequest", [("subject", ["subject"]), ("sender", ["sender"]), ("recipient", ["recipient"]), ("requester", ["requester"])]),
            ("Composition", [("subject", ["subject"]), ("author", ["author"]), ("attester", ["attester.party"])]),
            ("Condition", [("patient", ["subject"]), ("asserter", ["asserter"])]),
            ("Consent", [("patient", ["patient"])]),
            ("Coverage", [("policy-holder", ["policyHolder"]), ("subscriber", ["subscriber"]), ("beneficiary", ["beneficiary"]), ("payor", ["payor"])]),
            ("CoverageEligibilityRequest", [("patient", ["patient"])]),
            ("CoverageEligibilityResponse", [("patient", ["patient"])]),
            ("DetectedIssue", [("patient", ["patient"])]),
            ("DeviceRequest", [("subject", ["subject"]), ("performer", ["performer"])]),
            ("DeviceUseStatement", [("subject", ["subject"])]),
            ("DiagnosticReport", [("subject", ["subject"])]),
            ("DocumentManifest", [("subject", ["subject"]), ("author", ["author"]), ("recipient", ["recipient"])]),
            ("DocumentReference", [("subject", ["subject"]), ("author", ["author"])]),
            ("Encounter", [("patient", ["subject"])]),
            ("EnrollmentRequest", [("subject", ["candidate"])]),
            ("EpisodeOfCare", [("patient", ["patient"])]),
            ("ExplanationOfBenefit", [("patient", ["patient"]), ("payee", ["payee.party"])]),
            ("FamilyMemberHistory", [("patient", ["patient"])]),
            ("Flag", [("patient", ["subject"])]),
            ("Goal", [("patient", ["subject"])]),
            ("Group", [("member", ["member.entity"])]),
            ("ImagingStudy", [("patient", ["subject"])]),
            ("Immunization", [("patient", ["patient"])]),
            ("ImmunizationEvaluation", [("patient", ["patient"])]),
            ("ImmunizationRecommendation", [("patient", ["patient"])]),
            ("Invoice", [("subject", ["subject"]), ("patient", ["subject"]), ("recipient", ["recipient"])]),
            ("List", [("subject", ["subject"]), ("source", ["source"])]),
            ("MeasureReport", [("patient", ["subject"])]),
            ("Media", [("subject", ["subject"])]),
            ("MedicationAdministration", [("patient", ["subject"]), ("performer", ["performer.actor"]), ("subject", ["subject"])]),
            ("MedicationDispense", [("subject", ["subject"]), ("patient", ["subject"]), ("receiver", ["receiver"])]),
            ("MedicationRequest", [("subject", ["subject"])]),
            ("MedicationStatement", [("subject", ["subject"])]),
            ("MolecularSequence", [("patient", ["patient"])]),
            ("NutritionOrder", [("patient", ["patient"])]),
            ("Observation", [("subject", ["subject"]), ("performer", ["performer"])]),
            ("Patient", [("link", ["link.other"])]),
            ("Person", [("patient", ["link.target"])]),
            ("Procedure", [("patient", ["subject"]), ("performer", ["performer.actor"])]),
            ("Provenance", [("patient", ["target"])]),
            ("QuestionnaireResponse", [("subject", ["subject"]), ("author", ["author"])]),
            ("RelatedPerson", [("patient", ["patient"])]),
            ("RequestGroup", [("subject", ["subject"]), ("participant", ["action.participant"])]),
            ("ResearchSubject", [("individual", ["individual"])]),
            ("RiskAssessment", [("subject", ["subject"])]),
            ("Schedule", [("actor", ["actor"])]),
            ("ServiceRequest", [("subject", ["subject"]), ("performer", ["performer"])]),
            ("Specimen", [("subject", ["subject"])]),
            ("SupplyDelivery", [("patient", ["patient"])]),
            ("SupplyRequest", [("subject", ["deliverTo"])]),
            ("VisionPrescription", [("patient", ["patient"])]),
        ];

        /// <summary>
        /// Patient-placed types mapped to their element paths in primary-patient priority order.
        /// Each path is split into its element names.
        /// </summary>
        public static readonly FrozenDictionary<string, string[][]> PatientPaths = BuildPatientPaths();

        /// <summary>
        /// Patient-placed types mapped to their compartment parameters (in primary-patient priority order) and each
        /// parameter's split element paths. Used for reporting which parameter carries a reference.
        /// </summary>
        public static readonly FrozenDictionary<string, (string Param, string[][] Paths)[]> ParamPaths = Definition
            .ToFrozenDictionary(
                d => d.Type,
                d => d.Params
                    .Select((p, index) => (p, Rank: Rank(p.Param), Index: index))
                    .OrderBy(p => p.Rank)
                    .ThenBy(p => p.Index)
                    .Select(p => (p.p.Param, p.p.Paths.Select(path => path.Split('.')).ToArray()))
                    .ToArray(),
                StringComparer.Ordinal);

        /// <summary>
        /// Types placed by a placement rule rather than the Patient compartment, mapped to the rule's search parameter and its
        /// element path (the server's R4 expression). The first local Patient the parameter references places the resource;
        /// with none, it is hashed by type and id. Either way it has a locator, and every other Patient the parameter references
        /// (local or external) gets a pointer. Rule-placed types are not members of the <c>Patient/{id}/*</c> compartment.
        /// </summary>
        public static readonly FrozenDictionary<string, (string Param, string[] Path)> RulePlacement =
            new Dictionary<string, (string Param, string[] Path)>(StringComparer.Ordinal)
            {
                ["Device"] = ("patient", ["patient"]),

                // R4 Linkage-source is Linkage.item.resource, so every item counts, not only items of type "source".
                ["Linkage"] = ("source", ["item", "resource"]),
            }.ToFrozenDictionary(StringComparer.Ordinal);

        /// <summary>Returns true if resources of this type are placed by their primary patient.</summary>
        public static bool IsPatientPlacedType(string resourceType) => PatientPaths.ContainsKey(resourceType);

        /// <summary>Returns true if resources of this type are placed by a placement rule (<see cref="RulePlacement"/>).</summary>
        public static bool IsRulePlacedType(string resourceType) => RulePlacement.ContainsKey(resourceType);

        private static FrozenDictionary<string, string[][]> BuildPatientPaths()
        {
            var result = new Dictionary<string, string[][]>(StringComparer.Ordinal);
            foreach ((string type, (string Param, string[] Paths)[] parameters) in Definition)
            {
                var ordered = parameters
                    .Select((p, index) => (p.Paths, Rank: Rank(p.Param), Index: index))
                    .OrderBy(p => p.Rank)
                    .ThenBy(p => p.Index)
                    .SelectMany(p => p.Paths)
                    .Distinct(StringComparer.Ordinal)
                    .Select(path => path.Split('.'))
                    .ToArray();
                result.Add(type, ordered);
            }

            return result.ToFrozenDictionary(StringComparer.Ordinal);
        }

        private static int Rank(string param)
        {
            for (int i = 0; i < ParamPriority.Count; i++)
            {
                if (string.Equals(ParamPriority[i], param, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return ParamPriority.Count;
        }
    }
}
