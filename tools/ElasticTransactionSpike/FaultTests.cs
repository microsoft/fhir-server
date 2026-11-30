// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Microsoft.Data.SqlClient;

namespace Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

/// <summary>
/// Fault injection. Every scenario ends with a locking read on every participant (waiting for in-doubt
/// resolution) and must be atomic: all participants committed or none. "partial" or "unresolved" fails the run.
/// </summary>
internal sealed class FaultTests
{
    private readonly SpikeOptions _options;
    private readonly SqlConnectionFactory _factory;
    private readonly DistributedTransactionRunner _runner;

    public FaultTests(SpikeOptions options, SqlConnectionFactory factory, DistributedTransactionRunner runner)
    {
        _options = options;
        _factory = factory;
        _runner = runner;
    }

    public async Task RunAsync(SpikeReport report, CancellationToken cancellationToken)
    {
        IReadOnlyList<SqlTarget> all = _factory.Targets;
        if (all.Count < 2)
        {
            report.Notes.Add("faults: only one target; scenarios exercise a local (non-promoted) transaction.");
        }

        var scenarios = new List<(string Name, string Expected, Func<TxnContext, CancellationToken, Task<(TxnResult Result, string Markers)>> Run)>();
        for (int k = 0; k < all.Count; k++)
        {
            int victim = k;
            scenarios.Add(($"kill-participant-{victim}-before-complete", "none", (ctx, ct) => InProcessAsync(ctx, new TxnPlan
            {
                Participants = all,
                Timeout = _options.ScopeTimeout,
                BeforeComplete = (rt, c) => KillAsync(rt, victim, c),
            }, ct)));
            scenarios.Add(($"kill-participant-{victim}-after-complete", "none", (ctx, ct) => InProcessAsync(ctx, new TxnPlan
            {
                Participants = all,
                Timeout = _options.ScopeTimeout,
                BeforeCommit = rt => KillAsync(rt, victim, CancellationToken.None),
            }, ct)));
        }

        scenarios.Add(("timeout-before-complete", "none", (ctx, ct) => InProcessAsync(ctx, new TxnPlan
        {
            Participants = all,
            Timeout = TimeSpan.FromSeconds(2),
            BeforeComplete = (_, c) => Task.Delay(TimeSpan.FromSeconds(4), c),
        }, ct)));
        scenarios.Add(("timeout-in-participant", "none", (ctx, ct) => InProcessAsync(ctx, new TxnPlan
        {
            Participants = all,
            Timeout = TimeSpan.FromSeconds(2),
            BeforeComplete = (rt, c) => WaitForAsync(rt.Connections[^1], c),
        }, ct)));
        scenarios.Add(("crash-before-complete", "none", (ctx, ct) => CrashChildAsync(ctx, "before-complete", 0, ct)));
        scenarios.Add(("crash-after-complete", "none", (ctx, ct) => CrashChildAsync(ctx, "after-complete", 0, ct)));
        foreach (int delay in _options.CrashDelaysMs)
        {
            int d = delay;
            scenarios.Add(($"crash-during-commit-{d}ms", null, (ctx, ct) => CrashChildAsync(ctx, "during-commit", d, ct)));
        }

        foreach (var scenario in scenarios)
        {
            var outcomes = new List<object>();
            int passed = 0;
            for (int repeat = 0; repeat < Math.Max(1, _options.FaultRepeats); repeat++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var context = new TxnContext(Guid.NewGuid(), RunKeys.New(), 0);
                (TxnResult result, string markers) = await scenario.Run(context, cancellationToken);
                bool clientCommitted = markers != null ? markers.Contains("COMMITTED", StringComparison.Ordinal) && !markers.Contains("FAILED", StringComparison.Ordinal) : result.Committed;
                bool clientInDoubt = (result?.ErrorType ?? markers ?? string.Empty).Contains("InDoubt", StringComparison.Ordinal);
                AtomicityOutcome outcome = await _runner.VerifyAsync(context, all, _options.VerifyTimeout, cancellationToken);

                bool atomic = outcome.Outcome is "all" or "none";
                bool consistent = clientCommitted ? outcome.Outcome == "all" : outcome.Outcome == "none" || clientInDoubt || markers != null;
                bool asExpected = scenario.Expected == null || outcome.Outcome == scenario.Expected || clientInDoubt;
                bool pass = atomic && consistent && asExpected;
                passed += pass ? 1 : 0;
                if (result?.HookError != null)
                {
                    report.InvariantViolations.Add($"fault {scenario.Name}#{repeat}: fault hook failed ({result.HookError}); the scenario did not inject its fault.");
                }

                if (!pass)
                {
                    report.InvariantViolations.Add($"fault {scenario.Name}#{repeat}: expected={scenario.Expected ?? "all-or-none"} clientCommitted={clientCommitted} outcome={outcome.Outcome} " +
                                                   $"counts=[{string.Join(',', outcome.RowCounts)}] markers='{markers}' error={result?.ErrorType}");
                }

                SpikeLog.Info($"FAULT {scenario.Name}#{repeat}: pass={pass} outcome={outcome.Outcome} resolvedIn={outcome.SecondsToResolve:F1}s clientCommitted={clientCommitted} " +
                              $"markers='{markers}' error={result?.ErrorType}: {Truncate(result?.Error, 200)}");
                outcomes.Add(new
                {
                    repeat,
                    pass,
                    outcome = outcome.Outcome,
                    secondsToResolve = Math.Round(outcome.SecondsToResolve, 2),
                    rowCounts = outcome.RowCounts,
                    clientCommitted,
                    clientInDoubt,
                    markers,
                    errorType = result?.ErrorType,
                    error = Truncate(result?.Error, 500),
                });
            }

            report.Faults.Add(new { scenario = scenario.Name, expected = scenario.Expected ?? "all-or-none", passed, runs = outcomes.Count, outcomes });
        }
    }

