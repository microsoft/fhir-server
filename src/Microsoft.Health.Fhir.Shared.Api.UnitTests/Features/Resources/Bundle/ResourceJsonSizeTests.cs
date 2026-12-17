// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Microsoft.Health.Fhir.Api.Features.Resources.Bundle;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Api.UnitTests.Features.Resources.Bundle
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Bundle)]
    public class ResourceJsonSizeTests
    {
        public static IEnumerable<object[]> Resources()
        {
            yield return new object[] { Samples.GetDefaultPatient().ToPoco<Resource>() };
            yield return new object[] { Samples.GetDefaultObservation().ToPoco<Resource>() };
            yield return new object[] { Samples.GetDefaultPractitioner().ToPoco<Resource>() };
            yield return new object[] { Samples.GetDefaultOrganization().ToPoco<Resource>() };
            yield return new object[] { Samples.GetDefaultMedication().ToPoco<Resource>() };
            yield return new object[] { Samples.GetDefaultList().ToPoco<Resource>() };
            yield return new object[] { Samples.GetDefaultCoverage().ToPoco<Resource>() };
            yield return new object[]
            {
                new Patient
                {
                    Id = "p1",
                    Name = { new HumanName { Family = "Jos\u00e9 \u540d \"quoted\" <tag> &", Given = new[] { "line\nbreak\ttab" } } },
                    BirthDate = "1970-01-01",
                    Active = true,
                    Text = new Narrative { Status = Narrative.NarrativeStatus.Generated, Div = "<div xmlns=\"http://www.w3.org/1999/xhtml\">caf\u00e9 &amp; <b>bold</b></div>" },
                    Extension = { new Extension("http://example.org/ext", new FhirDecimal(12.50m)) },
                },
            };
            yield return new object[]
            {
                new Observation
                {
                    Status = ObservationStatus.Final,
                    Code = new CodeableConcept("http://loinc.org", "29463-7"),
                    Value = new Quantity(72.0500m, "kg"),
                    Effective = new FhirDateTime(new DateTimeOffset(2024, 5, 1, 10, 30, 0, TimeSpan.FromHours(-7))),
                    Contained = { new Patient { Id = "c1" } },
                },
            };
        }

        [Theory]
        [MemberData(nameof(Resources))]
        public void GivenAResource_WhenMeasured_ThenTheSizeMatchesTheSerializedRequestBody(Resource resource)
        {
            long expected = new FhirJsonSerializer().SerializeToBytes(resource).LongLength;

            Assert.Equal(expected, ResourceJsonSize.Measure(resource));
        }

        [Fact]
        public void GivenAResourceLargerThanTheScratchBuffer_WhenMeasured_ThenTheSizeMatchesTheSerializedRequestBody()
        {
            var patient = new Patient
            {
                Text = new Narrative { Status = Narrative.NarrativeStatus.Generated, Div = $"<div xmlns=\"http://www.w3.org/1999/xhtml\">{new string('\u00e9', 3 * 1024 * 1024)}</div>" },
            };

            long expected = new FhirJsonSerializer().SerializeToBytes(patient).LongLength;

            Assert.Equal(expected, ResourceJsonSize.Measure(patient));
        }

        [Fact]
        public void GivenTextOutsideTheBasicMultilingualPlane_WhenMeasured_ThenEachCharacterCountsAsItsEscapedForm()
        {
            var patient = new Patient { Name = { new HumanName { Family = "\ud83d\ude00\ud83d\ude00" } } };

            long expected = new FhirJsonSerializer().SerializeToBytes(patient).LongLength;

            Assert.Equal(expected + (2 * (12 - 4)), ResourceJsonSize.Measure(patient));
        }
    }
}
