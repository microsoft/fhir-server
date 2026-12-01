// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Globalization;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Collects call outcomes for one concurrency step.
    /// </summary>
    internal sealed class StepRecorder
    {
        private readonly ConcurrentDictionary<string, CallTypeAccumulator> _callTypes = new(StringComparer.Ordinal);

        public void Record(in CallOutcome outcome)
        {
            var accumulator = _callTypes.GetOrAdd(outcome.CallType, static (_, o) => new CallTypeAccumulator(o.Category), outcome);
            accumulator.Add(outcome);
        }

        public StepResult ToResult(int concurrency, double measuredSeconds)
        {
            var callTypes = _callTypes.OrderBy(kv => kv.Value.Category, StringComparer.Ordinal).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => kv.Value.ToResult(kv.Key, measuredSeconds))
                .ToList();
            var total = CallTypeAccumulator.Merge(_callTypes.Values).ToResult("ALL", measuredSeconds);
            return new StepResult { Concurrency = concurrency, MeasuredSeconds = Math.Round(measuredSeconds, 2), CallTypes = callTypes, Total = total };
        }

        private sealed class CallTypeAccumulator
        {
            private readonly object _lock = new();
            private readonly List<double> _successLatencies = new();
            private readonly Dictionary<string, long> _errors = new(StringComparer.Ordinal);
            private readonly Dictionary<string, long> _shardSpans = new(StringComparer.Ordinal);
            private long _completed;
            private long _retriedCalls;
            private long _retryAttempts;
            private long _aborted;
            private long _serverRetries;
            private long _serverRetriesReportedCalls;
            private long _shardSpanReportedCalls;
            private long _shardSpanMismatches;

            public CallTypeAccumulator(string category)
            {
                Category = category;
            }

            public string Category { get; }

            public void Add(in CallOutcome outcome)
            {
                lock (_lock)
                {
                    _completed++;
                    _retryAttempts += outcome.RetryAttempts;
                    if (outcome.ServerRetries is long serverRetries)
                    {
                        _serverRetries += serverRetries;
                        _serverRetriesReportedCalls++;
                    }

                    if (outcome.RetryAttempts > 0)
                    {
                        _retriedCalls++;
                    }

                    if (outcome.Succeeded)
                    {
                        _successLatencies.Add(outcome.LatencyMs);

                        // Only successful bundles are compared: a rolled-back bundle may report a partial enlistment.
                        if (outcome.IsTransaction && outcome.ReportedShards is int reported)
                        {
                            _shardSpanReportedCalls++;
                            if (outcome.IntendedShards != reported)
                            {
                                _shardSpanMismatches++;
                            }

                            var key = string.Create(CultureInfo.InvariantCulture, $"{outcome.IntendedShards?.ToString(CultureInfo.InvariantCulture) ?? "?"}->{reported}");
                            _shardSpans[key] = _shardSpans.GetValueOrDefault(key) + 1;
                        }
                    }
                    else
                    {
                        _errors[outcome.ErrorKey] = _errors.GetValueOrDefault(outcome.ErrorKey) + 1;
                        if (outcome.IsTransaction)
                        {
                            _aborted++;
                        }
                    }
                }
            }

            public static CallTypeAccumulator Merge(IEnumerable<CallTypeAccumulator> accumulators)
            {
                var merged = new CallTypeAccumulator("ALL");
                foreach (var a in accumulators)
                {
                    lock (a._lock)
                    {
                        merged._completed += a._completed;
                        merged._retriedCalls += a._retriedCalls;
                        merged._retryAttempts += a._retryAttempts;
                        merged._aborted += a._aborted;
                        merged._serverRetries += a._serverRetries;
                        merged._serverRetriesReportedCalls += a._serverRetriesReportedCalls;
                        merged._shardSpanReportedCalls += a._shardSpanReportedCalls;
                        merged._shardSpanMismatches += a._shardSpanMismatches;
                        merged._successLatencies.AddRange(a._successLatencies);
                        foreach (var e in a._errors)
                        {
                            merged._errors[e.Key] = merged._errors.GetValueOrDefault(e.Key) + e.Value;
                        }

                        foreach (var s in a._shardSpans)
                        {
                            merged._shardSpans[s.Key] = merged._shardSpans.GetValueOrDefault(s.Key) + s.Value;
                        }
                    }
                }

                return merged;
            }

            public CallTypeResult ToResult(string name, double measuredSeconds)
            {
                lock (_lock)
                {
                    var latencies = _successLatencies.ToArray();
                    Array.Sort(latencies);
                    return new CallTypeResult
                    {
                        Name = name,
                        Category = Category,
                        Completed = _completed,
                        Succeeded = latencies.Length,
                        ThroughputPerSecond = measuredSeconds > 0 ? Math.Round(_completed / measuredSeconds, 2) : 0,
                        SuccessPerSecond = measuredSeconds > 0 ? Math.Round(latencies.Length / measuredSeconds, 2) : 0,
                        LatencyMs = LatencySummary.FromSorted(latencies),
                        ErrorsByStatus = new SortedDictionary<string, long>(_errors, StringComparer.Ordinal),
                        RetriedCalls = _retriedCalls,
                        RetryAttempts = _retryAttempts,
                        Aborted = _aborted,
                        ServerRetries = _serverRetries,
                        ServerRetriesReportedCalls = _serverRetriesReportedCalls,
                        ShardSpanReportedCalls = _shardSpanReportedCalls,
                        ShardSpanMismatches = _shardSpanMismatches,
                        ShardSpans = new SortedDictionary<string, long>(_shardSpans, StringComparer.Ordinal),
                    };
                }
            }
        }
    }
}
