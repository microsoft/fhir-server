// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Transactions;
using Microsoft.Data.SqlClient;

namespace Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

internal static class SpikeLog
{
    private static readonly object Sync = new();

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Raw(string line)
    {
        lock (Sync)
        {
            Console.Out.WriteLine(line);
            Console.Out.Flush();
        }
    }

    private static void Write(string level, string message)
    {
        Raw($"{DateTime.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {level} {message}");
    }
}

internal sealed class LatencyStats
{
    public int Count { get; init; }

    public double Mean { get; init; }

    public double P50 { get; init; }

    public double P95 { get; init; }

    public double P99 { get; init; }

    public double Max { get; init; }

    public static LatencyStats From(IEnumerable<double> values)
    {
        double[] sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0)
        {
            return new LatencyStats();
        }

        return new LatencyStats
        {
            Count = sorted.Length,
            Mean = Math.Round(sorted.Average(), 2),
            P50 = Percentile(sorted, 0.50),
            P95 = Percentile(sorted, 0.95),
            P99 = Percentile(sorted, 0.99),
            Max = Math.Round(sorted[^1], 2),
        };
    }

    public override string ToString() => $"p50={P50:F1}ms p95={P95:F1}ms p99={P99:F1}ms max={Max:F1}ms (n={Count})";

    private static double Percentile(double[] sorted, double p)
    {
        int index = (int)Math.Ceiling(p * sorted.Length) - 1;
        return Math.Round(sorted[Math.Clamp(index, 0, sorted.Length - 1)], 2);
    }
}

/// <summary>Everything the run produced. Printed as a single "RESULT {json}" line so container logs are machine-readable.</summary>
internal sealed class SpikeReport
{
    public SpikeReport(SpikeOptions options)
    {
        Command = options.Command;
        Label = options.Label;
        Workload = options.Workload;
        Auth = options.Auth.ToString();
        Targets = options.Targets.Select(t => t.Name).ToList();
        Environment = new Dictionary<string, string>
        {
            ["os"] = RuntimeInformation.OSDescription,
            ["osPlatform"] = OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsWindows() ? "Windows" : "Other",
            ["architecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["runtime"] = RuntimeInformation.FrameworkDescription,
            ["sqlClient"] = typeof(SqlConnection).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            ["systemTransactions"] = typeof(Transaction).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            ["machine"] = System.Environment.MachineName,
            ["startedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
        };

        if (OperatingSystem.IsWindows())
        {
            Environment["implicitDistributedTransactions"] = TransactionManager.ImplicitDistributedTransactions.ToString();
        }
    }

    public string Command { get; }

    public string Label { get; }

    public string Workload { get; }

    public string Auth { get; }

    public List<string> Targets { get; }

    public Dictionary<string, string> Environment { get; }

    public object Probe { get; set; }

    public List<object> Bench { get; } = [];

    public List<object> Faults { get; } = [];

    public object Soak { get; set; }

    public List<string> InvariantViolations { get; } = [];

    public List<string> Notes { get; } = [];

    public string Error { get; set; }

    public bool Passed => Error == null && InvariantViolations.Count == 0;

    private static JsonSerializerOptions JsonOptions { get; } = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}
