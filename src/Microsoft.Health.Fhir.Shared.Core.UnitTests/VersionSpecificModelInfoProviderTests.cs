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
        [InlineData("NotAResource", false, false)]
        {

        }
    }
}
