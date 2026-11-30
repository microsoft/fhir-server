// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Diagnostics;

namespace Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

/// <summary>
/// Latency/throughput comparison. "single" runs the same per-participant work against target 0 on one connection
/// (a local transaction, never promoted); "distributed" spreads the participants over every target (promoted).
/// </summary>
internal sealed class Benchmark
{
    private readonly SpikeOptions _options;
    private readonly SqlConnectionFactory _factory;
    private readonly DistributedTransactionRunner _runner;
    private readonly AtomicityChecker _checker;

    public Benchmark(SpikeOptions options, SqlConnectionFactory factory, DistributedTransactionRunner runner, AtomicityChecker checker)
    {
        _options = options;
        _factory = factory;
        _runner = runner;
        _checker = checker;
    }

    public async Task RunAsync(SpikeReport report, CancellationToken cancellationToken)
    {
        IReadOnlyList<SqlTarget> all = _factory.Targets;
        var modes = new List<string>();
        if (!_options.NoBaseline || all.Count < 2)
        {
            modes.Add("single");
        }

        if (all.Count >= 2)
        {
            modes.Add("distributed");
        }

        foreach (int concurrency in _options.Concurrency.Where(c => c > 0))
        {
            foreach (string mode in modes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TxnPlan plan = mode == "single"
                    ? new TxnPlan { Participants = Enumerable.Repeat(all[0], all.Count).ToArray(), SingleConnection = true, Timeout = _options.ScopeTimeout }
                    : new TxnPlan { Participants = all, Timeout = _options.ScopeTimeout };

                await RunPhaseAsync(RunKeys.New(), plan, _options.Warmup, concurrency, cancellationToken);

                string runKey = RunKeys.New();
                var sw = Stopwatch.StartNew();
                List<TxnResult> results = await RunPhaseAsync(runKey, plan, _options.Iterations, concurrency, cancellationToken);
                double seconds = sw.Elapsed.TotalSeconds;
                var ok = results.Where(r => r.Committed).ToList();
                var phase = new Dictionary<string, object>
                {
                    ["mode"] = mode,
                    ["participants"] = plan.Participants.Count,
                    ["concurrency"] = concurrency,
                    ["runKey"] = runKey,
                    ["attempted"] = results.Count,
                    ["committed"] = ok.Count,
                    ["failed"] = results.Count - ok.Count,
                    ["seconds"] = Math.Round(seconds, 2),
                    ["throughputTps"] = Math.Round(ok.Count / seconds, 2),
                    ["totalMs"] = LatencyStats.From(ok.Select(r => r.TotalMs)),
                    ["commitMs"] = LatencyStats.From(ok.Select(r => r.CommitMs)),
                    ["promotionMs"] = mode == "distributed" ? LatencyStats.From(ok.Select(r => r.PromotionMs)) : null,
                    ["lockHoldMs"] = LatencyStats.From(ok.Select(r => r.LockHoldMs)),
                    ["errors"] = results.Where(r => !r.Committed).GroupBy(r => r.ErrorType).ToDictionary(g => g.Key ?? "unknown", g => g.Count()),
                    ["sampleError"] = results.FirstOrDefault(r => !r.Committed)?.Error,
                    ["promotedFraction"] = results.Count == 0 ? 0 : Math.Round(ok.Count(r => r.DistributedId != Guid.Empty) / (double)results.Count, 4),
                };

                if (mode == "distributed")
                {
                    phase["atomicity"] = await _checker.CheckRunAsync(runKey, all, results, report, $"bench c={concurrency}", cancellationToken);
                }

                report.Bench.Add(phase);
                SpikeLog.Info($"BENCH {mode,-11} c={concurrency,-3} committed={ok.Count}/{results.Count} tps={phase["throughputTps"]} " +
                              $"total[{phase["totalMs"]}] commit[{phase["commitMs"]}] lockHold[{phase["lockHoldMs"]}]" +
                              (mode == "distributed" ? $" promotion[{phase["promotionMs"]}]" : string.Empty) +
                              (ok.Count < results.Count ? $" errors={string.Join(';', ((Dictionary<string, int>)phase["errors"]).Select(e => $"{e.Key}x{e.Value}"))} sample='{phase["sampleError"]}'" : string.Empty));
            }
        }
    }

