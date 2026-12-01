// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Text.Json.Nodes;

#pragma warning disable CA5394 // Load generation does not need cryptographic randomness.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Builds synthetic Observations for writes. Updates keep the sampled subject and code, so they never change a resource's home shard.
    /// </summary>
    internal static class ObservationFactory
    {
        public const string DefaultCode = "http://loinc.org|8867-4";
        public const string TagSystem = "https://github.com/microsoft/fhir-server/tools/PerfTester";
        public const string TagCode = "shard-load";

        public static string PickCode(Random random, SamplePatient patient)
        {
            ArgumentNullException.ThrowIfNull(random);
            var coded = patient?.Observations?.Where(o => !string.IsNullOrEmpty(o.Code)).ToList();
            return coded == null || coded.Count == 0 ? DefaultCode : coded[random.Next(coded.Count)].Code;
        }

        public static JsonObject Build(Random random, string id, string patientId, string codeToken)
        {
            ArgumentNullException.ThrowIfNull(random);
            ArgumentException.ThrowIfNullOrEmpty(patientId);
            codeToken = string.IsNullOrEmpty(codeToken) ? DefaultCode : codeToken;
            var coding = new JsonObject();
            int separator = codeToken.IndexOf('|', StringComparison.Ordinal);
            if (separator > 0)
            {
                coding["system"] = codeToken[..separator];
            }

            coding["code"] = separator >= 0 ? codeToken[(separator + 1)..] : codeToken;

            var observation = new JsonObject { ["resourceType"] = "Observation" };
            if (id != null)
            {
                observation["id"] = id;
            }

            observation["meta"] = new JsonObject { ["tag"] = new JsonArray(new JsonObject { ["system"] = TagSystem, ["code"] = TagCode }) };
            observation["status"] = "final";
            observation["code"] = new JsonObject { ["coding"] = new JsonArray(coding) };
            observation["subject"] = new JsonObject { ["reference"] = "Patient/" + patientId };
            observation["effectiveDateTime"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            observation["valueQuantity"] = new JsonObject { ["value"] = Math.Round(40 + (random.NextDouble() * 100), 1), ["unit"] = "1" };
            return observation;
        }
    }
}
