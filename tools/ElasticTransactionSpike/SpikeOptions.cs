// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;

namespace Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

internal enum AuthMode
{
    Entra,
    Integrated,
    Sql,
}

internal sealed record SqlTarget(int Index, string Server, string Database)
{
    public string Name => $"{Server}/{Database}";
}

/// <summary>
/// Hand-rolled "--name value" parser. Later occurrences override earlier ones, which lets the parent re-use its
/// own arguments when it spawns a crash-child process and append child-specific values.
/// </summary>
internal sealed class SpikeOptions
{
    private static readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase) { "--reset", "--trust-server-certificate", "--no-baseline", "--help" };

    public string Command { get; private set; }

    public IReadOnlyList<string> RawArguments { get; private set; } = [];

    public List<SqlTarget> Targets { get; } = [];

    public AuthMode Auth { get; private set; } = AuthMode.Entra;

    public string User { get; private set; }

    public string Password { get; private set; }

    public string ManagedIdentityClientId { get; private set; } = Environment.GetEnvironmentVariable("AZURE_CLIENT_ID");

    public bool TrustServerCertificate { get; private set; }

    public string Workload { get; private set; } = "simple";

    public string Label { get; private set; } = "unlabeled";

    public TimeSpan ScopeTimeout { get; private set; } = TimeSpan.FromSeconds(30);

    public int Iterations { get; private set; } = 200;

    public int Warmup { get; private set; } = 10;

    public IReadOnlyList<int> Concurrency { get; private set; } = [1, 8, 32];

    public int HotKeys { get; private set; } = 1000;

    public int RowsPerParticipant { get; private set; } = 1;

    public int PayloadBytes { get; private set; } = 512;

    public bool Reset { get; private set; }

    public bool NoBaseline { get; private set; }

    public int FaultRepeats { get; private set; } = 3;

    public IReadOnlyList<int> CrashDelaysMs { get; private set; } = [0, 2, 5, 10, 20, 40, 80];

    public TimeSpan VerifyTimeout { get; private set; } = TimeSpan.FromMinutes(3);

    public TimeSpan Duration { get; private set; } = TimeSpan.FromMinutes(10);

    public string Output { get; private set; }

    public string SchemaManagerPath { get; private set; } = "/app/schemamanager/Microsoft.Health.Fhir.SchemaManager.Console.dll";

    // crash-child only
    public string Phase { get; private set; }

    public Guid TxnId { get; private set; }

    public string RunKey { get; private set; }

    public int DelayMs { get; private set; }

    public static SpikeOptions Parse(string[] args)
    {
        var options = new SpikeOptions();
        if (args.Length == 0)
        {
            return options;
        }

        options.Command = args[0].ToLowerInvariant();
        options.RawArguments = args.Skip(1).ToArray();
        var targetSpecs = new List<string>();

        for (int i = 1; i < args.Length; i++)
        {
            string name = args[i];
            if (!name.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Unexpected argument '{name}'.");
            }

            if (Flags.Contains(name))
            {
                switch (name.ToLowerInvariant())
                {
                    case "--reset": options.Reset = true; break;
                    case "--trust-server-certificate": options.TrustServerCertificate = true; break;
                    case "--no-baseline": options.NoBaseline = true; break;
                    case "--help": options.Command = "help"; break;
                }

                continue;
            }

            if (i + 1 >= args.Length)
            {
                throw new ArgumentException($"Missing value for '{name}'.");
            }

            string value = args[++i];
            switch (name.ToLowerInvariant())
            {
                case "--targets":
                    targetSpecs.Clear();
                    targetSpecs.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--target":
                    targetSpecs.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--auth": options.Auth = Enum.Parse<AuthMode>(value, ignoreCase: true); break;
                case "--user": options.User = value; break;
                case "--password": options.Password = value; break;
                case "--managed-identity-client-id": options.ManagedIdentityClientId = value; break;
                case "--workload": options.Workload = value.ToLowerInvariant(); break;
                case "--label": options.Label = value; break;
                case "--scope-timeout-seconds": options.ScopeTimeout = TimeSpan.FromSeconds(ParseInt(name, value)); break;
                case "--iterations": options.Iterations = ParseInt(name, value); break;
                case "--warmup": options.Warmup = ParseInt(name, value); break;
                case "--concurrency": options.Concurrency = ParseIntList(name, value); break;
                case "--hot-keys": options.HotKeys = ParseInt(name, value); break;
                case "--rows": options.RowsPerParticipant = ParseInt(name, value); break;
                case "--payload-bytes": options.PayloadBytes = ParseInt(name, value); break;
                case "--fault-repeats": options.FaultRepeats = ParseInt(name, value); break;
                case "--crash-delays-ms": options.CrashDelaysMs = ParseIntList(name, value); break;
                case "--verify-timeout-seconds": options.VerifyTimeout = TimeSpan.FromSeconds(ParseInt(name, value)); break;
                case "--duration-seconds": options.Duration = TimeSpan.FromSeconds(ParseInt(name, value)); break;
                case "--output": options.Output = value; break;
                case "--schema-manager": options.SchemaManagerPath = value; break;
                case "--phase": options.Phase = value.ToLowerInvariant(); break;
                case "--txn-id": options.TxnId = Guid.Parse(value); break;
                case "--run-key": options.RunKey = value; break;
                case "--delay-ms": options.DelayMs = ParseInt(name, value); break;
                default: throw new ArgumentException($"Unknown option '{name}'.");
            }
        }

        foreach (string spec in targetSpecs)
        {
            int slash = spec.LastIndexOf('/');
            if (slash <= 0 || slash == spec.Length - 1)
            {
                throw new ArgumentException($"Target '{spec}' must be 'server/database'.");
            }

            options.Targets.Add(new SqlTarget(options.Targets.Count, spec[..slash], spec[(slash + 1)..]));
        }

        if (options.Workload is not ("simple" or "merge"))
        {
            throw new ArgumentException("--workload must be 'simple' or 'merge'.");
        }

        if (options.Auth == AuthMode.Sql && (options.User is null || options.Password is null))
        {
            throw new ArgumentException("--auth sql requires --user and --password.");
        }

        return options;
    }

    public static void PrintUsage()
    {
        Console.WriteLine("""
            ElasticTransactionSpike <command> --targets <server/db>[,<server/db>...] [options]

            Commands
              init         Create/seed spike tables (simple workload) or validate the FHIR schema (merge workload).
              init-schema  Apply the latest FHIR SQL schema to every target with the SchemaManager console.
              probe        Prove or disprove promotion: client DistributedIdentifier/PromoterType + server DMVs.
              bench        Latency (p50/p95/p99), promotion, commit, lock-hold and throughput: single-DB baseline vs distributed.
              faults       Kill a participant, force timeouts, crash the client before/after/during commit; verify all-or-none.
              soak         Run distributed transactions for --duration-seconds (use while forcing a failover).
              all          init + probe + bench + faults.

            Options
              --auth entra|integrated|sql     Default entra (DefaultAzureCredential; AZURE_CLIENT_ID selects a user-assigned identity).
              --user/--password               For --auth sql.
              --trust-server-certificate      For local SQL Server.
              --workload simple|merge         simple = ledger + hot counter table; merge = dbo.MergeResources (FHIR schema).
              --label <text>                  Scenario label in the RESULT json.
              --scope-timeout-seconds <n>     TransactionScope timeout (default 30).
              --iterations <n>                Measured transactions per (mode, concurrency) (default 200).
              --warmup <n>                    Warm-up transactions per phase (default 10).
              --concurrency 1,8,32            Concurrency levels for bench (soak uses the first value).
              --hot-keys <n>                  Counter rows per DB; lower = more lock contention (default 1000).
              --rows <n>                      Rows (resources) per participant per transaction (default 1).
              --payload-bytes <n>             Payload bytes per row (default 512).
              --no-baseline                   Skip the single-DB baseline in bench.
              --fault-repeats <n>             Repetitions per fault scenario (default 3).
              --crash-delays-ms 0,2,5,...     Crash delays inside commit for the during-commit scenario.
              --verify-timeout-seconds <n>    How long to wait for in-doubt resolution (default 180).
              --duration-seconds <n>          soak duration (default 600).
              --schema-manager <path>         SchemaManager console dll for init-schema.
              --managed-identity-client-id    Passed to SchemaManager (defaults to AZURE_CLIENT_ID).
              --reset                         init: truncate spike tables first.
              --output <file>                 Also write the RESULT json to a file.
            """);
    }

    private static int ParseInt(string name, string value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) || result < 0)
        {
            throw new ArgumentException($"'{name}' expects a non-negative integer.");
        }

        return result;
    }

    private static int[] ParseIntList(string name, string value)
    {
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(v => ParseInt(name, v)).ToArray();
    }
}
