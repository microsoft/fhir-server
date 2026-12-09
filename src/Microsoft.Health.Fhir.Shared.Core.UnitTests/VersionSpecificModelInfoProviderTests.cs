// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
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

        [Theory]
        [InlineData("Patient", true)]
        [InlineData("patient", true)]
        [InlineData("OBSERVATION", true)]
        [InlineData("Bundle", true)]
        [InlineData("HumanName", false)]
        [InlineData("CodeableConcept", false)]
        [InlineData("NotAResource", false)]
        [InlineData("", false)]
        public void GivenName_WhenCheckingIsKnownResourceIgnoringCase_ThenReturnsExpectedResult(string name, bool expected)
        {
            // Act
            bool result = _provider.IsKnownResource(name, ignoreCase: true);

            // Assert
            Assert.Equal(expected, result);
        }

        [Theory]
        [InlineData("Patient", true)]
        [InlineData("Observation", true)]
        [InlineData("patient", false)]
        [InlineData("OBSERVATION", false)]
        [InlineData("NotAResource", false)]
        [InlineData("", false)]
        public void GivenName_WhenCheckingIsKnownResourceCaseSensitively_ThenReturnsExpectedResult(string name, bool expected)
        {
            // Act
            bool result = _provider.IsKnownResource(name, ignoreCase: false);

            // Assert
            Assert.Equal(expected, result);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void GivenNullName_WhenCheckingIsKnownResource_ThenThrowsArgumentNullException(bool ignoreCase)
        {
            // Act & Assert
            Assert.Throws<ArgumentNullException>(() => _provider.IsKnownResource(null, ignoreCase));
        }

        [Fact]
        public void GivenClrType_WhenGettingFhirTypeNameForType_ThenReturnsExpectedName()
        {
            // Act & Assert
            Assert.Equal("Patient", _provider.GetFhirTypeNameForType(typeof(Patient)));
            Assert.Equal("HumanName", _provider.GetFhirTypeNameForType(typeof(HumanName)));
            Assert.Null(_provider.GetFhirTypeNameForType(typeof(VersionSpecificModelInfoProviderTests)));
        }

        [Fact]
        public void GivenFhirTypeName_WhenGettingTypeForFhirType_ThenReturnsExpectedClrType()
        {
            // Act & Assert
            Assert.Equal(typeof(Patient), _provider.GetTypeForFhirType("Patient"));
            Assert.Equal(typeof(Patient), _provider.GetTypeForFhirType("patient"));
            Assert.Equal(typeof(HumanName), _provider.GetTypeForFhirType("HumanName"));
            Assert.Null(_provider.GetTypeForFhirType("NotAFhirType"));
        }
    }
}