    private static string Truncate(string value, int length) => value == null || value.Length <= length ? value : value[..length] + "...";

    private static async Task WaitForAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("WAITFOR DELAY '00:00:06'", connection) { CommandTimeout = 30 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<(TxnResult Result, string Markers)> InProcessAsync(TxnContext context, TxnPlan plan, CancellationToken cancellationToken)
    {
        return (await _runner.RunAsync(context, plan, cancellationToken), null);
    }

    private async Task KillAsync(TxnRuntime runtime, int participant, CancellationToken cancellationToken)
    {
        int spid = runtime.ServerProcessIds[participant];
        await using SqlConnection control = await _factory.OpenControlAsync(runtime.Targets[participant], cancellationToken);
        await using var command = new SqlCommand($"KILL {spid.ToString(CultureInfo.InvariantCulture)}", control);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<(TxnResult Result, string Markers)> CrashChildAsync(TxnContext context, string phase, int delayMs, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(Assembly.GetEntryAssembly().Location);
        }

        start.ArgumentList.Add("crash-child");
        IReadOnlyList<string> raw = _options.RawArguments;
        for (int i = 0; i < raw.Count; i++)
        {
            if (raw[i].Equals("--reset", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (raw[i].Equals("--output", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            start.ArgumentList.Add(raw[i]);
        }

        foreach (string arg in new[] { "--phase", phase, "--txn-id", context.TxnId.ToString(), "--run-key", context.RunKey, "--delay-ms", delayMs.ToString(CultureInfo.InvariantCulture) })
        {
            start.ArgumentList.Add(arg);
        }

        var markers = new List<string>();
        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null && e.Data.Contains("MARKER ", StringComparison.Ordinal))
            {
                lock (markers)
                {
                    markers.Add(e.Data[(e.Data.IndexOf("MARKER ", StringComparison.Ordinal) + 7)..]);
                }
            }
        };
        process.ErrorDataReceived += (_, _) => { };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.ScopeTimeout + TimeSpan.FromSeconds(90));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            lock (markers)
            {
                markers.Add("CHILD-TIMEOUT");
            }
        }

        lock (markers)
        {
            return (null, $"{string.Join(' ', markers)} exit={(process.HasExited ? process.ExitCode : -1)}");
        }
    }
}

/// <summary>
/// Child process for the client-crash scenarios. It runs one distributed transaction and kills itself at the
/// requested point. The parent uses stdout markers to know how far it got, then verifies the databases.
/// </summary>
internal static class CrashChild
{
    public static async Task<int> RunAsync(SpikeOptions options, SqlConnectionFactory factory, DistributedTransactionRunner runner, CancellationToken cancellationToken)
    {
        var context = new TxnContext(options.TxnId, options.RunKey, 0);
        string phase = options.Phase;
        var plan = new TxnPlan
        {
            Participants = factory.Targets,
            Timeout = options.ScopeTimeout,
            BeforeComplete = (_, _) =>
            {
                Marker("EXECUTED");
                if (phase == "before-complete")
                {
                    Crash();
                }

                return Task.CompletedTask;
            },
            BeforeCommit = _ =>
            {
                switch (phase)
                {
                    case "after-complete":
                        Marker("COMPLETED");
                        Crash();
                        break;
                    case "during-commit":
                        Marker("COMMITTING");
                        var killer = new Thread(() =>
                        {
                            Thread.Sleep(options.DelayMs);
                            Crash();
                        })
                        { IsBackground = true, Priority = ThreadPriority.Highest };
                        killer.Start();
                        break;
                }

                return Task.CompletedTask;
            },
        };

        TxnResult result = await runner.RunAsync(context, plan, cancellationToken);
        Marker(result.Committed ? "COMMITTED" : $"FAILED {result.ErrorType}");

        // The commit beat the crash timer; let the timer fire anyway so every run ends in a hard kill.
        Thread.Sleep(options.DelayMs + 2000);
        return 0;
    }

    private static void Marker(string marker) => SpikeLog.Raw($"MARKER {marker}");

    private static void Crash()
    {
        // Hard kill: no finally blocks, no connection cleanup, no transaction rollback from the client.
        using var self = Process.GetCurrentProcess();
        self.Kill();
    }
}
