// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Linq;
using Ignixa.Abstractions;
using Ignixa.Specification.Generated;
using Ignixa.Validation.Abstractions;
using Ignixa.Validation.Schema;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Ignixa.Features.Operations.Import;

namespace Microsoft.Health.Fhir.Ignixa
{
    /// <summary>
    /// Provides access to the Ignixa generated FHIR schema for the FHIR version reported by an
    /// <see cref="IModelInfoProvider"/>.
    /// </summary>
    public sealed class IgnixaSchemaContext
    {
        private readonly FrozenSet<string> _concreteResourceTypes;
        private readonly CachedValidationSchemaResolver _validationSchemaResolver;
        private readonly Lazy<ImportInstantMap> _importInstants;

        /// <summary>
        /// Initializes a new instance of the <see cref="IgnixaSchemaContext"/> class.
        /// </summary>
        /// <param name="modelInfoProvider">The model info provider used to determine the active FHIR version.</param>
        public IgnixaSchemaContext(IModelInfoProvider modelInfoProvider)
        {
            ArgumentNullException.ThrowIfNull(modelInfoProvider);

            Schema = GetSchemaProvider(modelInfoProvider.Version);
            _importInstants = new Lazy<ImportInstantMap>(() => new ImportInstantMap(Schema));
            _concreteResourceTypes = modelInfoProvider.GetResourceTypeNames()
                .Where(name => Schema.GetTypeDefinition(name) is { Info.IsResource: true, Info.IsAbstract: false })
                .ToFrozenSet(StringComparer.Ordinal);
            _validationSchemaResolver = new CachedValidationSchemaResolver(
                new StructureDefinitionSchemaResolver(Schema));
        }

        /// <summary>
        /// Gets the generated Ignixa schema for the current FHIR version, including reference metadata.
        /// </summary>
        public IFhirSchemaProvider Schema { get; }

        internal ImportInstantMap ImportInstants => _importInstants.Value;

        /// <summary>
        /// Gets the cached <see cref="ValidationSchema"/> for the specified FHIR resource type, or <c>null</c> if none exists.
        /// </summary>
        internal ValidationSchema GetValidationSchema(string resourceType)
            => _validationSchemaResolver.GetSchema($"http://hl7.org/fhir/StructureDefinition/{resourceType}");

        /// <summary>
        /// Returns <c>true</c> when <paramref name="resourceType"/> is a supported concrete FHIR resource type in the active schema.
        /// </summary>
        internal bool IsConcreteResourceType(string resourceType)
            => !string.IsNullOrEmpty(resourceType) && _concreteResourceTypes.Contains(resourceType);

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
