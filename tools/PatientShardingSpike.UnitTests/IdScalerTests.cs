// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Json;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Scaling;
using Xunit;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.UnitTests
{
    public class IdScalerTests
    {
        private const string Observation = """
            {"resourceType":"Observation","id":"o1","identifier":[{"value":"o1"}],"subject":{"reference":"Patient/p1"},
             "encounter":{"reference":"Encounter/e1/_history/2"},"performer":[{"reference":"Practitioner/dr"},{"reference":"#c1"},
             {"reference":"https://example.org/Patient/p1"}],"note":[{"text":"say \"hi\" \u00e9"}],"valueString":"p1"}
            """;

        [Fact]
        public void GivenCopyZero_WhenRewritten_ThenTheResourceIsUnchanged()
        {
            JsonElement result = Rewrite(Observation, 0);

            Assert.Equal("o1", result.GetProperty("id").GetString());
            Assert.Equal("Patient/p1", result.GetProperty("subject").GetProperty("reference").GetString());
        }

        [Fact]
        public void GivenACopy_WhenRewritten_ThenLocalNonSharedReferencesAndOwnIdAreScaled()
        {
            JsonElement result = Rewrite(Observation, 3);

            string newId = IdScaler.ScaledId(3, "o1");
            Assert.Equal(newId, result.GetProperty("id").GetString());
            Assert.Equal(newId, result.GetProperty("identifier")[0].GetProperty("value").GetString());
            Assert.Equal("Patient/" + IdScaler.ScaledId(3, "p1"), result.GetProperty("subject").GetProperty("reference").GetString());
            Assert.Equal("Encounter/" + IdScaler.ScaledId(3, "e1") + "/_history/2", result.GetProperty("encounter").GetProperty("reference").GetString());
        }

        [Fact]
        public void GivenACopy_WhenRewritten_ThenSharedAndContainedReferencesAndOtherValuesAreKeptAndAbsoluteReferencesKeepTheirBase()
        {
            JsonElement result = Rewrite(Observation, 3);

            JsonElement performers = result.GetProperty("performer");
            Assert.Equal("Practitioner/dr", performers[0].GetProperty("reference").GetString());
            Assert.Equal("#c1", performers[1].GetProperty("reference").GetString());
            Assert.Equal("https://example.org/Patient/" + IdScaler.ScaledId(3, "p1"), performers[2].GetProperty("reference").GetString());
            Assert.Equal("say \"hi\" \u00e9", result.GetProperty("note")[0].GetProperty("text").GetString());
            Assert.Equal("p1", result.GetProperty("valueString").GetString());
        }

        [Fact]
        public void GivenDifferentCopies_WhenScaled_ThenIdsAreDistinctAndDeterministic()
        {
            Assert.NotEqual(IdScaler.ScaledId(1, "p1"), IdScaler.ScaledId(2, "p1"));
            Assert.NotEqual(IdScaler.ScaledId(1, "p1"), IdScaler.ScaledId(1, "p2"));
            Assert.Equal(IdScaler.ScaledId(7, "p1"), IdScaler.ScaledId(7, "p1"));
            Assert.Equal("p1", IdScaler.ScaledId(0, "p1"));
        }

        [Fact]
        public void GivenAResourceLine_WhenTypeAndIdAreRead_ThenOnlyRootPropertiesAreUsed()
        {
            bool found = JsonStringRewriter.TryGetTypeAndId(
                Encoding.UTF8.GetBytes("""{"contained":[{"resourceType":"Medication","id":"c1"}],"resourceType":"Observation","id":"o1"}"""),
                out string type,
                out string id);

            Assert.True(found);
            Assert.Equal("Observation", type);
            Assert.Equal("o1", id);
        }

        private static JsonElement Rewrite(string json, int copy)
        {
            byte[] input = Encoding.UTF8.GetBytes(json.ReplaceLineEndings(string.Empty));
            JsonStringRewriter.TryGetTypeAndId(input, out _, out string id);
            var scaler = new IdScaler();
            scaler.Begin(copy, id);
            var output = new ArrayBufferWriter<byte>();
            JsonStringRewriter.Rewrite(input, scaler, output);
            return JsonDocument.Parse(output.WrittenMemory).RootElement;
        }
    }
}
