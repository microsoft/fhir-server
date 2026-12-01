// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------
using Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad;
using Xunit;

#pragma warning disable CA5394 // Test randomness.

namespace Microsoft.Health.Internal.Fhir.PerfTester.UnitTests
{
    public class RequestFactoryTests
    {
        [Fact]
        public void GivenATemplate_WhenExpanded_ThenSampledValuesAreSubstitutedAndEscaped()
        {
            var patient = new SamplePatient
            {
                Id = "p1",
                Identifiers = { "urn:sys|a b" },
                Observations = { new SampleObservation { Id = "o1", Code = "http://loinc.org|1-2", Date = new DateTimeOffset(2024, 5, 1, 12, 0, 0, TimeSpan.Zero) } },
            };
            var factory = new RequestFactory(new SamplePools(new SampleSet { Patients = { patient } }, 10), new TransactionConfig(), 0);
            var entry = new MixEntry
            {
                Name = "Q",
                Query = "Observation?subject=Patient/{patientId}&identifier={identifier}&code={code}&system={codeSystem}&value={codeValue}&_id={observationId}&date=ge{dateFrom}&date=le{dateTo}",
                DateWindowHours = 2,
            };

            string url = factory.Expand(entry, new Random(1));

            Assert.Equal(
                "Observation?subject=Patient/p1&identifier=urn%3Asys%7Ca%20b&code=http%3A%2F%2Floinc.org%7C1-2&system=http%3A%2F%2Floinc.org&value=1-2&_id=o1&date=ge2024-05-01T11%3A00%3A00Z&date=le2024-05-01T13%3A00%3A00Z",
                url);
        }

        [Fact]
        public void GivenAnUnknownPlaceholder_WhenRequirementsAreRead_ThenItThrows()
        {
            Assert.Throws<InvalidOperationException>(() => RequestFactory.GetRequirements("Patient?name={name}"));
        }

        [Fact]
        public void GivenATemplate_WhenRequirementsAreRead_ThenOnlyPatientsThatCanSupplyThemAreUsed()
        {
            var withDate = new SamplePatient { Id = "dated", Observations = { new SampleObservation { Id = "o", Code = "c", Date = DateTimeOffset.UtcNow } } };
            var withoutDate = new SamplePatient { Id = "undated", Observations = { new SampleObservation { Id = "o2", Code = "c" } } };
            var factory = new RequestFactory(new SamplePools(new SampleSet { Patients = { withDate, withoutDate } }, 10), new TransactionConfig(), 0);
            var entry = new MixEntry { Name = "Q", Query = "Observation?subject={patientId}&date={date}" };
            var random = new Random(2);

            Assert.Equal(SampleRequirements.Date, RequestFactory.GetRequirements(entry.Query));
            for (int i = 0; i < 50; i++)
            {
                Assert.StartsWith("Observation?subject=dated&", factory.Expand(entry, random), StringComparison.Ordinal);
            }
        }

        [Theory]
        [InlineData(0.0, RequestFactory.SameShardSuffix)]
        [InlineData(1.0, RequestFactory.CrossShardSuffix)]
        public void GivenATransactionEntry_WhenCreated_ThenTheCallTypeNamesTheBundleKind(double fraction, string suffix)
        {
            var factory = new RequestFactory(TestSamples.Pools(), new TransactionConfig(), fraction);

            var request = factory.Create(new MixEntry { Name = "Transaction", Category = "Bundle", Kind = CallKind.Transaction, Weight = 1 }, new Random(3));

            Assert.Equal("Transaction" + suffix, request.CallType);
            Assert.True(request.IsTransaction);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(string.Empty, request.RelativeUrl);
            if (fraction == 0)
            {
                Assert.Equal(1, request.IntendedShards);
            }
            else
            {
                Assert.InRange(request.IntendedShards.Value, 2, 3);
            }
        }

        [Fact]
        public void GivenAnUpdateEntry_WhenCreated_ThenItPutsASampledObservationForItsOwnSubject()
        {
            var factory = new RequestFactory(TestSamples.Pools(patients: 5), new TransactionConfig(), 0);

            var request = factory.Create(new MixEntry { Name = "Update", Kind = CallKind.Update, Weight = 1 }, new Random(4));

            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Matches(@"^Observation/obs-(\d+)-\d+$", request.RelativeUrl);
            string patientNumber = System.Text.RegularExpressions.Regex.Match(request.RelativeUrl, @"obs-(\d+)-").Groups[1].Value;
            Assert.Contains($"\"reference\":\"Patient/patient-{patientNumber}\"", request.Body, StringComparison.Ordinal);
            Assert.Contains("\"id\":\"" + request.RelativeUrl["Observation/".Length..] + "\"", request.Body, StringComparison.Ordinal);
        }
    }
}
