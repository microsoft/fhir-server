// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using EnsureThat;
using Ignixa.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Search.SearchValues;

namespace Microsoft.Health.Fhir.Ignixa.Features.Search
{
    /// <summary>
    /// Lightweight <see cref="IElement"/> resolver for FHIRPath <c>resolve()</c> expressions
    /// such as <c>Encounter.participant.individual.where(resolve() is Practitioner)</c>.
    /// </summary>
    public sealed class IgnixaLightweightReferenceResolver
    {
        private readonly IReferenceSearchValueParser _referenceParser;
        private readonly IgnixaSchemaContext _schemaContext;
        private readonly IType _idType;

        /// <summary>
        /// Initializes a new instance of the <see cref="IgnixaLightweightReferenceResolver"/> class.
        /// </summary>
        /// <param name="referenceParser">The reference search value parser.</param>
        /// <param name="schemaContext">The Ignixa schema context.</param>
        public IgnixaLightweightReferenceResolver(
            IReferenceSearchValueParser referenceParser,
            IgnixaSchemaContext schemaContext)
        {
            EnsureArg.IsNotNull(referenceParser, nameof(referenceParser));
            EnsureArg.IsNotNull(schemaContext, nameof(schemaContext));

            _referenceParser = referenceParser;
            _schemaContext = schemaContext;
            _idType = _schemaContext.Schema.GetTypeDefinition("id")
                ?? throw new InvalidOperationException("The active FHIR schema does not define the 'id' type.");
        }

        /// <summary>
        /// Resolves a FHIR reference string to a lightweight <see cref="IElement"/> stub carrying
        /// the parsed resource type and resource id, or <c>null</c> when the reference cannot be resolved
        /// to a known concrete FHIR resource type.
        /// </summary>
        /// <param name="reference">The reference string.</param>
        /// <returns>A lightweight <see cref="IElement"/> stub, or <c>null</c>.</returns>
        public IElement Resolve(string reference)
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                return null;
            }

            ReferenceSearchValue parsed = _referenceParser.Parse(reference);
            if (parsed?.ResourceType == null)
            {
                return null;
            }

            IType resourceType = _schemaContext.GetConcreteResourceType(parsed.ResourceType);
            if (resourceType is null)
            {
                return null;
            }

            return new StubResourceElement(parsed.ResourceType, parsed.ResourceId, resourceType, _idType);
        }

        /// <summary>
        /// Parses a FHIR reference string and verifies its target resource type is a concrete FHIR resource
        /// without allocating a <see cref="StubResourceElement"/>.
        /// </summary>
        internal bool TryResolveConcreteReference(string reference, out ReferenceSearchValue parsed)
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                parsed = null;
                return false;
            }

            parsed = _referenceParser.Parse(reference);
            if (parsed?.ResourceType == null || !_schemaContext.IsConcreteResourceType(parsed.ResourceType))
            {
                parsed = null;
                return false;
            }

            return true;
        }

        private sealed class StubResourceElement : IElement
        {
            private readonly IReadOnlyList<IElement> _idChildren;

            public StubResourceElement(string resourceType, string resourceId, IType type, IType idType)
            {
                Name = resourceType;
                InstanceType = resourceType;
                Location = resourceType;
                Type = type;

                _idChildren = string.IsNullOrEmpty(resourceId)
                    ? Array.Empty<IElement>()
                    : new IElement[] { new StubIdElement(resourceType, resourceId, idType) };
            }

            public string Name { get; }

            public object Value => null;

            public string InstanceType { get; }

            public string Location { get; }

            public IType Type { get; }

            public bool HasPrimitiveValue => false;

            public IReadOnlyList<IElement> Children(string name = null)
            {
                if (name == null || string.Equals(name, "id", StringComparison.Ordinal))
                {
                    return _idChildren;
                }

                return Array.Empty<IElement>();
            }

            public T Meta<T>()
                where T : class
            {
                return null;
            }
        }

        private sealed class StubIdElement : IElement
        {
            public StubIdElement(string resourceType, string resourceId, IType idType)
            {
                Value = resourceId;
                Location = $"{resourceType}.id";
                Type = idType;
            }

            public string Name => "id";

            public object Value { get; }

            public string InstanceType => "id";

            public string Location { get; }

            public IType Type { get; }

            public bool HasPrimitiveValue => true;

            public IReadOnlyList<IElement> Children(string name = null)
            {
                return Array.Empty<IElement>();
            }

            public T Meta<T>()
                where T : class
            {
                return null;
            }
        }
    }
}
