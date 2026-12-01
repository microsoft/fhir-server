// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

SpikeOptions options;
try
{
    options = SpikeOptions.Parse(args);
}
catch (Exception ex) when (ex is ArgumentException or FormatException)
{
    Console.Error.WriteLine(ex.Message);
    SpikeOptions.PrintUsage();
    return 2;
}

if (options.Command is null or "help")
{
    SpikeOptions.PrintUsage();
    return options.Command == null ? 2 : 0;
}

if (options.Targets.Count == 0)
{
    Console.Error.WriteLine("At least one --targets server/database is required.");
    return 2;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var factory = new SqlConnectionFactory(options);
ISpikeWorkload workload = WorkloadFactory.Create(options, factory);
var runner = new DistributedTransactionRunner(factory, workload);

if (options.Command == "crash-child")
{
    await workload.InitializeAsync(createObjects: false, cts.Token);
    return await CrashChild.RunAsync(options, factory, runner, cts.Token);
}

var report = new SpikeReport(options);
var checker = new AtomicityChecker(options, workload);
SpikeLog.Info($"command={options.Command} workload={workload.Name} label={options.Label} targets={string.Join(", ", report.Targets)}");
SpikeLog.Info($"environment: {string.Join("; ", report.Environment.Select(e => $"{e.Key}={e.Value}"))}");

try
{
    switch (options.Command)
    {
        case "init-schema":
            await SchemaInitializer.RunAsync(options, factory, report, cts.Token);
            break;
        case "init":
            await workload.InitializeAsync(createObjects: true, cts.Token);
            break;
        case "probe":
            await workload.InitializeAsync(createObjects: true, cts.Token);
            await new PromotionProbe(options, factory, runner).RunAsync(report, cts.Token);
            break;
        case "bench":
            await workload.InitializeAsync(createObjects: true, cts.Token);
            await new Benchmark(options, factory, runner, checker).RunAsync(report, cts.Token);
            await checker.CheckLocalInvariantsAsync(factory.Targets, report, cts.Token);
            break;
        case "faults":
            await workload.InitializeAsync(createObjects: true, cts.Token);
            await new FaultTests(options, factory, runner).RunAsync(report, cts.Token);
            await checker.CheckLocalInvariantsAsync(factory.Targets, report, cts.Token);
            break;
        case "soak":
            await workload.InitializeAsync(createObjects: true, cts.Token);
            await new Soak(options, factory, runner, checker).RunAsync(report, cts.Token);
            await checker.CheckLocalInvariantsAsync(factory.Targets, report, cts.Token);
            break;
        case "all":
            await workload.InitializeAsync(createObjects: true, cts.Token);
            await new PromotionProbe(options, factory, runner).RunAsync(report, cts.Token);
            await new Benchmark(options, factory, runner, checker).RunAsync(report, cts.Token);
            await new FaultTests(options, factory, runner).RunAsync(report, cts.Token);
            await checker.CheckLocalInvariantsAsync(factory.Targets, report, cts.Token);
            break;
        default:
            Console.Error.WriteLine($"Unknown command '{options.Command}'.");
            SpikeOptions.PrintUsage();
            return 2;
    }
}
catch (Exception ex)
{
    report.Error = $"{ex.GetType().Name}: {ex.Message}";
    SpikeLog.Warn(ex.ToString());
}

foreach (string violation in report.InvariantViolations)
{
    SpikeLog.Warn($"INVARIANT VIOLATION: {violation}");
}

string json = report.ToJson();
SpikeLog.Raw($"RESULT {json}");
if (!string.IsNullOrEmpty(options.Output))
{
    string directory = Path.GetDirectoryName(Path.GetFullPath(options.Output));
    Directory.CreateDirectory(directory);
    await File.WriteAllTextAsync(options.Output, json);
}

SpikeLog.Info(report.Passed ? "PASSED" : "FAILED");
return report.Passed ? 0 : 1;
