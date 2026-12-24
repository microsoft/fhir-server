// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EnsureThat;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.Introspection;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Hl7.Fhir.Specification;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Validation;
using Microsoft.Health.Fhir.Core.Models;
using Newtonsoft.Json;
using EvaluationContext = Hl7.FhirPath.EvaluationContext;
using FhirEvaluationContext = Hl7.Fhir.FhirPath.FhirEvaluationContext;

namespace Microsoft.Health.Fhir.Core
{
    /// <summary>
    /// Provides agnostic access to FHIR Models and Resources
    /// </summary>
    public partial class VersionSpecificModelInfoProvider : IModelInfoProvider
    {
        // ModelInfo.ModelInspector returns the same singleton on every access, but its getter
        // re-runs assembly import on R4/R4B/R5. Cache it once.
        private static readonly ModelInspector CachedModelInspector = ModelInfo.ModelInspector;

        private static readonly FrozenSet<string> KnownResourceTypes = CachedModelInspector.ClassMappings
            .Where(mapping => mapping.IsResource)
            .Select(mapping => mapping.Name)
            .ToFrozenSet(StringComparer.Ordinal);

        private static readonly FrozenSet<string> KnownResourceTypesIgnoreCase = KnownResourceTypes.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        public VersionInfo SupportedVersion { get; } = new VersionInfo(ModelInfo.Version);

        public IStructureDefinitionSummaryProvider StructureDefinitionSummaryProvider { get; } = new PocoStructureDefinitionSummaryProvider();

        public string GetFhirTypeNameForType(Type type)
        {
            return CachedModelInspector.GetFhirTypeNameForType(type);
        }

        /// <summary>
        /// Checks whether the name identifies a resource type in this FHIR version.
        /// </summary>
        public bool IsKnownResource(string name, bool ignoreCase = true)
        {
            ArgumentNullException.ThrowIfNull(name);
            return (ignoreCase ? KnownResourceTypesIgnoreCase : KnownResourceTypes).Contains(name);
        }

        public bool IsKnownCompartmentType(string compartmentType)
        {
            return Enum.IsDefined(typeof(CompartmentType), compartmentType);
        }

        public IReadOnlyCollection<string> GetResourceTypeNames()
        {
            List<string> supportedResourceTypes = ModelInfo.SupportedResources;

            if (Version == FhirSpecification.R5)
            {
                supportedResourceTypes = supportedResourceTypes.Where(x => x != "CanonicalResource" && x != "MetadataResource" && x != "Citation").ToList();
            }

            return supportedResourceTypes;
        }

        public IReadOnlyCollection<string> GetCompartmentTypeNames()
        {
            return Enum.GetNames<CompartmentType>();
        }

        public Type GetTypeForFhirType(string resourceType)
        {
            return CachedModelInspector.GetTypeForFhirType(resourceType);
        }

        public EvaluationContext GetEvaluationContext(Func<string, ITypedElement> elementResolver = null)
        {
            return new FhirEvaluationContext
            {
                ElementResolver = elementResolver,
            };
        }

        public ITypedElement ToTypedElement(ISourceNode sourceNode)
        {
            EnsureArg.IsNotNull(sourceNode);

            return sourceNode.ToTypedElement(StructureDefinitionSummaryProvider);
        }

        public ITypedElement ToTypedElement(RawResource rawResource)
        {
            EnsureArg.IsNotNull(rawResource, nameof(rawResource));

            using TextReader reader = new StringReader(rawResource.Data);
            using JsonReader jsonReader = new JsonTextReader(reader);
            try
            {
                ISourceNode sourceNode = FhirJsonNode.Read(jsonReader);
                return sourceNode.ToTypedElement(StructureDefinitionSummaryProvider);
            }
            catch (FormatException ex)
            {
                var issue = new OperationOutcomeIssue(
                    OperationOutcomeConstants.IssueSeverity.Fatal,
                    OperationOutcomeConstants.IssueType.Invalid,
                    ex.Message);

                throw new ResourceNotValidException(new List<OperationOutcomeIssue>() { issue });
            }
        }

        private static FrozenSet<string> CreateKnownResourceTypesIgnoreCase()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var mapping in ModelInfo.ModelInspector.ClassMappings)
            {
                if (ModelInfo.IsKnownResource(mapping.Name))
                {
                    names.Add(mapping.Name);
                }
            }

            foreach (string resource in ModelInfo.SupportedResources)
            {
                if (ModelInfo.IsKnownResource(resource))
                {
                    names.Add(resource);
                }
            }

            foreach (string resource in Enum.GetNames<ResourceType>())
            {
                if (ModelInfo.IsKnownResource(resource))
                {
                    names.Add(resource);
                }
            }

            return names.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        }
    }
}
