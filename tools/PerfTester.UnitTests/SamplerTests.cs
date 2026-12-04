// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------
using System.Text.Json;
using Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PerfTester.UnitTests
{
    public class SamplerTests
    {
        [Theory]
        [InlineData("""{"subject":{"reference":"Patient/p1"}}""", true)]
        [InlineData("""{"subject":{"reference":"https://other.example.org/fhir/Patient/p1"}}""", false)]
        [InlineData("""{"subject":{"reference":"Patient/p2"}}""", false)]
        [InlineData("""{}""", false)]
        public void GivenAnObservation_WhenCheckingItsSubject_ThenOnlyTheLocalPatientReferenceCounts(string json, bool expected)
        {
            using var document = JsonDocument.Parse(json);

            Assert.Equal(expected, Sampler.HasLocalSubject(document.RootElement, "p1"));
        }
    }
}
