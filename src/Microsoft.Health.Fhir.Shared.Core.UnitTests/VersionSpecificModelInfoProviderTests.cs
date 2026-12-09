// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using Hl7.Fhir.Model;
using Microsoft.Health.Fhir.Core;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Core.UnitTests
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Operations)]
    public class VersionSpecificModelInfoProviderTests
    {
        private readonly VersionSpecificModelInfoProvider _provider = new VersionSpecificModelInfoProvider();

        [Fact]
        public void GivenAllModelInfoNames_WhenCallingIsKnownResourceIgnoreCase_ThenMatchesFirelyModelInfo()
        {
            // Arrange
            var candidates = new HashSet<string>(StringComparer.Ordinal)
            {
                string.Empty,
                " ",
                "Patient",
                "patient",
                "PATIENT",
                "Observation",
                "observation",
                "Resource",
                "resource",
                "DomainResource",
                "domainresource",
                "CanonicalResource",
                "MetadataResource",
                "string",
                "String",
                "CodeableConcept",
                "HumanName",
                "Reference",
                "Bundle",
                "Parameters",
                "NotAResource",
            };

            foreach (var mapping in ModelInfo.ModelInspector.ClassMappings)
            {
                candidates.Add(mapping.Name);
                candidates.Add(mapping.Name.ToLowerInvariant());
                candidates.Add(mapping.Name.ToUpperInvariant());
            }

            foreach (string resource in ModelInfo.SupportedResources)
            {
                candidates.Add(resource);
                candidates.Add(resource.ToLowerInvariant());
            }

            foreach (string resource in Enum.GetNames<ResourceType>())
            {
                candidates.Add(resource);
                candidates.Add(resource.ToLowerInvariant());
            }

            // Act & Assert
            foreach (string candidate in candidates)
            {
                bool expected = ModelInfo.IsKnownResource(candidate);
                bool actual = _provider.IsKnownResource(candidate, ignoreCase: true);
                Assert.True(expected == actual, $"Parity mismatch for '{candidate}': expected {expected}, actual {actual}.");
            }
        }

        [Fact]
        public void GivenNullName_WhenCallingIsKnownResourceIgnoreCase_ThenMatchesFirelyNullBehavior()
        {
            // Arrange
            Exception firelyException = Record.Exception(() => ModelInfo.IsKnownResource((string)null));

            // Act
            Exception providerException = Record.Exception(() => _provider.IsKnownResource(null, ignoreCase: true));

            // Assert
            Assert.NotNull(firelyException);
            Assert.IsType(firelyException.GetType(), providerException);
        }

        [Fact]
        public void GivenKnownResourcesDatatypesAndInvalidNames_WhenCallingIsKnownResource_ThenReturnsExpectedValues()
        {
            // Act & Assert
            Assert.True(_provider.IsKnownResource("Patient", ignoreCase: true));
            Assert.True(_provider.IsKnownResource("patient", ignoreCase: true));
            Assert.True(_provider.IsKnownResource("Patient", ignoreCase: false));
            Assert.False(_provider.IsKnownResource("patient", ignoreCase: false));
            Assert.False(_provider.IsKnownResource("string", ignoreCase: true));
            Assert.False(_provider.IsKnownResource("CodeableConcept", ignoreCase: true));
            Assert.False(_provider.IsKnownResource(string.Empty, ignoreCase: true));
            Assert.False(_provider.IsKnownResource("NotAResource", ignoreCase: true));
        }

        [Fact]
        public void GivenAllModelInfoNames_WhenCallingIsKnownResourceCaseSensitive_ThenMatchesFindClassMapping()
        {
            // Arrange
            var candidates = new HashSet<string>(StringComparer.Ordinal)
            {
                string.Empty,
                "Patient",
                "patient",
                "Resource",
                "DomainResource",
                "string",
                "CodeableConcept",
                "NotAResource",
            };

            foreach (var mapping in ModelInfo.ModelInspector.ClassMappings)
            {
                candidates.Add(mapping.Name);
                candidates.Add(mapping.Name.ToLowerInvariant());
            }

            foreach (string resource in ModelInfo.SupportedResources)
            {
                candidates.Add(resource);
            }

            // Act & Assert
            foreach (string candidate in candidates)
            {
                bool expected = ModelInfo.ModelInspector.FindClassMapping(candidate)?.Name == candidate;
                bool actual = _provider.IsKnownResource(candidate, ignoreCase: false);
                Assert.True(expected == actual, $"Case-sensitive parity mismatch for '{candidate}': expected {expected}, actual {actual}.");
            }
        }
    }
}
