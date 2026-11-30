// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Diagnostics;

namespace Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

/// <summary>
/// Continuous distributed transactions for a fixed duration. Run it while a participant database fails over
/// (Invoke-Spike.ps1 -Scenario failover-soak triggers that) to measure unavailability and check atomicity across the event.
/// </summary>
internal sealed class Soak
{
    private readonly SpikeOptions _options;
    private readonly SqlConnectionFactory _factory;
    private readonly DistributedTransactionRunner _runner;
    private readonly AtomicityChecker _checker;

    public Soak(SpikeOptions options, SqlConnectionFactory factory, DistributedTransactionRunner runner, AtomicityChecker checker)
    {
        _options = options;
        _factory = factory;
        _runner = runner;
        _checker = checker;
    }

    public async Task RunAsync(SpikeReport report, CancellationToken cancellationToken)
    {
        IReadOnlyList<SqlTarget> all = _factory.Targets;
        int concurrency = _options.Concurrency.Count > 0 ? Math.Max(1, _options.Concurrency[0]) : 1;
        string runKey = RunKeys.New();
        var plan = new TxnPlan { Participants = all, SingleConnection = all.Count < 2, Timeout = _options.ScopeTimeout };
        var results = new ConcurrentBag<TxnResult>();
        var clock = Stopwatch.StartNew();
        long lastSuccessTicks = 0;
        long longestGapTicks = 0;
        int committed = 0;
        int failed = 0;
        var errorTypes = new ConcurrentDictionary<string, int>();
        var timeline = new List<object>();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(_options.Duration);

        Task[] workers = Enumerable.Range(0, concurrency).Select(worker => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                TxnResult result = await _runner.RunAsync(new TxnContext(Guid.NewGuid(), runKey, worker), plan, CancellationToken.None);
                results.Add(result);
                if (result.Committed)
                {
                    Interlocked.Increment(ref committed);
                    long now = clock.Elapsed.Ticks;
                    long previous = Interlocked.Exchange(ref lastSuccessTicks, now);
                    long gap = now - previous;
                    long longest;
                    while (gap > (longest = Interlocked.Read(ref longestGapTicks)) && Interlocked.CompareExchange(ref longestGapTicks, gap, longest) != longest)
                    {
                    }
                }
                else
                {
                    Interlocked.Increment(ref failed);
                    errorTypes.AddOrUpdate(result.ErrorType ?? "unknown", 1, (_, v) => v + 1);
                    await Task.Delay(200, CancellationToken.None);
                }
            }
        })).ToArray();

        int lastCommitted = 0;
        int lastFailed = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stop.Token);
            }
            catch (OperationCanceledException)
            {
            }

            int c = Volatile.Read(ref committed);
            int f = Volatile.Read(ref failed);
            string errors = string.Join(';', errorTypes.Select(e => $"{e.Key}x{e.Value}"));
            SpikeLog.Info($"SOAK t={clock.Elapsed.TotalSeconds:F0}s committed+={c - lastCommitted} failed+={f - lastFailed} totals={c}/{f} errors={errors}");
            timeline.Add(new { t = Math.Round(clock.Elapsed.TotalSeconds), committed = c - lastCommitted, failed = f - lastFailed });
            lastCommitted = c;
            lastFailed = f;
        }

        await Task.WhenAll(workers);
        var list = results.ToList();
        object atomicity = all.Count >= 2 ? await _checker.CheckRunAsync(runKey, all, list, report, "soak", cancellationToken) : null;
        report.Soak = new
        {
            runKey,
            concurrency,
            seconds = Math.Round(clock.Elapsed.TotalSeconds, 1),
            committed,
            failed,
            longestGapBetweenCommitsSeconds = Math.Round(TimeSpan.FromTicks(longestGapTicks).TotalSeconds, 2),
            errors = errorTypes.ToDictionary(e => e.Key, e => e.Value),
            sampleErrors = list.Where(r => !r.Committed).Select(r => r.Error).Distinct().Take(5).ToList(),
            totalMs = LatencyStats.From(list.Where(r => r.Committed).Select(r => r.TotalMs)),
            atomicity,
            timeline,
        };
    }
}
