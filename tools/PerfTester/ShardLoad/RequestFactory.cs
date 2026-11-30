// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Text.RegularExpressions;

#pragma warning disable CA5394 // Load generation does not need cryptographic randomness.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Turns a mix entry into a concrete request, filling placeholders from sampled values.
    /// </summary>
    internal sealed partial class RequestFactory
    {
        public const string SameShardSuffix = ".SameShard";
        public const string CrossShardSuffix = ".CrossShard";

        private static readonly Dictionary<string, SampleRequirements> Placeholders = new(StringComparer.Ordinal)
        {
            ["patientId"] = SampleRequirements.None,
            ["identifier"] = SampleRequirements.Identifier,
            ["code"] = SampleRequirements.Code,
            ["codeSystem"] = SampleRequirements.Code,
            ["codeValue"] = SampleRequirements.Code,
            ["observationId"] = SampleRequirements.ObservationId,
            ["date"] = SampleRequirements.Date,
            ["dateFrom"] = SampleRequirements.Date,
            ["dateTo"] = SampleRequirements.Date,
        };

        private readonly SamplePools _pools;
        private readonly TransactionBundleGenerator _bundles;
        private readonly double _crossShardFraction;

        public RequestFactory(SamplePools pools, TransactionConfig transactions, double crossShardFraction)
        {
            _pools = pools ?? throw new ArgumentNullException(nameof(pools));
            _bundles = new TransactionBundleGenerator(pools, transactions);
            _crossShardFraction = crossShardFraction;
        }

        /// <summary>
        /// Returns what a query template needs from the samples; throws on unknown placeholders.
        /// </summary>
        public static SampleRequirements GetRequirements(string template)
        {
            var requirements = SampleRequirements.None;
            foreach (Match match in PlaceholderRegex().Matches(template ?? string.Empty))
            {
                if (!Placeholders.TryGetValue(match.Groups[1].Value, out var requirement))
                {
                    throw new InvalidOperationException($"Unknown placeholder '{match.Value}' in '{template}'. Known: {string.Join(", ", Placeholders.Keys)}.");
                }

                requirements |= requirement;
            }

            return requirements;
        }

        public GeneratedRequest Create(MixEntry entry, Random random)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ArgumentNullException.ThrowIfNull(random);
            switch (entry.Kind)
            {
                case CallKind.Get:
                    return new GeneratedRequest { CallType = entry.Name, Category = entry.Category, Method = HttpMethod.Get, RelativeUrl = Expand(entry, random) };

                case CallKind.Create:
                {
                    var patient = PickPatient(SampleRequirements.None, random);
                    var body = ObservationFactory.Build(random, null, patient.Id, ObservationFactory.PickCode(random, patient));
                    return new GeneratedRequest { CallType = entry.Name, Category = entry.Category, Method = HttpMethod.Post, RelativeUrl = "Observation", Body = body.ToJsonString() };
                }

                case CallKind.Update:
                {
                    var patient = PickPatient(SampleRequirements.ObservationId, random);
                    var observation = PickObservation(patient, SampleRequirements.ObservationId, random);
                    var body = ObservationFactory.Build(random, observation.Id, patient.Id, observation.Code ?? ObservationFactory.PickCode(random, patient));
                    return new GeneratedRequest { CallType = entry.Name, Category = entry.Category, Method = HttpMethod.Put, RelativeUrl = "Observation/" + Uri.EscapeDataString(observation.Id), Body = body.ToJsonString() };
                }

                case CallKind.Transaction:
                {
                    var bundle = _bundles.Generate(random, _crossShardFraction);
                    return new GeneratedRequest
                    {
                        CallType = entry.Name + (bundle.IsCrossShard ? CrossShardSuffix : SameShardSuffix),
                        Category = entry.Category,
                        Method = HttpMethod.Post,
                        RelativeUrl = string.Empty,
                        Body = bundle.Json,
                        IsTransaction = true,
                        IntendedShards = bundle.Shards.Count,
                    };
                }

                default:
                    throw new InvalidOperationException($"Unsupported call kind {entry.Kind}.");
            }
        }

        public string Expand(MixEntry entry, Random random)
        {
            ArgumentNullException.ThrowIfNull(entry);
            var requirements = GetRequirements(entry.Query);
            var patient = PickPatient(requirements, random);
            var observationRequirements = requirements & ~SampleRequirements.Identifier;
            var observation = observationRequirements == SampleRequirements.None ? null : PickObservation(patient, observationRequirements, random);

            return PlaceholderRegex().Replace(entry.Query, match =>
            {
                string value = match.Groups[1].Value switch
                {
                    "patientId" => patient.Id,
                    "identifier" => patient.Identifiers[random.Next(patient.Identifiers.Count)],
                    "code" => observation.Code,
                    "codeSystem" => SplitCode(observation.Code).System,
                    "codeValue" => SplitCode(observation.Code).Code,
                    "observationId" => observation.Id,
                    "date" => FormatDate(observation.Date.Value),
                    "dateFrom" => FormatDate(observation.Date.Value.AddHours(-entry.DateWindowHours / 2)),
                    "dateTo" => FormatDate(observation.Date.Value.AddHours(entry.DateWindowHours / 2)),
                    _ => throw new InvalidOperationException($"Unknown placeholder '{match.Value}'."),
                };

                return Uri.EscapeDataString(value ?? string.Empty);
            });
        }

        internal static string FormatDate(DateTimeOffset value)
        {
            return value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }

        private static (string System, string Code) SplitCode(string token)
        {
            int separator = token.IndexOf('|', StringComparison.Ordinal);
            return separator < 0 ? (string.Empty, token) : (token[..separator], token[(separator + 1)..]);
        }

        private static SampleObservation PickObservation(SamplePatient patient, SampleRequirements requirements, Random random)
        {
            var candidates = patient.Observations.Where(o => SamplePools.Satisfies(o, requirements)).ToList();
            return candidates[random.Next(candidates.Count)];
        }

        private SamplePatient PickPatient(SampleRequirements requirements, Random random)
        {
            var pool = _pools.Get(requirements);
            if (pool.Count == 0)
            {
                throw new InvalidOperationException($"No sampled patient provides {requirements}. Re-run shard-sample with more patients or observations.");
            }

            return pool[random.Next(pool.Count)];
        }

        [GeneratedRegex(@"\{(\w+)\}", RegexOptions.CultureInvariant)]
        private static partial Regex PlaceholderRegex();
    }
}
