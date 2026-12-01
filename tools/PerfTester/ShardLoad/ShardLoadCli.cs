// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Text.Json;

#pragma warning disable CA1303 // Console output is not localized.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Command line entry point for the sharding load harness: shard-sample, shard-sweep, shard-compare and shard-diff.
    /// </summary>
    internal static class ShardLoadCli
    {
        private const string Usage = """
            Sharding load harness. Commands:

              shard-sample  --endpoint URL [--out samples.json|https://blob-url] [--patients 2000]
                            [--observations-per-patient 20] [--slices 100] [--parallel 16] [--shard-count 10]
                            [--cross-patient-scan 500] [--auth none|bearer|azure] [--token T] [--scope S]
                  Queries a loaded FHIR server and writes patient ids, identifiers, and Observation ids/codes/dates,
                  plus cross-patient samples (multi-patient resources, links, unanchored and chain-only resources).

              shard-sweep   [--config ShardLoad/workload.json] [--sharded URL] [--baseline URL] [--only label,...]
                            [--samples path|url] [--cross-patient-samples a.json,b.json] [--profile pointer-stress]
                            [--out dir] [--steps 32,64,128,256,512] [--warmup s] [--duration s]
                            [--cooldown s] [--cross-shard-fractions 0,0.05,0.2] [--shard-count 10] [--seed n]
                            [--auth none|bearer|azure] [--token T] [--scope S]
                  Runs the concurrency sweep against each target, then writes CSV/JSON per sweep and a
                  sharded-vs-baseline comparison.

              shard-compare --baseline baseline.json --sharded sharded.json [--out dir]
                  Writes the comparison report for two existing sweep result files.

              shard-diff    --baseline URL --sharded URL --samples path|url [--cross-patient-samples a.json,b.json]
                            [--corpus corpus.json] [--write-corpus corpus.json] [--out shard-diff-results]
                            [--max-pages 100] [--complete-max-pages 2000] [--per-template 5] [--writes true|false]
                            [--parallel 8] [--seed 1] [--shard-count 10] [--auth none|bearer|azure] [--token T] [--scope S]
                  Correctness check: runs a query corpus (compartments, secondary and external patient references,
                  unanchored resources, chains, _has, _include/_revinclude, Group members, sort/paging, totals, history,
                  rule-placed Device/Linkage resources, and, from a post-postload report, deleted patients and moved subjects)
                  against both servers, holding the same data, and compares full results with the baseline as the
                  oracle; then runs conditional and transaction write scenarios on each. Writes diff-report.md/.json.
                  Exit code 3 on any mismatch or error.
            """;

        private static readonly string[] AuthOptions = { "auth", "token", "scope" };

        private static readonly Dictionary<string, IReadOnlySet<string>> Commands = new(StringComparer.OrdinalIgnoreCase)
        {
            ["shard-sample"] = Allowed("endpoint", "out", "patients", "observations-per-patient", "slices", "parallel", "shard-count", "cross-patient-scan"),
            ["shard-sweep"] = Allowed("config", "sharded", "baseline", "only", "samples", "cross-patient-samples", "profile", "out", "steps", "warmup", "duration", "cooldown", "cross-shard-fractions", "shard-count", "seed"),
            ["shard-compare"] = Allowed("baseline", "sharded", "out"),
            ["shard-diff"] = Allowed("baseline", "sharded", "samples", "cross-patient-samples", "corpus", "write-corpus", "out", "max-pages", "complete-max-pages", "per-template", "writes", "parallel", "seed", "shard-count"),
        };

        public static async Task<int> RunAsync(string[] args)
        {
            ArgumentNullException.ThrowIfNull(args);
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                Console.WriteLine("Stopping...");
                cts.Cancel();
            };

            try
            {
                if (args.Length == 0 || !Commands.TryGetValue(args[0], out var allowed))
                {
                    Console.WriteLine(Usage);
                    return args.Length > 0 && args[0] is "-h" or "--help" or "help" ? 0 : 2;
                }

                var options = CliArgs.Parse(args.Skip(1), allowed);
                switch (args[0].ToUpperInvariant())
                {
                    case "SHARD-SAMPLE":
                        await SampleAsync(options, cts.Token);
                        break;
                    case "SHARD-SWEEP":
                        await SweepAsync(options, cts.Token);
                        break;
                    case "SHARD-DIFF":
                        return await DiffAsync(options, cts.Token) ? 0 : 3;
                    default:
                        await CompareAsync(options, cts.Token);
                        break;
                }

                return 0;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                Console.WriteLine("Cancelled.");
                return 130;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException or FileNotFoundException or HttpRequestException or FormatException)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                return 1;
            }
        }

        internal static void ApplyOverrides(WorkloadConfig config, CliArgs options)
        {
            ArgumentNullException.ThrowIfNull(config);
            ArgumentNullException.ThrowIfNull(options);
            SetTarget(config, "sharded", options.Get("sharded"));
            SetTarget(config, "baseline", options.Get("baseline"));
            var only = options.GetList("only");
            if (only != null)
            {
                config.Targets = config.Targets.Where(t => only.Contains(t.Label, StringComparer.OrdinalIgnoreCase)).ToList();
            }

            config.SamplesPath = options.Get("samples") ?? config.SamplesPath;
            config.CrossPatientSamplesPaths = options.GetList("cross-patient-samples")?.ToList() ?? config.CrossPatientSamplesPaths;
            config.Profile = options.Get("profile") ?? config.Profile;
            config.OutputDirectory = options.Get("out") ?? config.OutputDirectory;
            config.ConcurrencySteps = options.GetList("steps")?.Select(ParseInt).ToList() ?? config.ConcurrencySteps;
            config.WarmupSeconds = options.GetInt("warmup") ?? config.WarmupSeconds;
            config.StepDurationSeconds = options.GetInt("duration") ?? config.StepDurationSeconds;
            config.CooldownSeconds = options.GetInt("cooldown") ?? config.CooldownSeconds;
            config.ShardCount = options.GetInt("shard-count") ?? config.ShardCount;
            config.Seed = options.GetInt("seed") ?? config.Seed;
            config.Transactions.CrossShardFractions = options.GetList("cross-shard-fractions")?.Select(f => double.Parse(f, NumberStyles.Float, CultureInfo.InvariantCulture)).ToList()
                ?? config.Transactions.CrossShardFractions;
            ApplyAuth(config.Auth, options);
        }

        private static async Task SampleAsync(CliArgs options, CancellationToken cancellationToken)
        {
            var sampler = new SamplerOptions
            {
                Endpoint = options.Get("endpoint") ?? throw new ArgumentException("--endpoint is required."),
            };
            sampler.Output = options.Get("out") ?? sampler.Output;
            sampler.Patients = options.GetInt("patients") ?? sampler.Patients;
            sampler.ObservationsPerPatient = options.GetInt("observations-per-patient") ?? sampler.ObservationsPerPatient;
            sampler.Slices = options.GetInt("slices") ?? sampler.Slices;
            sampler.Parallel = options.GetInt("parallel") ?? sampler.Parallel;
            sampler.ShardCount = options.GetInt("shard-count") ?? sampler.ShardCount;
            sampler.CrossPatientScan = options.GetInt("cross-patient-scan") ?? sampler.CrossPatientScan;
            ApplyAuth(sampler.Auth, options);
            await Sampler.RunAsync(sampler, Console.Out, cancellationToken);
        }

        private static async Task SweepAsync(CliArgs options, CancellationToken cancellationToken)
        {
            var configPath = options.Get("config") ?? Path.Combine(AppContext.BaseDirectory, "ShardLoad", "workload.json");
            var config = WorkloadConfig.Load(configPath);
            ApplyOverrides(config, options);
            config.ApplyProfile();
            config.Validate();

            var samples = await SampleStore.LoadAllAsync(config.SamplesPath, config.CrossPatientSamplesPaths, cancellationToken);
            var pools = new SamplePools(samples, config.ShardCount);
            Console.WriteLine($"Loaded {samples.Patients.Count} sampled patients from {config.SamplesPath}; {pools.ShardsWithPatients.Count}/{config.ShardCount} shards have patients.");
            Console.WriteLine($"Cross-patient samples: {pools.CrossPatient.Inbound(null, null).Count} pointer references, {pools.CrossPatient.Groups.Count} groups, {pools.CrossPatient.Links.Count} links. Profile: {config.Profile ?? "(none)"}.");

            var runDirectory = Path.Combine(config.OutputDirectory, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(runDirectory);
            var savedConfig = JsonSerializer.Deserialize<WorkloadConfig>(JsonSerializer.Serialize(config, ConfigJson.Options), ConfigJson.Options);
            savedConfig.Auth.Token = string.IsNullOrEmpty(savedConfig.Auth.Token) ? null : "<redacted>";
            await File.WriteAllTextAsync(Path.Combine(runDirectory, "workload.json"), JsonSerializer.Serialize(savedConfig, new JsonSerializerOptions(ConfigJson.Options) { WriteIndented = true }), cancellationToken);
            Console.WriteLine($"Results: {Path.GetFullPath(runDirectory)}");

            ThreadPool.GetMinThreads(out int workers, out int io);
            int maxConcurrency = config.ConcurrencySteps.Max();
            ThreadPool.SetMinThreads(Math.Max(workers, Math.Min(maxConcurrency, 1024)), Math.Max(io, Math.Min(maxConcurrency, 1024)));

            // Without transactions in the mix the fraction makes no difference, so sweep once.
            bool hasTransactions = config.Mix.Any(m => m.Kind == CallKind.Transaction && m.Weight > 0);
            var fractions = hasTransactions ? config.Transactions.CrossShardFractions : config.Transactions.CrossShardFractions.Take(1).ToList();
            var allResults = new List<SweepResult>();
            foreach (var fraction in fractions)
            {
                var results = new List<SweepResult>();
                foreach (var target in config.Targets)
                {
                    var result = await SweepRunner.RunAsync(
                        config,
                        target,
                        pools,
                        fraction,
                        partial => ReportWriter.WriteSweepAsync(partial, runDirectory, cancellationToken),
                        Console.Out,
                        cancellationToken);
                    results.Add(result);
                }

                allResults.AddRange(results);
                var baseline = results.FirstOrDefault(r => string.Equals(r.Role, "baseline", StringComparison.OrdinalIgnoreCase));
                var sharded = results.FirstOrDefault(r => string.Equals(r.Role, "sharded", StringComparison.OrdinalIgnoreCase));
                if (baseline != null && sharded != null)
                {
                    await ReportWriter.WriteComparisonAsync(baseline, sharded, runDirectory, cancellationToken);
                    Console.WriteLine();
                    var markdown = ReportWriter.CompareMarkdown(baseline, sharded);
                    int firstCategory = markdown.IndexOf("\n## ", markdown.IndexOf("## All calls", StringComparison.Ordinal), StringComparison.Ordinal);
                    Console.WriteLine(firstCategory > 0 ? markdown[..firstCategory] : markdown);
                }
            }

            await File.WriteAllTextAsync(Path.Combine(runDirectory, "all-results.csv"), ReportWriter.ToCsv(allResults), cancellationToken);
            Console.WriteLine($"Done. Results in {Path.GetFullPath(runDirectory)}");
        }

        private static async Task<bool> DiffAsync(CliArgs options, CancellationToken cancellationToken)
        {
            var diff = new DiffOptions
            {
                Baseline = options.Get("baseline"),
                Sharded = options.Get("sharded"),
                SamplesPath = options.Get("samples"),
                CorpusPath = options.Get("corpus"),
                WriteCorpusPath = options.Get("write-corpus"),
            };
            diff.CrossPatientSamplesPaths = options.GetList("cross-patient-samples")?.ToList() ?? diff.CrossPatientSamplesPaths;
            diff.OutputDirectory = options.Get("out") ?? diff.OutputDirectory;
            diff.MaxPages = options.GetInt("max-pages") ?? diff.MaxPages;
            diff.CompleteMaxPages = options.GetInt("complete-max-pages") ?? diff.CompleteMaxPages;
            diff.PerTemplate = options.GetInt("per-template") ?? diff.PerTemplate;
            diff.Writes = options.Get("writes") is { } writes ? bool.Parse(writes) : diff.Writes;
            diff.Parallel = options.GetInt("parallel") ?? diff.Parallel;
            diff.Seed = options.GetInt("seed") ?? diff.Seed;
            diff.ShardCount = options.GetInt("shard-count") ?? diff.ShardCount;
            ApplyAuth(diff.Auth, options);

            var report = await DiffRunner.RunAsync(diff, Console.Out, cancellationToken);
            await DiffReportWriter.WriteAsync(report, diff.OutputDirectory, cancellationToken);
            Console.WriteLine(DiffReportWriter.SummaryTable(report));
            Console.WriteLine($"{(report.Passed ? "PASS" : "FAIL")}. Report: {Path.GetFullPath(Path.Combine(diff.OutputDirectory, "diff-report.md"))}");
            return report.Passed;
        }

        private static async Task CompareAsync(CliArgs options, CancellationToken cancellationToken)
        {
            var baselinePath = options.Get("baseline") ?? throw new ArgumentException("--baseline is required.");
            var shardedPath = options.Get("sharded") ?? throw new ArgumentException("--sharded is required.");
            var output = options.Get("out") ?? Path.GetDirectoryName(Path.GetFullPath(shardedPath));
            var baseline = await ReportWriter.ReadSweepAsync(baselinePath, cancellationToken);
            var sharded = await ReportWriter.ReadSweepAsync(shardedPath, cancellationToken);
            await ReportWriter.WriteComparisonAsync(baseline, sharded, output, cancellationToken);
            Console.WriteLine(ReportWriter.CompareMarkdown(baseline, sharded));
            Console.WriteLine($"Wrote comparison to {output}");
        }

        private static void SetTarget(WorkloadConfig config, string role, string endpoint)
        {
            if (endpoint == null)
            {
                return;
            }

            var targets = config.Targets.Where(t => string.Equals(t.Role, role, StringComparison.OrdinalIgnoreCase)).ToList();
            if (targets.Count == 0)
            {
                config.Targets.Add(new TargetConfig { Label = role, Role = role, Endpoint = endpoint });
            }

            foreach (var target in targets)
            {
                target.Endpoint = endpoint;
            }
        }

        private static void ApplyAuth(AuthConfig auth, CliArgs options)
        {
            auth.Mode = options.Get("auth") ?? auth.Mode;
            auth.Token = options.Get("token") ?? auth.Token;
            auth.Scope = options.Get("scope") ?? auth.Scope;
        }

        private static HashSet<string> Allowed(params string[] names)
        {
            return new HashSet<string>(names.Concat(AuthOptions), StringComparer.OrdinalIgnoreCase);
        }

        private static int ParseInt(string value)
        {
            return int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }
    }
}
