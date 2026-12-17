// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.Health.Fhir.Api.Features.Resources.Bundle;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Api.UnitTests.Features.Resources.Bundle
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Bundle)]
    public class RawBundleEntryResourceReaderTests
    {
        private const string PatientJson =
            """{"resourceType":"Patient","id":"p1","meta":{"versionId":"3","lastUpdated":"2026-12-01T18:40:43.56+00:00","tag":[{"code":"x"}]},"name":[{"family":"Doe"}]}""";

        [Fact]
        public void GivenAResourceWithMetadata_WhenRead_ThenARawElementIsCreatedWithTheOriginalJson()
        {
            Assert.True(TryCreate(PatientJson, out RawResourceElement element));

            Assert.Equal("Patient", element.InstanceType);
            Assert.Equal("p1", element.Id);
            Assert.Equal("3", element.VersionId);
            Assert.Equal(DateTimeOffset.Parse("2026-12-01T18:40:43.56+00:00", CultureInfo.InvariantCulture), element.LastUpdated);
            Assert.Equal(FhirResourceFormat.Json, element.Format);
            Assert.True(element.RawResource.IsMetaSet);
            Assert.Same(PatientJson, element.RawResource.Data);
        }

        [Fact]
        public void GivenNestedIdAndMetaBeforeTopLevelValues_WhenRead_ThenOnlyTopLevelValuesAreUsed()
        {
            const string json =
                """{"contained":[{"resourceType":"Organization","id":"nested","meta":{"versionId":"9","lastUpdated":"2000-01-01T00:00:00Z"}}],"resourceType":"Patient","name":[{"id":"name-id"}],"id":"top","meta":{"versionId":"2","lastUpdated":"2026-01-01T00:00:00Z"}}""";

            Assert.True(TryCreate(json, out RawResourceElement element));

            Assert.Equal("Patient", element.InstanceType);
            Assert.Equal("top", element.Id);
            Assert.Equal("2", element.VersionId);
            Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), element.LastUpdated);
        }

        [Fact]
        public void GivenAUtf8ByteOrderMark_WhenRead_ThenTheResourceIsStillRecognized()
        {
            byte[] bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(PatientJson)).ToArray();

            Assert.True(RawBundleEntryResourceReader.TryCreate(bytes, PatientJson, out RawResourceElement element));
            Assert.Equal("p1", element.Id);
        }

        [Theory]
        [InlineData("""{"resourceType":"OperationOutcome","id":"o1","meta":{"versionId":"1","lastUpdated":"2026-01-01T00:00:00Z"},"issue":[]}""")]
        [InlineData("""{"resourceType":"Patient","meta":{"versionId":"1","lastUpdated":"2026-01-01T00:00:00Z"}}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","meta":{"lastUpdated":"2026-01-01T00:00:00Z"}}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","meta":{"versionId":"1"}}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1"}""")]
        [InlineData("""{"id":"p1","meta":{"versionId":"1","lastUpdated":"2026-01-01T00:00:00Z"}}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","meta":{"versionId":"1","lastUpdated":"not-a-date"}}""")]
        [InlineData("""{"resourceType":"Patient","id":1,"meta":{"versionId":"1","lastUpdated":"2026-01-01T00:00:00Z"}}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","meta":[],"name":[]}""")]
        public void GivenAResponseThatIsNotAPersistedResource_WhenRead_ThenItFallsBackToParsing(string json)
        {
            Assert.False(TryCreate(json, out RawResourceElement element));
            Assert.Null(element);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("[]")]
        [InlineData("\"Patient\"")]
        [InlineData("<Patient xmlns=\"http://hl7.org/fhir\"><id value=\"p1\"/></Patient>")]
        [InlineData("""{"resourceType":"Patient","id":"p1","meta":{"versionId":"1","lastUpdated":"2026-01-01T00:00:00Z"}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","meta":{"versionId":"1","lastUpdated":"2026-01-01T00:00:00Z"}}{}""")]
        [InlineData("""{"resourceType":"Patient","id":"p1","meta":{"versionId":"1","lastUpdated":"2026-01-01T00:00:00Z"},}""")]
        public void GivenABodyThatIsNotASingleJsonObject_WhenRead_ThenItFallsBackToParsing(string body)
        {
            Assert.False(TryCreate(body, out RawResourceElement element));
            Assert.Null(element);
        }

        private static bool TryCreate(string json, out RawResourceElement element)
        {
            return RawBundleEntryResourceReader.TryCreate(Encoding.UTF8.GetBytes(json), json, out element);
        }
    }
}