    private async Task<List<TxnResult>> RunPhaseAsync(string runKey, TxnPlan plan, int count, int concurrency, CancellationToken cancellationToken)
    {
        var results = new ConcurrentBag<TxnResult>();
        int next = -1;
        Task[] workers = Enumerable.Range(0, concurrency).Select(worker => Task.Run(
            async () =>
            {
                while (Interlocked.Increment(ref next) < count && !cancellationToken.IsCancellationRequested)
                {
                    results.Add(await _runner.RunAsync(new TxnContext(Guid.NewGuid(), runKey, worker), plan, cancellationToken));
                }
            },
            cancellationToken)).ToArray();
        await Task.WhenAll(workers);
        return results.ToList();
    }
}

/// <summary>Cross-database all-or-none checks for a whole run (every transaction id must be present on all targets or none).</summary>
internal sealed class AtomicityChecker
{
    private readonly SpikeOptions _options;
    private readonly ISpikeWorkload _workload;

    public AtomicityChecker(SpikeOptions options, ISpikeWorkload workload)
    {
        _options = options;
        _workload = workload;
    }

    public async Task<object> CheckRunAsync(string runKey, IReadOnlyList<SqlTarget> targets, IReadOnlyCollection<TxnResult> results, SpikeReport report, string scenario, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var perTarget = new List<HashSet<Guid>>();
        foreach (SqlTarget target in targets)
        {
            HashSet<Guid> ids;
            while ((ids = await _workload.TryGetCommittedTxnIdsAsync(target, runKey, cancellationToken)) == null)
            {
                if (sw.Elapsed > _options.VerifyTimeout)
                {
                    report.InvariantViolations.Add($"{scenario}: rows still locked on {target.Name} after {_options.VerifyTimeout.TotalSeconds}s (unresolved in-doubt transactions).");
                    return new { resolved = false };
                }

                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }

            perTarget.Add(ids);
        }

        var union = new HashSet<Guid>(perTarget.SelectMany(s => s));
        var partial = union.Where(id => !perTarget.TrueForAll(s => s.Contains(id))).ToList();
        var clientCommitted = results.Where(r => r.Committed).Select(r => r.TxnId).ToHashSet();
        var clientFailed = results.Where(r => !r.Committed).Select(r => r.TxnId).ToHashSet();
        var lost = clientCommitted.Where(id => !union.Contains(id)).ToList();
        int committedDespiteClientError = clientFailed.Count(id => perTarget.TrueForAll(s => s.Contains(id)));

        if (partial.Count > 0)
        {
            report.InvariantViolations.Add($"{scenario}: {partial.Count} transaction(s) committed on only some databases, e.g. {partial[0]}.");
        }

        if (lost.Count > 0)
        {
            report.InvariantViolations.Add($"{scenario}: {lost.Count} client-committed transaction(s) missing, e.g. {lost[0]}.");
        }

        return new
        {
            resolved = true,
            secondsToResolve = Math.Round(sw.Elapsed.TotalSeconds, 2),
            presentOnAll = union.Count - partial.Count,
            partial = partial.Count,
            clientCommittedMissing = lost.Count,
            committedDespiteClientError,
        };
    }

    public async Task CheckLocalInvariantsAsync(IReadOnlyList<SqlTarget> targets, SpikeReport report, CancellationToken cancellationToken)
    {
        foreach (SqlTarget target in targets)
        {
            string violation = await _workload.CheckLocalInvariantAsync(target, cancellationToken);
            if (violation != null)
            {
                report.InvariantViolations.Add($"{target.Name}: {violation}");
            }
        }
    }
}
