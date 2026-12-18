// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using Hl7.Fhir.Model;
using Microsoft.Health.Fhir.Core;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Shared.Core.UnitTests
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Operations)]
    public class VersionSpecificModelInfoProviderTests
    {
        private readonly VersionSpecificModelInfoProvider _provider = new VersionSpecificModelInfoProvider();

        [Fact]
        public void GivenFirelyModelInfo_WhenAccessingModelInspectorRepeatedly_ThenReturnsSameInstance()
        {
            // Pins the Firely contract that caching ModelInfo.ModelInspector relies on.
            Assert.Same(ModelInfo.ModelInspector, ModelInfo.ModelInspector);
        }

        /// <summary>
        /// Verifies case handling and rejects non-resource FHIR types in both modes.
        /// </summary>
        [Theory]
        [InlineData("Patient", true, true)]
        [InlineData("Patient", false, true)]
        [InlineData("patient", true, true)]
        [InlineData("patient", false, false)]
        [InlineData("Observation", false, true)]
        [InlineData("OBSERVATION", true, true)]
        [InlineData("OBSERVATION", false, false)]
        [InlineData("Bundle", true, true)]
        [InlineData("HumanName", true, false)]
        [InlineData("HumanName", false, false)]
        [InlineData("Address", true, false)]
        [InlineData("Address", false, false)]
        [InlineData("CodeableConcept", true, false)]
        [InlineData("CodeableConcept", false, false)]
        [InlineData("string", true, false)]
        [InlineData("string", false, false)]
        [InlineData("NotAResource", true, false)]
        [InlineData("NotAResource", false, false)]
        [InlineData("", true, false)]
        [InlineData("", false, false)]
        public void GivenName_WhenCheckingIsKnownResource_ThenReturnsExpectedResult(string name, bool ignoreCase, bool expected)
        {
            bool actual = _provider.IsKnownResource(name, ignoreCase);

            Assert.Equal(expected, actual);
        }

        /// <summary>
        /// Checks resource recognition against the current FHIR version's model.
        /// </summary>
        [Fact]
        public void GivenVersionSpecificTypeNames_WhenCheckingIsKnownResource_ThenMatchesFirelyResourceClassification()
        {
            var typeNames = ModelInfo.SupportedResources
                .Union(Enum.GetNames<ResourceType>())
                .Union(ModelInfo.ModelInspector.ClassMappings.Select(mapping => mapping.Name));

            foreach (string name in typeNames)
            {
                bool expected = ModelInfo.IsKnownResource(name);

                bool exactMatch = _provider.IsKnownResource(name, ignoreCase: false);
                bool defaultMatch = _provider.IsKnownResource(name.ToLowerInvariant());

                Assert.Equal(expected, exactMatch);
                Assert.Equal(expected, defaultMatch);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void GivenNullName_WhenCheckingIsKnownResource_ThenThrowsArgumentNullException(bool ignoreCase)
        {
            Assert.Throws<ArgumentNullException>(() => _provider.IsKnownResource(null, ignoreCase));
        }

        [Fact]
        public void GivenClrType_WhenGettingFhirTypeNameForType_ThenReturnsExpectedName()
        {
            Assert.Equal("Patient", _provider.GetFhirTypeNameForType(typeof(Patient)));
            Assert.Equal("HumanName", _provider.GetFhirTypeNameForType(typeof(HumanName)));
            Assert.Null(_provider.GetFhirTypeNameForType(typeof(VersionSpecificModelInfoProviderTests)));
        }

        [Fact]
        public void GivenFhirTypeName_WhenGettingTypeForFhirType_ThenReturnsExpectedClrType()
        {
            Assert.Equal(typeof(Patient), _provider.GetTypeForFhirType("Patient"));
            Assert.Equal(typeof(Patient), _provider.GetTypeForFhirType("patient"));
            Assert.Equal(typeof(HumanName), _provider.GetTypeForFhirType("HumanName"));
            Assert.Null(_provider.GetTypeForFhirType("NotAFhirType"));
        }
    }
}
