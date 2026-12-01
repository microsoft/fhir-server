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
    /// Applies the ADR 2611 placement rules to a single resource. Placement uses only the resource's own local references
    /// (<c>Patient/{id}</c>, or an absolute URL of this server when <see cref="ServerBaseUrl"/> is set).
    /// Precedence: Patient, replicated reference type, placement rule (Device, Linkage), primary patient, hash by type and id.
    /// </summary>
    internal sealed class ResourcePlacer
    {
        private const string PatientPrefix = "Patient/";
        private const string PatientSegment = "/Patient/";

        public ResourcePlacer(bool replicateReferenceTypes = true, string serverBaseUrl = null)
        {
            ReplicateReferenceTypes = replicateReferenceTypes;
            ServerBaseUrl = NormalizeBaseUrl(serverBaseUrl);
        }

        /// <summary>Gets a value indicating whether reference types are copied to every shard.</summary>
        public bool ReplicateReferenceTypes { get; }

        /// <summary>Gets this server's base URL (ending in <c>/</c>); absolute references under it count as local.</summary>
        public string ServerBaseUrl { get; }

        /// <summary>Returns true for types that need a <c>ResourceLocator</c> row (they may live outside <c>hash(type, id)</c>).</summary>
        public static bool NeedsLocator(string resourceType) =>
            !string.Equals(resourceType, "Patient", StringComparison.Ordinal)
            && !PlacementRules.ReplicatedTypes.Contains(resourceType)
            && (PlacementRules.IsPatientPlacedType(resourceType) || PlacementRules.IsRulePlacedType(resourceType));

        /// <summary>
        /// Returns true for types that get <c>CompartmentPointer</c> rows: located Patient compartment members and rule-placed types.
        /// </summary>
        public static bool HasCompartmentPointers(string resourceType) => NeedsLocator(resourceType);

        /// <summary>Normalizes a base URL to end in a single <c>/</c>; null or empty means none.</summary>
        public static string NormalizeBaseUrl(string baseUrl) =>
            string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.TrimEnd('/') + "/";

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

            return TryGetIdAfterPrefix(reference.AsSpan(PatientPrefix.Length), out patientId);
        }

        /// <summary>Classifies a Patient-compartment reference value.</summary>
        public PatientReferenceKind Classify(string reference, out string patientId)
        {
            patientId = null;
            if (string.IsNullOrEmpty(reference))
            {
                return PatientReferenceKind.None;
            }

            if (TryGetLocalPatientId(reference, out patientId))
            {
                return PatientReferenceKind.Local;
            }

            if (reference[0] == '#')
            {
                return PatientReferenceKind.Contained;
            }

            if (reference.StartsWith("urn:", StringComparison.Ordinal))
            {
                return PatientReferenceKind.Urn;
            }

            if (reference.StartsWith("Patient?", StringComparison.Ordinal))
            {
                return PatientReferenceKind.Conditional;
            }

            if (reference.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || reference.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (ServerBaseUrl != null
                    && reference.StartsWith(ServerBaseUrl, StringComparison.OrdinalIgnoreCase)
                    && TryGetLocalPatientId(reference[ServerBaseUrl.Length..], out patientId))
                {
                    return PatientReferenceKind.ServerBaseUrl;
                }

                int segment = reference.LastIndexOf(PatientSegment, StringComparison.Ordinal);
                while (segment >= 0)
                {
                    if (TryGetIdAfterPrefix(reference.AsSpan(segment + PatientSegment.Length), out patientId))
                    {
                        return PatientReferenceKind.External;
                    }

                    segment = segment == 0 ? -1 : reference.LastIndexOf(PatientSegment, segment - 1, StringComparison.Ordinal);
                }
            }

            patientId = null;
            return PatientReferenceKind.None;
        }

        /// <summary>Places a parsed resource.</summary>
        public ResourcePlacement Place(JsonElement resource)
        {
            string resourceType = GetRequiredString(resource, "resourceType");
            string id = GetRequiredString(resource, "id");
            bool needsLocator = NeedsLocator(resourceType);

            if (string.Equals(resourceType, "Patient", StringComparison.Ordinal))
            {
                // A Patient is keyed by its own id; each Patient.link.other target (local or foreign) gets a pointer to it.
                var links = new PatientReferences();
                links.Add(PatientReferenceKind.Local, id);
                WalkReferences(resource, ["link", "other"], 0, reference => links.Add(Classify(reference, out string patientId), patientId));
                return new ResourcePlacement(resourceType, id, PlacementHash.BucketForPatient(id), PlacementReason.Patient, id, links.Local, false)
                {
                    ExternalPatientIds = links.External,
                };
            }

            if (PlacementRules.ReplicatedTypes.Contains(resourceType))
            {
                short home = PlacementHash.BucketForResource(resourceType, id);
                return ReplicateReferenceTypes
                    ? new ResourcePlacement(resourceType, id, home, PlacementReason.Replicated, null, [], false)
                    : Hashed(resourceType, id, needsLocator, null);
            }

            if (PlacementRules.RulePlacement.TryGetValue(resourceType, out (string Param, string[] Path) rule))
            {
                var references = new PatientReferences();
                WalkReferences(resource, rule.Path, 0, reference => references.Add(Classify(reference, out string patientId), patientId));
                return references.Local.Count > 0
                    ? new ResourcePlacement(resourceType, id, PlacementHash.BucketForPatient(references.Local[0]), PlacementReason.Rule, references.Local[0], references.Local, needsLocator)
                    {
                        ExternalPatientIds = references.External,
                        Unresolved = references.Unresolved,
                    }
                    : Hashed(resourceType, id, needsLocator, references) with { ExternalPatientIds = references.External };
            }

            if (PlacementRules.PatientPaths.TryGetValue(resourceType, out string[][] paths))
            {
                var references = new PatientReferences();
                foreach (string[] path in paths)
                {
                    WalkReferences(resource, path, 0, reference => references.Add(Classify(reference, out string patientId), patientId));
                }

                IReadOnlyList<string> external = needsLocator ? references.External : [];
                if (references.Local.Count > 0)
                {
                    return new ResourcePlacement(resourceType, id, PlacementHash.BucketForPatient(references.Local[0]), PlacementReason.PrimaryPatient, references.Local[0], references.Local, needsLocator)
                    {
                        ExternalPatientIds = external,
                        Unresolved = references.Unresolved,
                    };
                }

                return Hashed(resourceType, id, needsLocator, references) with { ExternalPatientIds = external };
            }

            return Hashed(resourceType, id, needsLocator, null);
        }

        private static ResourcePlacement Hashed(string resourceType, string id, bool needsLocator, PatientReferences references) =>
            new(resourceType, id, PlacementHash.BucketForResource(resourceType, id), PlacementReason.Hashed, null, [], needsLocator)
            {
                Unresolved = references?.Unresolved ?? UnresolvedPatientReferences.None,
            };

        private static bool TryGetIdAfterPrefix(ReadOnlySpan<char> rest, out string patientId)
        {
            patientId = null;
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

        /// <summary>
        /// Lists every Patient-like reference in the resource's compartment parameters (or its placement rule's parameter), in
        /// priority order, with the parameter that carries it. Non-Patient references are omitted.
        /// </summary>
        public List<(string Param, PatientReferenceKind Kind, string PatientId)> GetCompartmentReferences(JsonElement resource)
        {
            var result = new List<(string Param, PatientReferenceKind Kind, string PatientId)>();
            if (!resource.TryGetProperty("resourceType", out JsonElement type) || type.ValueKind != JsonValueKind.String)
            {
                return result;
            }

            (string Param, string[][] Paths)[] parameters;
            if (PlacementRules.RulePlacement.TryGetValue(type.GetString(), out (string Param, string[] Path) rule))
            {
                parameters = [(rule.Param, [rule.Path])];
            }
            else if (!PlacementRules.ParamPaths.TryGetValue(type.GetString(), out parameters))
            {
                return result;
            }

            foreach ((string param, string[][] paths) in parameters)
            {
                foreach (string[] path in paths)
                {
                    WalkReferences(resource, path, 0, reference =>
                    {
                        PatientReferenceKind kind = Classify(reference, out string patientId);
                        if (kind != PatientReferenceKind.None)
                        {
                            result.Add((param, kind, patientId));
                        }
                    });
                }
            }

            return result;
        }

        private static void WalkReferences(JsonElement element, string[] path, int index, Action<string> onReference)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray())
                {
                    WalkReferences(item, path, index, onReference);
                }

                return;
            }

            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (index == path.Length)
            {
                if (element.TryGetProperty("reference", out JsonElement reference) && reference.ValueKind == JsonValueKind.String)
                {
                    onReference(reference.GetString());
                }

                return;
            }

            if (element.TryGetProperty(path[index], out JsonElement child))
            {
                WalkReferences(child, path, index + 1, onReference);
            }
        }

        private sealed class PatientReferences
        {
            private readonly HashSet<string> _seenLocal = new(StringComparer.Ordinal);
            private readonly HashSet<string> _seenExternal = new(StringComparer.Ordinal);

            public List<string> Local { get; } = [];

            public List<string> External { get; } = [];

            public UnresolvedPatientReferences Unresolved { get; private set; }

            public void Add(PatientReferenceKind kind, string patientId)
            {
                switch (kind)
                {
                    case PatientReferenceKind.Local:
                    case PatientReferenceKind.ServerBaseUrl:
                        if (_seenLocal.Add(patientId))
                        {
                            Local.Add(patientId);
                        }

                        break;
                    case PatientReferenceKind.External:
                        Unresolved |= UnresolvedPatientReferences.External;
                        if (_seenExternal.Add(patientId))
                        {
                            External.Add(patientId);
                        }

                        break;
                    case PatientReferenceKind.Contained:
                        Unresolved |= UnresolvedPatientReferences.Contained;
                        break;
                    case PatientReferenceKind.Conditional:
                        Unresolved |= UnresolvedPatientReferences.Conditional;
                        break;
                    case PatientReferenceKind.Urn:
                        Unresolved |= UnresolvedPatientReferences.Urn;
                        break;
                }
            }
        }
    }
}
