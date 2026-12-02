// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Enrichment;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Partitioning;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Reporting;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Scaling;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Synthea;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike
{
    /// <summary>Command-line entry point. See README.md for the end-to-end procedure.</summary>
    internal static class Program
    {
        private const string Usage = """
            Fhir.PatientShardingSpike <command> [options]

            Locations are a local folder, azurite://container/prefix, or https://account.blob.core.windows.net/container/prefix.
            Default flow (ungrouped, customer-shaped): normalize-synthea -> enrich -> report -> shuffle -> import (sharded server and
            baseline) -> verify -> postload. Pre-partitioning (partition + per-shard import) is an optional optimization.

              normalize-synthea --input <loc> --output <loc> [--parallelism N]
                  Resolve Synthea conditional references, de-duplicate Medication, drop Provenance, one file per type.

              enrich --input <loc> --output <loc> [--profile stress|messy|moderate|moderate-messy|<file.json>] [--shards 10] [--copies N]
                     [--server-base-url <url>]
                  Add cross-patient structure (households, links, cohorts, multi-patient resources) and, for messy, resources
                  without a clear patient, chained links, absolute/contained/missing references; writes _postload (updates,
                  deletes, transaction bundles) and _enrichment/summary.json. --copies is the copy count shuffle will use.

              report --input <loc> [--output <loc>] [--shards 10] [--server-base-url <url>] [--sample-limit 2000] [--after-postload [--postload <loc,...>]]
                  Write _report/placement-report.json (patient-placed vs hashed vs replicated, pointers, per type, unanchored
                  and indirect resources) and _report/cross-patient-samples.json for the load harness. --after-postload
                  applies _postload updates and deletes first (deleted Patients are dropped from the samples) and writes
                  to _report-postload; the transaction bundles' resources get server ids, so they are not included.
                  --postload lists the batches applied, in order (default: the input's own _postload); transaction
                  PUTs that expected.json plans to succeed are applied as updates.

              shuffle --input <loc> --output <loc> [--copies a-b] [--files 16] [--patients-last] [--seed N] [--keep-non-ascii]
                  Interleave every type at random into mixed-*.ndjson (copies scaled like partition); --patients-last writes
                  Patients to late-patients-*.ndjson so they can be imported after the resources that reference them.
                  Non-ASCII characters are written as \uXXXX escapes (so $import's byte counting cannot drift) unless
                  --keep-non-ascii is set.

              partition --input <loc> --output <loc> --shards N [--copies a-b] [--replicate-reference-types true|false]
                        [--server-base-url <url>] [--routing-only] [--max-file-mb 1024] [--parallelism N]
                  Scale the seed into copies a..b with unique ids, place every resource (ADR 2611) and write per-shard NDJSON,
                  shared reference types and routing rows (--routing-only: routing rows and manifest only, for verify).
                  A copy range whose _manifests entry exists is skipped (resume).

              import --server <url> --data <loc> --target all|<prefix->|shard-NN|baseline [--mode InitialLoad|IncrementalLoad]
                     [--audience <aad resource>] [--no-wait] [--request-only <file>] [--input-source <uri>]
                  Build and run $import. all = every root-level file (types omitted for mixed files); a prefix such as mixed- or
                  late-patients- selects those files; shard-NN / baseline select partition output. The server deduplicates an
                  identical request onto its existing job group, even a failed one; to re-run a failed range, pass a new
                  --input-source (e.g. urn:retry:2), which only changes the job definition.

              postload --server <url> --data <enrich output> [--audience <aad resource>] [--parallelism 16] [--results <file.json>]
                  Apply _postload over REST after import: subject-changing updates (PUT), Patient deletes (DELETE), then
                  transaction bundles with urn:uuid and conditional references. Run against the sharded server and the baseline.
                  --results records each request (status, entry locations, x-ms-sharding-transaction-* headers, errors).

              postload-plan --data <enrich output> --output <loc> [--previous <loc,...>] [--shards 2] [--seed N] [--prefix p2]
                            [--updates 200] [--deletes 20] [--transactions 50] [--failing 5] [--subject-changes 5] [--cross-shard 10]
                  Plan a further postload batch on already-loaded data after the batches in --previous (default: --data):
                  subject-changing updates, Patient deletes and transaction bundles (urn:uuid chains, conditional references,
                  cross-shard and subject-changing PUTs, and --failing bundles that fail on a later entry with 412 or 404 on
                  the other shard). Avoids every resource, patient and identifier earlier batches touched. Writes _postload in
                  the layout postload reads, plus _postload/expected.json for verify.

              verify --data <partition output> [--shard-connection "<template with {0}>"] [--only-shard K] [--parallel 4] [--orphans]
                     [--baseline-connection <cs>]
                     [--postload-results <sharded.json,...> --postload-data <loc,...> [--baseline-postload-results <file,...>]
                      [--known-orphans Type/id,...] [--pointer-grace <seconds, default 3600>]]
                  Compare per-type counts, Resource.BucketId and an exact ResourceLocator / CompartmentPointer diff with what the
                  partitioner predicts. Run before applying _postload. With --postload-results, verify after postload instead:
                  the expected routing is adjusted for the recorded updates, deletes and transaction-created resources (read back
                  from the server), urn:uuid / conditional resolution is checked, and every locator and pointer must reach its
                  resource (orphan check). List several applied batches (comma-separated, in order) to verify them cumulatively;
                  a batch's _postload/expected.json (postload-plan) adds planned-failure checks. --known-orphans excludes already-
                  diagnosed rows from the diffs and the orphan count, and reports whether they are still present. After postload
                  only missing pointers fail; spare ones are listed as within or past --pointer-grace (by LastWriteDate); the
                  same applies before postload. --orphans (all shards) adds the set-based orphan check before postload too.

              backfill --data <loc> --shards N --shard-connection "<template with {0} = shard number>"
                       [--catalog-connection <cs>] [--truncate] [--only-shard K]
                  Local experiments only: load ResourceLocator / CompartmentPointer from partition output and seed the catalog
                  ShardMap (dbo.InitializeShardMap). The sharded server's $import writes these itself.

              measure --connection <cs> [--patients N] [--target-gb 500]
                  Per-type rows and bytes (data and indexes) and the scale factor needed to reach the target size.

              place --input <file.ndjson> --shards N [--server-base-url <url>]
                  Print the placement of every resource in a file (debugging).
            """;

        public static async Task<int> Main(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine(Usage);
                return args.Length == 0 ? 1 : 0;
            }

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            var options = Options.Parse(args.Skip(1));
            try
            {
                switch (args[0])
                {
                    case "normalize-synthea":
                        await new SyntheaNormalizer(FileStore.Open(options.Required("input")), FileStore.Open(options.Required("output")), Console.Out)
                            .RunAsync(options.Int("parallelism", Environment.ProcessorCount), cts.Token);
                        break;

                    case "partition":
                        (int first, int last) = ParseRange(options.Get("copies") ?? "0-0");
                        var partitionOptions = new PartitionOptions
                        {
                            ShardCount = options.Int("shards", 2),
                            FirstCopy = first,
                            LastCopy = last,
                            ReplicateReferenceTypes = options.Bool("replicate-reference-types", true),
                            MaxFileBytes = options.Int("max-file-mb", 1024) * 1024L * 1024L,
                            Parallelism = options.Int("parallelism", Environment.ProcessorCount),
                            ServerBaseUrl = options.Get("server-base-url"),
                            RoutingOnly = options.Flag("routing-only"),
                        };
                        await new Partitioner(FileStore.Open(options.Required("input")), FileStore.Open(options.Required("output")), partitionOptions, Console.Out).RunAsync(cts.Token);
                        break;

                    case "enrich":
                        var enricher = new CrossPatientEnricher(
                            FileStore.Open(options.Required("input")),
                            FileStore.Open(options.Required("output")),
                            EnrichmentProfile.Load(options.Get("profile") ?? "stress"),
                            new EnrichmentOptions { ShardCount = options.Int("shards", 10), Copies = options.Int("copies", 1), ServerBaseUrl = options.Get("server-base-url") },
                            Console.Out);
                        await enricher.RunAsync(cts.Token);
                        break;

                    case "report":
                        string reportInput = options.Required("input");
                        var reportOptions = new PlacementReportOptions
                        {
                            ShardCount = options.Int("shards", 10),
                            ServerBaseUrl = options.Get("server-base-url"),
                            SampleLimit = options.Int("sample-limit", 2000),
                            AfterPostload = options.Flag("after-postload"),
                            PostloadInputs = options.Get("postload") is string postloadList ? postloadList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(FileStore.Open).ToList() : [],
                            OutputFolder = options.Flag("after-postload") ? PlacementReport.PostloadOutputFolder : "_report",
                        };
                        await new PlacementReport(FileStore.Open(reportInput), FileStore.Open(options.Get("output") ?? reportInput), reportOptions, Console.Out).RunAsync(cts.Token);
                        break;

                    case "shuffle":
                        (int firstCopy, int lastCopy) = ParseRange(options.Get("copies") ?? "0-0");
                        var shuffleOptions = new ShuffleOptions
                        {
                            FirstCopy = firstCopy,
                            LastCopy = lastCopy,
                            Files = options.Int("files", 16),
                            PatientsLast = options.Flag("patients-last"),
                            Seed = options.Int("seed", 2611),
                            EscapeNonAscii = !options.Flag("keep-non-ascii"),
                        };
                        await new Shuffler(FileStore.Open(options.Required("input")), FileStore.Open(options.Required("output")), shuffleOptions, Console.Out).RunAsync(cts.Token);
                        break;

                    case "verify":
                        return await VerifyAsync(options, cts.Token);

                    case "import":
                        await ImportAsync(options, cts.Token);
                        break;

                    case "postload":
                        var postload = new PostloadRunner(
                            FileStore.Open(options.Required("data")),
                            new Uri(options.Required("server")),
                            options.Get("audience"),
                            options.Int("parallelism", 16),
                            Console.Out);
                        await postload.RunAsync(cts.Token);
                        if (options.Get("results") is string resultsPath)
                        {
                            await postload.WriteResultsAsync(resultsPath, cts.Token);
                        }

                        return postload.Failed == 0 ? 0 : 3;

                    case "postload-plan":
                        IFileStore planData = FileStore.Open(options.Required("data"));
                        var planner = new PostloadPlanner(
                            planData,
                            options.Get("previous") is string previous ? previous.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(FileStore.Open).ToList() : [planData],
                            FileStore.Open(options.Required("output")),
                            new PostloadPlanOptions
                            {
                                ShardCount = options.Int("shards", 2),
                                Seed = options.Int("seed", 2612),
                                Prefix = options.Get("prefix") ?? "p2",
                                Updates = options.Int("updates", 200),
                                Deletes = options.Int("deletes", 20),
                                Transactions = options.Int("transactions", 50),
                                Failing = options.Int("failing", 5),
                                SubjectChanges = options.Int("subject-changes", 5),
                                CrossShardExisting = options.Int("cross-shard", 10),
                            },
                            Console.Out);
                        await planner.RunAsync(cts.Token);
                        break;

                    case "backfill":
                        await BackfillAsync(options, cts.Token);
                        break;

                    case "measure":
                        await MeasureAsync(options, cts.Token);
                        break;

                    case "place":
                        await PlaceAsync(options, cts.Token);
                        break;

                    default:
                        Console.Error.WriteLine($"Unknown command '{args[0]}'.");
                        Console.WriteLine(Usage);
                        return 1;
                }

                return 0;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
        }

        internal static (int First, int Last) ParseRange(string value)
        {
            string[] parts = value.Split('-');
            int first = int.Parse(parts[0], CultureInfo.InvariantCulture);
            int last = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : first;
            return (first, last);
        }

        private static async Task ImportAsync(Options options, CancellationToken cancellationToken)
        {
            string target = options.Required("target");
            IReadOnlyList<ImportInput> inputs = await ImportRunner.ListInputsAsync(FileStore.Open(options.Required("data")), target, cancellationToken);
            if (inputs.Count == 0)
            {
                throw new InvalidOperationException($"No inputs found for {target}.");
            }

            var request = ImportRunner.BuildRequest(inputs, options.Get("mode") ?? "InitialLoad", options.Get("input-source"));
            Console.WriteLine($"{target}: {inputs.Count} files, {inputs.Sum(i => i.Length) / 1e9:F2} GB.");
            string requestOnly = options.Get("request-only");
            if (requestOnly != null)
            {
                await File.WriteAllTextAsync(requestOnly, request.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
                return;
            }

            await ImportRunner.RunAsync(new Uri(options.Required("server").TrimEnd('/') + "/"), request, options.Get("audience"), !options.Flag("no-wait"), Console.Out, cancellationToken);
        }

        private static async Task<int> VerifyAsync(Options options, CancellationToken cancellationToken)
        {
            if (options.Get("postload-results") is string postloadResults)
            {
                static string[] List(string value) => value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
                string[] data = List(options.Required("postload-data"));
                string[] sharded = List(postloadResults);
                string[] baselineResults = List(options.Get("baseline-postload-results"));
                if (data.Length != sharded.Length || (baselineResults.Length != 0 && baselineResults.Length != sharded.Length))
                {
                    throw new ArgumentException("--postload-data, --postload-results and --baseline-postload-results must list the same number of batches, in order.");
                }

                var stages = new List<PostloadStage>();
                for (int i = 0; i < data.Length; i++)
                {
                    stages.Add(new PostloadStage(
                        data.Length == 1 ? "postload" : $"postload{i + 1}",
                        FileStore.Open(data[i]),
                        await PostloadResults.ReadAsync(sharded[i], cancellationToken),
                        baselineResults.Length == 0 ? null : await PostloadResults.ReadAsync(baselineResults[i], cancellationToken)));
                }

                using var postloadVerifier = new PostloadVerifier(FileStore.Open(options.Required("data")), stages, List(options.Get("known-orphans")), Console.Out)
                {
                    PointerGrace = TimeSpan.FromSeconds(options.Int("pointer-grace", 3600)),
                };
                return await postloadVerifier.RunAsync(options.Get("shard-connection"), options.Get("baseline-connection"), cancellationToken) == 0 ? 0 : 3;
            }

            var verifier = new ShardVerifier(FileStore.Open(options.Required("data")), Console.Out)
            {
                PointerGrace = TimeSpan.FromSeconds(options.Int("pointer-grace", 3600)),
            };
            IReadOnlyList<PartitionManifest> manifests = await verifier.ReadManifestsAsync(cancellationToken);
            int problems = 0;
            string template = options.Get("shard-connection");
            int only = options.Int("only-shard", -1);
            if (template != null)
            {
                int[] shards = Enumerable.Range(0, manifests[0].ShardCount).Where(s => only < 0 || only == s).ToArray();
                var results = new VerifyResult[shards.Length];
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, shards.Length),
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Int("parallel", 4)), CancellationToken = cancellationToken },
                    async (i, ct) => results[i] = await verifier.VerifyShardAsync(RoutingBackfill.ShardConnectionString(template, shards[i]), shards[i], manifests, ct));
                foreach (VerifyResult result in results)
                {
                    verifier.Print(result);
                    problems += result.Problems;
                }

                if (options.Flag("orphans") && only < 0)
                {
                    Console.WriteLine("Orphan check (every locator and pointer must reach a current resource on its bucket's shard):");
                    var checker = new OrphanChecker(template, manifests[0].ShardCount, Console.Out) { Parallelism = Math.Max(1, options.Int("parallel", 4)) };
                    foreach (OrphanTableResult table in await checker.RunAsync(cancellationToken))
                    {
                        int orphans = table.Orphans.Count();
                        int elsewhere = table.Elsewhere.Count();
                        Console.WriteLine($"  {table.Table}: {table.Rows:N0} rows, {orphans} orphaned (resource on no shard), {elsewhere} pointing at the wrong shard, {table.DeletedTargets:N0} whose resource's current version is deleted{(table.Unreached > table.Candidates.Count ? $"; only {table.Candidates.Count:N0} of {table.Unreached:N0} unreached rows classified" : string.Empty)}.");
                        foreach (OrphanCandidate c in table.Candidates.Take(50))
                        {
                            Console.WriteLine($"    {c.Type}/{c.Id} bucket {c.Bucket} (row on shard {c.RowShard}{(c.PatientId == null ? string.Empty : ", patient " + c.PatientId)}): {(c.FoundOn.Count == 0 ? "on no shard" : "found on shard(s) " + string.Join(",", c.FoundOn))}");
                        }

                        problems += table.Unreached > 0 ? 1 : 0;
                    }
                }
            }

            string baseline = options.Get("baseline-connection");
            if (baseline != null)
            {
                VerifyResult result = await ShardVerifier.VerifyBaselineAsync(baseline, manifests, cancellationToken);
                verifier.Print(result);
                problems += result.Problems;
            }

            if (template == null && baseline == null)
            {
                throw new ArgumentException("Pass --shard-connection and/or --baseline-connection.");
            }

            return problems == 0 ? 0 : 3;
        }

        private static async Task BackfillAsync(Options options, CancellationToken cancellationToken)
        {
            int shards = options.Int("shards", 2);
            var backfill = new RoutingBackfill(FileStore.Open(options.Required("data")), Console.Out);
            string catalog = options.Get("catalog-connection");
            if (catalog != null)
            {
                await backfill.LoadCatalogAsync(catalog, shards, cancellationToken);
            }

            string template = options.Required("shard-connection");
            int only = options.Int("only-shard", -1);
            for (int shard = 0; shard < shards; shard++)
            {
                if (only < 0 || only == shard)
                {
                    await backfill.LoadShardAsync(RoutingBackfill.ShardConnectionString(template, shard), shard, options.Flag("truncate"), cancellationToken);
                }
            }
        }

        private static async Task MeasureAsync(Options options, CancellationToken cancellationToken)
        {
            string connection = options.Required("connection");
            var byType = await StorageMeasurement.ByTypeAsync(connection, cancellationToken);
            var byTable = await StorageMeasurement.ByTableAsync(connection, cancellationToken);

            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{"ResourceType",-26} {"Resources",12} {"ResourceMB",11} {"SearchMB",10} {"IndexMB",10} {"Bytes/res",10}"));
            foreach (var type in byType.GroupBy(t => t.ResourceType).OrderByDescending(g => g.Sum(t => t.DataBytes + t.IndexBytes)))
            {
                long resources = type.Where(t => t.Table == "Resource").Sum(t => t.Rows);
                long resourceBytes = type.Where(t => t.Table == "Resource").Sum(t => t.DataBytes);
                long searchBytes = type.Where(t => t.Table != "Resource").Sum(t => t.DataBytes);
                long indexBytes = type.Sum(t => t.IndexBytes);
                long total = resourceBytes + searchBytes + indexBytes;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{type.Key,-26} {resources,12:N0} {resourceBytes / 1e6,11:F1} {searchBytes / 1e6,10:F1} {indexBytes / 1e6,10:F1} {(resources == 0 ? 0 : total / resources),10:N0}"));
            }

            long typed = byType.Sum(t => t.DataBytes + t.IndexBytes);
            long all = byTable.Sum(t => t.DataBytes + t.IndexBytes);
            long allResources = byType.Where(t => t.Table == "Resource").Sum(t => t.Rows);
            Console.WriteLine();
            Console.WriteLine($"Resources: {allResources:N0}; per-type tables {typed / 1e9:F3} GB; all tables {all / 1e9:F3} GB; {(allResources == 0 ? 0 : all / allResources):N0} bytes/resource.");
            Console.WriteLine("Largest tables:");
            foreach (var table in byTable.Take(15))
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {table.Table,-40} {table.Rows,14:N0} rows {(table.DataBytes + table.IndexBytes) / 1e6,10:F1} MB"));
            }

            int patients = options.Int("patients", 0);
            double targetGb = options.Double("target-gb", 500);
            if (allResources > 0)
            {
                double scale = targetGb * 1e9 / all;
                Console.WriteLine();
                Console.WriteLine($"To reach {targetGb:N0} GB: x{scale:N1} => {allResources * scale:N0} resources" + (patients > 0 ? $", {patients * scale:N0} patients ({all / (double)patients / 1e6:F2} MB/patient)." : "."));
            }
        }

        private static async Task PlaceAsync(Options options, CancellationToken cancellationToken)
        {
            int shards = options.Int("shards", 2);
            var placer = new ResourcePlacer(options.Bool("replicate-reference-types", true), options.Get("server-base-url"));
            await foreach (string line in File.ReadLinesAsync(options.Required("input"), cancellationToken))
            {
                if (line.Length == 0)
                {
                    continue;
                }

                using JsonDocument document = JsonDocument.Parse(line);
                ResourcePlacement p = placer.Place(document.RootElement);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{p.ResourceType}/{p.ResourceId}\t{p.Reason}\tbucket={p.HomeBucket}\tshard={PlacementHash.ShardForBucket(p.HomeBucket, shards)}\tprimary={p.PrimaryPatientId}\tpatients={string.Join(',', p.CompartmentPatientIds)}"));
            }
        }

        /// <summary>Minimal <c>--name value</c> / <c>--flag</c> parser.</summary>
        internal sealed class Options
        {
            private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

            public static Options Parse(IEnumerable<string> args)
            {
                var options = new Options();
                string pending = null;
                foreach (string arg in args)
                {
                    if (arg.StartsWith("--", StringComparison.Ordinal))
                    {
                        if (pending != null)
                        {
                            options._values[pending] = "true";
                        }

                        pending = arg[2..];
                    }
                    else if (pending != null)
                    {
                        options._values[pending] = arg;
                        pending = null;
                    }
                    else
                    {
                        throw new ArgumentException($"Unexpected argument '{arg}'.");
                    }
                }

                if (pending != null)
                {
                    options._values[pending] = "true";
                }

                return options;
            }

            public string Get(string name) => _values.GetValueOrDefault(name);

            public string Required(string name) => Get(name) ?? throw new ArgumentException($"--{name} is required.");

            public int Int(string name, int defaultValue) => Get(name) is string v ? int.Parse(v, CultureInfo.InvariantCulture) : defaultValue;

            public double Double(string name, double defaultValue) => Get(name) is string v ? double.Parse(v, CultureInfo.InvariantCulture) : defaultValue;

            public bool Bool(string name, bool defaultValue) => Get(name) is string v ? bool.Parse(v) : defaultValue;

            public bool Flag(string name) => Bool(name, false);
        }
    }
}
