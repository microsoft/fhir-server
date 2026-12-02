// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Microsoft.Health.Fhir.Api.Features.Resources.Bundle;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Api.UnitTests.Features.Resources.Bundle
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Bundle)]
    public class UnrecognizedCodeDetectorTests
    {
#pragma warning disable CS0618 // Same obsolete setting as the server parsers.
        private static readonly ParserSettings StrictSettings = new ParserSettings { PermissiveParsing = true, TruncateDateTimeToDate = true };
#pragma warning restore CS0618

        [Theory]
        [InlineData("""{"resourceType":"Patient","gender":"female","name":[{"family":"Doe"}]}""", false)]
        [InlineData("""{"resourceType":"Patient","gender":"notARealGender"}""", true)]
        [InlineData("""{"resourceType":"Patient","gender":"Female"}""", true)]
        [InlineData("""{"resourceType":"Observation","status":"bogus","code":{"text":"x"}}""", true)]
        [InlineData("""{"resourceType":"Observation","status":"final","code":{"text":"x"},"component":[{"code":{"text":"y"}}]}""", false)]
        [InlineData("""{"resourceType":"Patient","telecom":[{"system":"pager2","value":"1"}]}""", true)]
        [InlineData("""{"resourceType":"Patient","contact":[{"gender":"unknown-ish"}]}""", true)]
        [InlineData("""{"resourceType":"Patient","contained":[{"resourceType":"Observation","id":"o1","status":"bogus","code":{"text":"x"}}]}""", true)]
        [InlineData("""{"resourceType":"Patient","contained":[{"resourceType":"Observation","id":"o1","status":"final","code":{"text":"x"}}]}""", false)]
        [InlineData("""{"resourceType":"Patient","extension":[{"url":"http://example.org/c","valueCode":"any-code-is-fine"}]}""", false)]
        [InlineData("""{"resourceType":"Patient","maritalStatus":{"coding":[{"system":"http://example.org","code":"free-text-code"}]}}""", false)]
        [InlineData("""{"resourceType":"Patient","gender":"female","_gender":{"extension":[{"url":"http://example.org/e","valueContactPoint":{"system":"pager2","value":"1"}}]}}""", true)]
        [InlineData("""{"resourceType":"Patient","gender":"female","_gender":{"extension":[{"url":"http://example.org/e","valueContactPoint":{"system":"phone","value":"1"}}]}}""", false)]
        [InlineData("""{"resourceType":"Patient","_gender":{"extension":[{"url":"http://example.org/e","valueContactPoint":{"system":"pager2","value":"1"}}]}}""", true)]
        public void GivenAnEntryParsedByTheBundleParser_WhenChecked_ThenResultMatchesWhetherTheStrictParserRejectsIt(string json, bool expected)
        {
            Resource lenient = ParseLikeBundleEntry(json);

            bool detected = UnrecognizedCodeDetector.HasUnrecognizedCode(lenient);

            Assert.Equal(expected, detected);
            Assert.Equal(StrictParserRejects(json), detected);
        }

        [Fact]
        public void GivenNull_WhenChecked_ThenNoUnrecognizedCodeIsReported()
        {
            Assert.False(UnrecognizedCodeDetector.HasUnrecognizedCode(null));
        }

        private static Resource ParseLikeBundleEntry(string json)
        {
            // Mirrors FhirJsonInputFormatter for POST /, which accepts unknown enum literals in bundle entries.
            ParserSettings settings = StrictSettings.Clone();
            settings.AllowUnrecognizedEnums = true;
            settings.AcceptUnknownMembers = true;
            return new FhirJsonParser(settings).Parse<Resource>(json);
        }

        private static bool StrictParserRejects(string json)
        {
            try
            {
                new FhirJsonParser(StrictSettings).Parse<Resource>(json);
                return false;
            }
            catch (FormatException)
            {
                return true;
            }
        }
    }
}
