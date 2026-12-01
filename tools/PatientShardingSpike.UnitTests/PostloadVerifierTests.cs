// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.UnitTests
{
    public class PostloadVerifierTests
    {
        [Theory]
        [InlineData("https://fhir.example.org/Patient/p1/_history/1", "Patient", "p1")]
        [InlineData("https://fhir.example.org/base/Observation/o-2/_history/3", "Observation", "o-2")]
        [InlineData("Encounter/e1/_history/2", "Encounter", "e1")]
        [InlineData("Encounter/e1", "Encounter", "e1")]
        public void GivenATransactionEntryLocation_WhenParsed_ThenTypeAndIdAreReturnedWithoutHistory(string location, string type, string id)
        {
            (string actualType, string actualId) = PostloadVerifier.ParseLocation(location);

            Assert.Equal(type, actualType);
            Assert.Equal(id, actualId);
        }
    }
}
