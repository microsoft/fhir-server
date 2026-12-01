// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;
using System.Text.RegularExpressions;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// The placement contract for a resource's home patient: try the Patient compartment parameters subject, patient and beneficiary,
    /// then the rest in R4 CompartmentDefinition order. The first local <c>Patient/{id}</c> reference in document order wins.
    /// Absolute or foreign-URL references are reported as external (the core keeps pointers for them by id) and never choose the home;
    /// contained references are ignored. Patients are their own home.
    /// </summary>
    internal static partial class CompartmentRules
    {
        private static readonly string[] PriorityParams = { "subject", "patient", "beneficiary" };

        // R4 Patient CompartmentDefinition parameters, in definition order, with the element path each search parameter indexes.
        // Covers the multi-patient types the generator and sampler use; other types have no derived home.
        private static readonly Dictionary<string, (string Param, string Path)[]> Definitions = new(StringComparer.Ordinal)
        {
            ["AllergyIntolerance"] = new[] { ("patient", "patient"), ("recorder", "recorder"), ("asserter", "asserter") },
            ["Appointment"] = new[] { ("actor", "participant.actor") },
            ["AppointmentResponse"] = new[] { ("actor", "actor") },
            ["Basic"] = new[] { ("patient", "subject"), ("author", "author") },
            ["CarePlan"] = new[] { ("patient", "subject"), ("performer", "activity.detail.performer") },
            ["CareTeam"] = new[] { ("patient", "subject"), ("participant", "participant.member") },
            ["Claim"] = new[] { ("patient", "patient"), ("payee", "payee.party") },
            ["Communication"] = new[] { ("subject", "subject"), ("sender", "sender"), ("recipient", "recipient") },
            ["CommunicationRequest"] = new[] { ("subject", "subject"), ("sender", "sender"), ("recipient", "recipient"), ("requester", "requester") },
            ["Condition"] = new[] { ("patient", "subject"), ("asserter", "asserter") },
            ["Consent"] = new[] { ("patient", "patient") },
            ["Coverage"] = new[] { ("policy-holder", "policyHolder"), ("subscriber", "subscriber"), ("beneficiary", "beneficiary"), ("payor", "payor") },
            ["DiagnosticReport"] = new[] { ("subject", "subject") },
            ["DocumentReference"] = new[] { ("subject", "subject"), ("author", "author") },
            ["Encounter"] = new[] { ("patient", "subject") },
            ["ExplanationOfBenefit"] = new[] { ("patient", "patient"), ("payee", "payee.party") },
            ["Group"] = new[] { ("member", "member.entity") },
            ["Immunization"] = new[] { ("patient", "patient") },
            ["List"] = new[] { ("subject", "subject"), ("source", "source") },
            ["MedicationRequest"] = new[] { ("subject", "subject") },
            ["Observation"] = new[] { ("subject", "subject"), ("performer", "performer") },
            ["Patient"] = new[] { ("link", "link.other") },
            ["Procedure"] = new[] { ("patient", "subject"), ("performer", "performer.actor") },
            ["RelatedPerson"] = new[] { ("patient", "patient") },
            ["Specimen"] = new[] { ("subject", "subject") },
        };

        public static bool IsKnown(string resourceType) => resourceType != null && Definitions.ContainsKey(resourceType);

        /// <summary>
        /// Returns the compartment parameters of a type in placement priority order.
        /// </summary>
        public static IReadOnlyList<(string Param, string Path)> OrderedParams(string resourceType)
        {
            if (resourceType == null || !Definitions.TryGetValue(resourceType, out var definition))
            {
                return Array.Empty<(string, string)>();
            }

            return definition
                .Select((p, index) => (p, index))
                .OrderBy(x => Array.IndexOf(PriorityParams, x.p.Param) is int priority && priority >= 0 ? priority : PriorityParams.Length + x.index)
                .Select(x => x.p)
                .ToList();
        }

        /// <summary>
        /// Returns every Patient reference in the resource's compartment parameters, in placement priority order and then document order.
        /// </summary>
        public static List<PatientReference> GetPatientReferences(JsonElement resource)
        {
            var result = new List<PatientReference>();
            if (resource.ValueKind != JsonValueKind.Object || !resource.TryGetProperty("resourceType", out var type) || type.ValueKind != JsonValueKind.String)
            {
                return result;
            }

            foreach (var (param, path) in OrderedParams(type.GetString()))
            {
                foreach (var reference in Navigate(resource, path.Split('.')))
                {
                    if (reference.ValueKind == JsonValueKind.Object
                        && reference.TryGetProperty("reference", out var value)
                        && value.ValueKind == JsonValueKind.String
                        && TryParsePatientReference(value.GetString(), out var id, out var external))
                    {
                        result.Add(new PatientReference(param, id, external, value.GetString()));
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Returns the patient whose shard stores the resource: the resource itself for a Patient, otherwise the first local Patient
        /// reference in priority order, or null when there is none (the resource is placed by hashing).
        /// </summary>
        public static string GetHomePatientId(JsonElement resource)
        {
            if (resource.ValueKind == JsonValueKind.Object
                && resource.TryGetProperty("resourceType", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "Patient")
            {
                return resource.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
            }

            return GetPatientReferences(resource).FirstOrDefault(r => !r.External)?.PatientId;
        }

        /// <summary>
        /// Parses <c>Patient/{id}</c> (local) or <c>{absolute base}/Patient/{id}</c> (external), with an optional <c>/_history/{v}</c>.
        /// Contained (<c>#x</c>), urn and other-type references return false.
        /// </summary>
        public static bool TryParsePatientReference(string reference, out string patientId, out bool external)
        {
            patientId = null;
            external = false;
            if (string.IsNullOrEmpty(reference))
            {
                return false;
            }

            var match = PatientReferenceRegex().Match(reference);
            if (!match.Success)
            {
                return false;
            }

            patientId = match.Groups["id"].Value;
            external = match.Groups["base"].Success;
            return true;
        }

        private static IEnumerable<JsonElement> Navigate(JsonElement element, string[] path, int index = 0)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    foreach (var found in Navigate(item, path, index))
                    {
                        yield return found;
                    }
                }

                yield break;
            }

            if (index == path.Length)
            {
                yield return element;
                yield break;
            }

            if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(path[index], out var child))
            {
                foreach (var found in Navigate(child, path, index + 1))
                {
                    yield return found;
                }
            }
        }

        [GeneratedRegex(@"^(?:(?<base>[A-Za-z][A-Za-z0-9+.\-]*://\S+?)/)?Patient/(?<id>[A-Za-z0-9\-\.]{1,64})(?:/_history/[^/]+)?$", RegexOptions.CultureInvariant)]
        private static partial Regex PatientReferenceRegex();
    }
}
