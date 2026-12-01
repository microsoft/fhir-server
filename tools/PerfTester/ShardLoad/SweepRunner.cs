// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Diagnostics;
using System.Globalization;

#pragma warning disable CA1303 // Console output is not localized.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Runs a closed-loop concurrency sweep: for each step, N workers each send one call at a time.
    /// Each step has a warm-up (not recorded) followed by a fixed measured duration.
    /// </summary>
    internal static class SweepRunner
    {
        private const int Warmup = 0;
        private const int Measuring = 1;
        private const int Done = 2;

        public static async Task<SweepResult> RunAsync(WorkloadConfig config, TargetConfig target, SamplePools pools, double crossShardFraction, Func<SweepResult, Task> onStepCompleted, TextWriter log, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(config);
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(log);

            using var client = FhirHttp.CreateClient(config.Auth, target.Endpoint);
            var executor = new CallExecutor(client, target.Endpoint, config);
            var factory = new RequestFactory(pools, config.Transactions, crossShardFraction);
            var mix = new WorkloadMix(config.Mix);
            CheckEveryEntryCanBeGenerated(mix, factory, config.Seed);

            var result = new SweepResult
            {
                Label = target.Label,
                Role = target.Role,
                Endpoint = target.Endpoint,
                CrossShardFraction = crossShardFraction,
                ShardCount = config.ShardCount,
                WarmupSeconds = config.WarmupSeconds,
                StepDurationSeconds = config.StepDurationSeconds,
                StartedUtc = DateTimeOffset.UtcNow,
            };

            log.WriteLine($"[{target.Label}] sweep start endpoint={target.Endpoint} crossShardFraction={crossShardFraction.ToString(CultureInfo.InvariantCulture)} steps={string.Join(',', config.ConcurrencySteps)}");
            foreach (var concurrency in config.ConcurrencySteps)
            {
                var step = await RunStepAsync(
                    executor.ExecuteAsync,
                    factory,
                    mix,
                    concurrency,
                    TimeSpan.FromSeconds(config.WarmupSeconds),
                    TimeSpan.FromSeconds(config.StepDurationSeconds),
                    config.Seed,
                    log,
                    cancellationToken);
                result.Steps.Add(step);
                result.CompletedUtc = DateTimeOffset.UtcNow;
                if (onStepCompleted != null)
                {
                    await onStepCompleted(result);
                }

                var t = step.Total;
                log.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{target.Label}] c={concurrency} rps={t.ThroughputPerSecond} ok/s={t.SuccessPerSecond} p50={t.LatencyMs.P50} p95={t.LatencyMs.P95} p99={t.LatencyMs.P99} max={t.LatencyMs.Max} errors={ReportWriter.FormatErrors(t.ErrorsByStatus)} aborted={t.Aborted} retried={t.RetriedCalls} serverRetries={ReportWriter.FormatServerRetries(t)} shardSpan={ReportWriter.FormatShardSpans(t)}"));

                if (config.CooldownSeconds > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(config.CooldownSeconds), cancellationToken);
                }
            }

            result.CompletedUtc = DateTimeOffset.UtcNow;
            return result;
        }

        public static async Task<StepResult> RunStepAsync(
            Func<GeneratedRequest, CancellationToken, Task<CallOutcome>> execute,
            RequestFactory factory,
            WorkloadMix mix,
            int concurrency,
            TimeSpan warmup,
            TimeSpan duration,
            int seed,
            TextWriter log,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(execute);
            ArgumentNullException.ThrowIfNull(factory);
            ArgumentNullException.ThrowIfNull(mix);

            var recorder = new StepRecorder();
            int phase = Warmup;
            long completed = 0;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            async Task WorkerAsync(int index)
            {
                await Task.Yield();
#pragma warning disable CA5394 // Load generation does not need cryptographic randomness.
                var random = new Random(HashCode.Combine(seed, concurrency, index));
#pragma warning restore CA5394
                while (!stop.IsCancellationRequested)
                {
                    var request = factory.Create(mix.Pick(random), random);
                    CallOutcome outcome;
                    try
                    {
                        outcome = await execute(request, stop.Token);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        break;
                    }

                    if (Volatile.Read(ref phase) == Measuring)
                    {
                        recorder.Record(outcome);
                        Interlocked.Increment(ref completed);
                    }
                }
            }

            log?.WriteLine($"  c={concurrency}: warm-up {warmup.TotalSeconds}s, measure {duration.TotalSeconds}s");
            var workers = Enumerable.Range(0, concurrency).Select(i => Task.Run(() => WorkerAsync(i), CancellationToken.None)).ToList();
            Task faulted = null;
            try
            {
                faulted = await DelayUnlessWorkerFailsAsync(warmup, workers, cancellationToken);
                long measureStart = Stopwatch.GetTimestamp();
                var measureStartedUtc = DateTimeOffset.UtcNow;
                Volatile.Write(ref phase, Measuring);
                faulted ??= await ReportProgressAsync(duration, workers, concurrency, () => Interlocked.Read(ref completed), log, cancellationToken);
                Volatile.Write(ref phase, Done);
                double measuredSeconds = Stopwatch.GetElapsedTime(measureStart).TotalSeconds;
                var step = recorder.ToResult(concurrency, measuredSeconds);
                step.MeasureStartedUtc = measureStartedUtc;
                step.MeasureEndedUtc = DateTimeOffset.UtcNow;
                return step;
            }
            finally
            {
                await stop.CancelAsync();
                await Task.WhenAll(workers.Select(w => w.ContinueWith(_ => { }, TaskScheduler.Default)));
                if (faulted?.Exception != null)
                {
                    throw faulted.Exception.InnerException ?? faulted.Exception;
                }
            }
        }

        private static async Task<Task> DelayUnlessWorkerFailsAsync(TimeSpan delay, List<Task> workers, CancellationToken cancellationToken)
        {
            var timer = Task.Delay(delay, cancellationToken);
            var pending = new List<Task>(workers) { timer };
            while (true)
            {
                var finished = await Task.WhenAny(pending);
                if (finished == timer)
                {
                    await timer; // Surfaces cancellation.
                    return null;
                }

                if (finished.IsFaulted)
                {
                    return finished;
                }

                pending.Remove(finished);
            }
        }

        private static async Task<Task> ReportProgressAsync(TimeSpan duration, List<Task> workers, int concurrency, Func<long> completed, TextWriter log, CancellationToken cancellationToken)
        {
            var sw = Stopwatch.StartNew();
            var interval = TimeSpan.FromSeconds(30);
            while (sw.Elapsed < duration)
            {
                var remaining = duration - sw.Elapsed;
                var faulted = await DelayUnlessWorkerFailsAsync(remaining < interval ? remaining : interval, workers, cancellationToken);
                if (faulted != null)
                {
                    return faulted;
                }

                if (sw.Elapsed < duration)
                {
                    log?.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  c={concurrency}: {(int)sw.Elapsed.TotalSeconds}s calls={completed()} rps={completed() / sw.Elapsed.TotalSeconds:F1}"));
                }
            }

            return null;
        }

        private static void CheckEveryEntryCanBeGenerated(WorkloadMix mix, RequestFactory factory, int seed)
        {
#pragma warning disable CA5394 // Load generation does not need cryptographic randomness.
            var random = new Random(seed);
#pragma warning restore CA5394
            foreach (var entry in mix.Entries)
            {
                factory.Create(entry, random);
            }
        }
    }
}
