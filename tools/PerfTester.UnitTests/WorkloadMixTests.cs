// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------
using Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad;
using Xunit;

#pragma warning disable CA5394 // Test randomness.

namespace Microsoft.Health.Internal.Fhir.PerfTester.UnitTests
{
    public class WorkloadMixTests
    {
        [Fact]
        public void GivenWeightedEntries_WhenPicked_ThenFrequenciesFollowTheWeightsAndZeroWeightIsNeverPicked()
        {
            var mix = new WorkloadMix(new[]
            {
                Get("A", 1),
                Get("B", 3),
                Get("Zero", 0),
                Get("C", 6),
            });
            var random = new Random(42);
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            const int picks = 100000;

            for (int i = 0; i < picks; i++)
            {
                string name = mix.Pick(random).Name;
                counts[name] = counts.GetValueOrDefault(name) + 1;
            }

            Assert.False(counts.ContainsKey("Zero"));
            Assert.InRange(counts["A"] / (double)picks, 0.09, 0.11);
            Assert.InRange(counts["B"] / (double)picks, 0.28, 0.32);
            Assert.InRange(counts["C"] / (double)picks, 0.58, 0.62);
            Assert.Equal(3, mix.Entries.Count);
        }

        [Theory]
        [InlineData("empty")]
        [InlineData("all zero")]
        [InlineData("negative")]
        [InlineData("NaN")]
        [InlineData("duplicate names")]
        [InlineData("get without query")]
        [InlineData("unknown placeholder")]
        [InlineData("non-positive date window")]
        public void GivenAnInvalidMix_WhenValidated_ThenItThrows(string invalidMix)
        {
            MixEntry[] entries = invalidMix switch
            {
                "empty" => Array.Empty<MixEntry>(),
                "all zero" => new[] { Get("A", 0) },
                "negative" => new[] { Get("A", 1), Get("B", -1) },
                "NaN" => new[] { Get("A", double.NaN) },
                "duplicate names" => new[] { Get("A", 1), Get("a", 1) },
                "get without query" => new[] { new MixEntry { Name = "A", Weight = 1, Kind = CallKind.Get } },
                "unknown placeholder" => new[] { new MixEntry { Name = "A", Weight = 1, Query = "Patient?name={name}" } },
                _ => new[] { new MixEntry { Name = "A", Weight = 1, Query = "Patient", DateWindowHours = 0 } },
            };

            Assert.Throws<InvalidOperationException>(() => new WorkloadMix(entries));
        }

        private static MixEntry Get(string name, double weight)
        {
            return new MixEntry { Name = name, Category = "Test", Kind = CallKind.Get, Weight = weight, Query = "Patient/{patientId}" };
        }
    }
}
