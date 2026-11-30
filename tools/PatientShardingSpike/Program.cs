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
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Loading;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Partitioning;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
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

              normalize-synthea --input <loc> --output <loc> [--parallelism N]
                  Resolve Synthea conditional references, de-duplicate Medication, drop Provenance, one file per type.

              partition --input <loc> --output <loc> --shards N [--copies a-b] [--replicate-reference-types true|false]
                        [--max-file-mb 1024] [--parallelism N]
                  Scale the seed into copies a..b with unique ids, place every resource (ADR 2611) and write per-shard NDJSON,
                  shared reference types and routing rows. A copy range whose _manifests entry exists is skipped (resume).

              import --server <url> --data <loc> --target shard-NN|baseline [--mode InitialLoad|IncrementalLoad]
                     [--audience <aad resource>] [--no-wait] [--request-only <file>]
                  Build the $import request for a shard (its folder plus shared) or the baseline (everything) and run it.

              backfill --data <loc> --shards N --shard-connection "<template with {0} = shard number>"
                       [--catalog-connection <cs>] [--map-version 1] [--truncate] [--only-shard K]
                  Load ResourceLocator / CompartmentPointer into each shard and ShardMap / ShardMapVersion into the catalog.

              measure --connection <cs> [--patients N] [--target-gb 500]
                  Per-type rows and bytes (data and indexes) and the scale factor needed to reach the target size.

              place --input <file.ndjson> --shards N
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
                        };
                        await new Partitioner(FileStore.Open(options.Required("input")), FileStore.Open(options.Required("output")), partitionOptions, Console.Out).RunAsync(cts.Token);
                        break;

                    case "import":
                        await ImportAsync(options, cts.Token);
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

            var request = ImportRunner.BuildRequest(inputs, options.Get("mode") ?? "InitialLoad");
            Console.WriteLine($"{target}: {inputs.Count} files, {inputs.Sum(i => i.Length) / 1e9:F2} GB.");
            string requestOnly = options.Get("request-only");
            if (requestOnly != null)
            {
                await File.WriteAllTextAsync(requestOnly, request.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
                return;
            }

            await ImportRunner.RunAsync(new Uri(options.Required("server").TrimEnd('/') + "/"), request, options.Get("audience"), !options.Flag("no-wait"), Console.Out, cancellationToken);
        }

        private static async Task BackfillAsync(Options options, CancellationToken cancellationToken)
        {
            int shards = options.Int("shards", 2);
            var backfill = new RoutingBackfill(FileStore.Open(options.Required("data")), Console.Out);
            string catalog = options.Get("catalog-connection");
            if (catalog != null)
            {
                await backfill.LoadCatalogAsync(catalog, shards, options.Int("map-version", 1), cancellationToken);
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
            var placer = new ResourcePlacer(options.Bool("replicate-reference-types", true));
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
