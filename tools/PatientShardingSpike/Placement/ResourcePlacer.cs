// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement
{
    /// <summary>
    /// Applies the ADR 2611 placement rules to a single resource. Placement uses only the resource's own references.
    /// Precedence: Patient, Linkage rule, replicated reference type, primary patient, hash by type and id.
    /// </summary>
    internal sealed class ResourcePlacer
    {
        private const string PatientPrefix = "Patient/";

        public ResourcePlacer(bool replicateReferenceTypes = true)
        {
            ReplicateReferenceTypes = replicateReferenceTypes;
        }

        /// <summary>Gets a value indicating whether reference types are copied to every shard.</summary>
        public bool ReplicateReferenceTypes { get; }

        /// <summary>Returns true for types that need a <c>ResourceLocator</c> row (they may live outside <c>hash(type, id)</c>).</summary>
        public static bool NeedsLocator(string resourceType) =>
            !string.Equals(resourceType, "Patient", StringComparison.Ordinal)
            && !PlacementRules.ReplicatedTypes.Contains(resourceType)
            && (PlacementRules.IsPatientPlacedType(resourceType) || string.Equals(resourceType, "Linkage", StringComparison.Ordinal));

        /// <summary>
        /// Extracts the patient id from a local <c>Patient/{id}</c> reference (optionally versioned).
        /// Absolute, contained and conditional references are not local and return false. Matching is case-sensitive.
        /// </summary>
        public static bool TryGetLocalPatientId(string reference, out string patientId)
        {
            patientId = null;
            if (reference == null || !reference.StartsWith(PatientPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            ReadOnlySpan<char> rest = reference.AsSpan(PatientPrefix.Length);
            int slash = rest.IndexOf('/');
            if (slash >= 0)
            {
                if (!rest[slash..].StartsWith("/_history/", StringComparison.Ordinal))
                {
                    return false;
                }

                rest = rest[..slash];
            }

            if (rest.IsEmpty || rest.ContainsAny('?', '#'))
            {
                return false;
            }

            patientId = rest.ToString();
            return true;
        }

        /// <summary>Places a parsed resource.</summary>
        public ResourcePlacement Place(JsonElement resource)
        {
            string resourceType = GetRequiredString(resource, "resourceType");
            string id = GetRequiredString(resource, "id");
            bool needsLocator = NeedsLocator(resourceType);

            if (string.Equals(resourceType, "Patient", StringComparison.Ordinal))
            {
                var patients = new List<string> { id };
                CollectPatients(resource, PlacementRules.PatientPaths[resourceType], patients);
                return new ResourcePlacement(resourceType, id, PlacementHash.BucketForPatient(id), PlacementReason.Patient, id, patients, false);
            }

            if (string.Equals(resourceType, "Linkage", StringComparison.Ordinal))
            {
                string sourcePatient = GetLinkageSourcePatient(resource);
                return sourcePatient != null
                    ? new ResourcePlacement(resourceType, id, PlacementHash.BucketForPatient(sourcePatient), PlacementReason.Linkage, sourcePatient, [sourcePatient], needsLocator)
                    : Hashed(resourceType, id, [], needsLocator);
            }

            if (PlacementRules.ReplicatedTypes.Contains(resourceType))
            {
                short home = PlacementHash.BucketForResource(resourceType, id);
                return ReplicateReferenceTypes
                    ? new ResourcePlacement(resourceType, id, home, PlacementReason.Replicated, null, [], false)
                    : Hashed(resourceType, id, [], false);
            }

            if (PlacementRules.PatientPaths.TryGetValue(resourceType, out string[][] paths))
            {
                var patients = new List<string>();
                CollectPatients(resource, paths, patients);
                if (patients.Count > 0)
                {
                    return new ResourcePlacement(resourceType, id, PlacementHash.BucketForPatient(patients[0]), PlacementReason.PrimaryPatient, patients[0], patients, needsLocator);
                }
            }

            return Hashed(resourceType, id, [], needsLocator);
        }

        private static ResourcePlacement Hashed(string resourceType, string id, IReadOnlyList<string> patients, bool needsLocator) =>
            new(resourceType, id, PlacementHash.BucketForResource(resourceType, id), PlacementReason.Hashed, null, patients, needsLocator);

        private static string GetRequiredString(JsonElement resource, string name)
        {
            if (resource.ValueKind != JsonValueKind.Object
                || !resource.TryGetProperty(name, out JsonElement value)
                || value.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(value.GetString()))
            {
                throw new FormatException($"Resource is missing a string '{name}'.");
            }

            return value.GetString();
        }

        private static string GetLinkageSourcePatient(JsonElement resource)
        {
            if (!resource.TryGetProperty("item", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (JsonElement item in items.EnumerateArray())
            {
                if (item.TryGetProperty("type", out JsonElement type)
                    && type.ValueKind == JsonValueKind.String
                    && type.ValueEquals("source"))
                {
                    // Only the first source item is the placement key; a non-Patient source means "hash it".
                    return item.TryGetProperty("resource", out JsonElement reference)
                        && reference.TryGetProperty("reference", out JsonElement value)
                        && value.ValueKind == JsonValueKind.String
                        && TryGetLocalPatientId(value.GetString(), out string patientId)
                        ? patientId
                        : null;
                }
            }

            return null;
        }

        private static void CollectPatients(JsonElement resource, string[][] paths, List<string> patients)
        {
            foreach (string[] path in paths)
            {
                Walk(resource, path, 0, patients);
            }
        }

        private static void Walk(JsonElement element, string[] path, int index, List<string> patients)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray())
                {
                    Walk(item, path, index, patients);
                }

                return;
            }

            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (index == path.Length)
            {
                if (element.TryGetProperty("reference", out JsonElement reference)
                    && reference.ValueKind == JsonValueKind.String
                    && TryGetLocalPatientId(reference.GetString(), out string patientId)
                    && !patients.Contains(patientId, StringComparer.Ordinal))
                {
                    patients.Add(patientId);
                }

                return;
            }

            if (element.TryGetProperty(path[index], out JsonElement child))
            {
                Walk(child, path, index + 1, patients);
            }
        }
    }
}
