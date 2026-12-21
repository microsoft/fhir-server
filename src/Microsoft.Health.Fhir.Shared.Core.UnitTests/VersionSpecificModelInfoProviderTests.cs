// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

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
        [Theory]
        [InlineData("Patient", true, true)]
        [InlineData("patient", true, false)]
        [InlineData("NotAResource", false, false)]
        public void GivenResourceTypeName_WhenCheckingKnownResource_ThenRespectsCaseSensitivity(
            string name,
            bool expectedDefault,
            bool expectedExact)
        {
            var provider = new VersionSpecificModelInfoProvider();

            Assert.Equal(expectedDefault, provider.IsKnownResource(name));
            Assert.Equal(expectedExact, provider.IsKnownResource(name, ignoreCase: false));
        }
    }
}
