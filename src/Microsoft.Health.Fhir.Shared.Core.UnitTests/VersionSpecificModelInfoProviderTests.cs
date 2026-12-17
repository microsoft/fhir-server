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
        [InlineData("Patient", true, true)]
        [InlineData("Patient", false, true)]
        [InlineData("patient", true, true)]
        [InlineData("patient", false, false)]
        [InlineData("Observation", false, true)]
        [InlineData("OBSERVATION", true, true)]
        [InlineData("OBSERVATION", false, false)]
        [InlineData("Bundle", true, true)]
        [InlineData("HumanName", true, false)]
        [InlineData("CodeableConcept", true, false)]
        [InlineData("NotAResource", true, false)]
        [InlineData("NotAResource", false, false)]
        [InlineData("", true, false)]
        [InlineData("", false, false)]
        public void GivenName_WhenCheckingIsKnownResource_ThenReturnsExpectedResult(string name, bool ignoreCase, bool expected)
        {
            Assert.Equal(expected, _provider.IsKnownResource(name, ignoreCase));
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
