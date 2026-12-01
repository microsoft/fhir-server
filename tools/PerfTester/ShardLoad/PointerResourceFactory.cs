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
    /// Builds resources that reference several patients. The first patient is always the home patient under the placement contract
    /// (see <see cref="CompartmentRules"/>), so a resource's home shard never changes when its other patients do.
    /// </summary>
    internal static class PointerResourceFactory
    {
        public static readonly IReadOnlyList<string> SupportedTypes = new[] { "Coverage", "Group", "Appointment", "CareTeam", "Communication" };

        private static readonly string[] Relationships = { "self", "spouse", "child", "parent", "other" };

        public static bool IsSupported(string resourceType) => SupportedTypes.Contains(resourceType, StringComparer.Ordinal);

        /// <summary>
        /// Builds a tagged resource of <paramref name="resourceType"/> referencing <paramref name="patientIds"/>; index 0 is the home patient.
        /// </summary>
        public static JsonObject Build(string resourceType, string id, IReadOnlyList<string> patientIds, Random random)
        {
            ArgumentNullException.ThrowIfNull(patientIds);
            ArgumentNullException.ThrowIfNull(random);
            if (patientIds.Count == 0)
            {
                throw new ArgumentException("At least one patient is required.", nameof(patientIds));
            }

            var resource = new JsonObject { ["resourceType"] = resourceType };
            if (id != null)
            {
                resource["id"] = id;
            }

            resource["meta"] = Tag();
            var others = patientIds.Skip(1).ToList();
            switch (resourceType)
            {
                case "Coverage":
                    // Home is the beneficiary. The subscriber and payor carry the other patients.
                    resource["status"] = "active";
                    resource["subscriber"] = Ref(others.Count > 0 ? others[0] : patientIds[0]);
                    resource["beneficiary"] = Ref(patientIds[0]);
                    resource["relationship"] = Coding("http://terminology.hl7.org/CodeSystem/subscriber-relationship", others.Count > 0 ? Relationships[1 + random.Next(Relationships.Length - 1)] : "self");
                    var payor = new JsonArray(new JsonObject { ["display"] = "Shard load payer" });
                    foreach (var other in others.Skip(1))
                    {
                        payor.Add(Ref(other));
                    }

                    resource["payor"] = payor;
                    break;

                case "Group":
                    resource["type"] = "person";
                    resource["actual"] = true;
                    resource["quantity"] = patientIds.Count;
                    resource["member"] = new JsonArray(patientIds.Select(p => (JsonNode)new JsonObject { ["entity"] = Ref(p) }).ToArray());
                    break;

                case "Appointment":
                {
                    var start = DateTimeOffset.UtcNow.Date.AddDays(1 + random.Next(60)).AddHours(8 + random.Next(9));
                    resource["status"] = "booked";
                    resource["start"] = start.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                    resource["end"] = start.AddMinutes(30).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                    resource["participant"] = new JsonArray(patientIds.Select(p => (JsonNode)new JsonObject { ["actor"] = Ref(p), ["status"] = "accepted" }).ToArray());
                    break;
                }

                case "CareTeam":
                    resource["status"] = "active";
                    resource["subject"] = Ref(patientIds[0]);
                    resource["participant"] = new JsonArray(others.Select(p => (JsonNode)new JsonObject { ["member"] = Ref(p) }).ToArray());
                    break;

                case "Communication":
                    resource["status"] = "completed";
                    resource["subject"] = Ref(patientIds[0]);
                    resource["recipient"] = new JsonArray(others.Select(p => (JsonNode)Ref(p)).ToArray());
                    resource["payload"] = new JsonArray(new JsonObject { ["contentString"] = "Shard load message" });
                    break;

                default:
                    throw new InvalidOperationException($"Unsupported multi-patient resource type '{resourceType}'. Supported: {string.Join(", ", SupportedTypes)}.");
            }

            return resource;
        }

        /// <summary>
        /// Builds a transaction that creates a household: a PUT per new Patient and a Coverage per member whose subscriber is member 0.
        /// </summary>
        public static GeneratedBundle BuildHousehold(Random random, int members, int shardCount)
        {
            ArgumentNullException.ThrowIfNull(random);
            ArgumentOutOfRangeException.ThrowIfLessThan(members, 1);
            var ids = Enumerable.Range(0, members).Select(_ => "shard-load-hh-" + NewGuid(random).ToString("N", CultureInfo.InvariantCulture)).ToList();
            var family = "Household" + random.Next(1_000_000).ToString(CultureInfo.InvariantCulture);
            var entries = new JsonArray();
            for (int i = 0; i < members; i++)
            {
                var patient = new JsonObject
                {
                    ["resourceType"] = "Patient",
                    ["id"] = ids[i],
                    ["meta"] = Tag(),
                    ["identifier"] = new JsonArray(new JsonObject { ["system"] = ObservationFactory.TagSystem + "/household", ["value"] = ids[i] }),
                    ["name"] = new JsonArray(new JsonObject { ["family"] = family, ["given"] = new JsonArray("Member" + i.ToString(CultureInfo.InvariantCulture)) }),
                    ["gender"] = random.Next(2) == 0 ? "female" : "male",
                    ["birthDate"] = new DateTime(1940 + random.Next(80), 1 + random.Next(12), 1 + random.Next(28), 0, 0, 0, DateTimeKind.Utc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                };
                entries.Add(new JsonObject
                {
                    ["resource"] = patient,
                    ["request"] = new JsonObject { ["method"] = "PUT", ["url"] = "Patient/" + ids[i] },
                });
            }

            for (int i = 0; i < members; i++)
            {
                var coverage = Build("Coverage", null, new[] { ids[i] }, random);
                coverage["subscriber"] = Ref(ids[0]);
                coverage["relationship"] = Coding("http://terminology.hl7.org/CodeSystem/subscriber-relationship", i == 0 ? "self" : Relationships[1 + random.Next(Relationships.Length - 1)]);
                entries.Add(new JsonObject
                {
                    ["fullUrl"] = "urn:uuid:" + NewGuid(random).ToString("D", CultureInfo.InvariantCulture),
                    ["resource"] = coverage,
                    ["request"] = new JsonObject { ["method"] = "POST", ["url"] = "Coverage" },
                });
            }

            var shards = ids.Select(id => ShardPlacement.GetShard(id, shardCount)).Distinct().OrderBy(s => s).ToList();
            return new GeneratedBundle
            {
                Json = new JsonObject { ["resourceType"] = "Bundle", ["type"] = "transaction", ["entry"] = entries }.ToJsonString(),
                IsCrossShard = shards.Count > 1,
                PatientIds = ids,
                Shards = shards,
                EntryCount = entries.Count,
            };
        }

        internal static Guid NewGuid(Random random)
        {
            Span<byte> bytes = stackalloc byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }

        private static JsonObject Ref(string patientId) => new() { ["reference"] = "Patient/" + patientId };

        private static JsonObject Tag() => new() { ["tag"] = new JsonArray(new JsonObject { ["system"] = ObservationFactory.TagSystem, ["code"] = ObservationFactory.TagCode }) };

        private static JsonObject Coding(string system, string code) => new() { ["coding"] = new JsonArray(new JsonObject { ["system"] = system, ["code"] = code }) };
    }
}
