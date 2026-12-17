// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using Ignixa.Abstractions;
using Ignixa.Specification.Generated;
using Ignixa.Validation.Abstractions;
using Ignixa.Validation.Schema;
using Microsoft.Health.Fhir.Core.Models;

namespace Microsoft.Health.Fhir.Ignixa
{
    /// <summary>
    /// Provides access to the Ignixa generated FHIR schema for the FHIR version reported by an
    /// <see cref="IModelInfoProvider"/>.
    /// </summary>
    public sealed class IgnixaSchemaContext
    {
        private readonly FrozenSet<string> _supportedResourceTypes;
        private readonly CachedValidationSchemaResolver _validationSchemaResolver;

        /// <summary>
        /// Initializes a new instance of the <see cref="IgnixaSchemaContext"/> class.
        /// </summary>
        /// <param name="modelInfoProvider">The model info provider used to determine the active FHIR version.</param>
        public IgnixaSchemaContext(IModelInfoProvider modelInfoProvider)
        {
            ArgumentNullException.ThrowIfNull(modelInfoProvider);

            _supportedResourceTypes = modelInfoProvider.GetResourceTypeNames().ToFrozenSet(StringComparer.Ordinal);
            Schema = GetSchemaProvider(modelInfoProvider.Version);
            _validationSchemaResolver = new CachedValidationSchemaResolver(
                new StructureDefinitionSchemaResolver(Schema));
        }

        /// <summary>
        /// Gets the generated Ignixa schema for the current FHIR version, including reference metadata.
        /// </summary>
        public IFhirSchemaProvider Schema { get; }

        /// <summary>
        /// Gets the cached <see cref="ValidationSchema"/> for the specified FHIR resource type, or <c>null</c> if none exists.
        /// </summary>
        internal ValidationSchema GetValidationSchema(string resourceType)
        {
            if (string.IsNullOrEmpty(resourceType))
            {
                return null;
            }

            return _validationSchemaResolver.GetSchema($"http://hl7.org/fhir/StructureDefinition/{resourceType}");
        }

        /// <summary>
        /// Resolves <paramref name="resourceType"/> to its concrete FHIR resource type definition, or <c>null</c>
        /// when the name is missing, unknown, unsupported by <see cref="IModelInfoProvider.GetResourceTypeNames"/>,
        /// abstract (<c>Resource</c>, <c>DomainResource</c>), or a datatype.
        /// </summary>
        internal IType GetConcreteResourceType(string resourceType)
        {
            if (string.IsNullOrEmpty(resourceType) || !_supportedResourceTypes.Contains(resourceType))
            {
                return null;
            }

            IType type = Schema.GetTypeDefinition(resourceType);
            return type is { Info.IsResource: true, Info.IsAbstract: false } ? type : null;
        }

        /// <summary>
        /// Returns <c>true</c> when <paramref name="resourceType"/> is a concrete FHIR resource type in the active schema.
        /// </summary>
        internal bool IsConcreteResourceType(string resourceType) => GetConcreteResourceType(resourceType) is not null;

        /// <summary>
        /// Returns <c>true</c> when <paramref name="resourceType"/> is a concrete FHIR resource type defined by
        /// <see cref="Schema"/>, including types omitted from <see cref="IModelInfoProvider.GetResourceTypeNames"/>
        /// (such as <c>Citation</c> in R5) for union-branch pruning.
        /// </summary>
        internal bool IsSchemaConcreteResourceType(string resourceType)
        {
            if (string.IsNullOrEmpty(resourceType))
            {
                return false;
            }

            IType type = Schema.GetTypeDefinition(resourceType);
            return type is { Info.IsResource: true, Info.IsAbstract: false };
        }

        private static IFhirSchemaProvider GetSchemaProvider(FhirSpecification version)
        {
            return version switch
            {
                FhirSpecification.Stu3 => new STU3CoreSchemaProvider(),
                FhirSpecification.R4 => new R4CoreSchemaProvider(),
                FhirSpecification.R4B => new R4BCoreSchemaProvider(),
                FhirSpecification.R5 => new R5CoreSchemaProvider(),
                _ => throw new NotSupportedException($"FHIR version '{version}' is not supported by the Ignixa schema provider."),
            };
        }
    }
}
