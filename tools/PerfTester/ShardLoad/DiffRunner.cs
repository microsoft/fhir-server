// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Runs shard-diff: the read corpus against both servers, compared with the baseline as the oracle, then the write scenarios on each.
    /// </summary>
    internal static class DiffRunner
    {
        public const string WritesCategory = "Writes";

        public static async Task<DiffReport> RunAsync(DiffOptions options, TextWriter log, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(log);
            options.Validate();

            SampleSet samples = null;
            if (!string.IsNullOrEmpty(options.SamplesPath))
            {
                samples = await SampleStore.LoadAllAsync(options.SamplesPath, options.CrossPatientSamplesPaths, cancellationToken);
            }

            List<DiffQuery> corpus = string.IsNullOrEmpty(options.CorpusPath)
                ? new DiffCorpusBuilder(samples, options.PerTemplate, options.Seed, options.ShardCount).Build()
                : await SampleStore.LoadJsonAsync<List<DiffQuery>>(options.CorpusPath, cancellationToken);
            if (!string.IsNullOrEmpty(options.WriteCorpusPath))
            {
                await SampleStore.SaveJsonAsync(corpus, options.WriteCorpusPath, cancellationToken);
                log.WriteLine($"Wrote corpus ({corpus.Count} queries) to {options.WriteCorpusPath}");
            }

            log.WriteLine($"Corpus: {corpus.Count} queries in {corpus.Select(q => q.Category).Distinct(StringComparer.Ordinal).Count()} categories; up to {options.MaxPages} pages each.");

            using var baselineHttp = FhirHttp.CreateClient(options.Auth, options.Baseline);
            using var shardedHttp = FhirHttp.CreateClient(options.Auth, options.Sharded);
            var timeout = TimeSpan.FromSeconds(options.RequestTimeoutSeconds);
            var baseline = new FhirJsonClient(baselineHttp, options.Baseline, timeout);
            var sharded = new FhirJsonClient(shardedHttp, options.Sharded, timeout);

            var outcomes = new DiffOutcome[corpus.Count];
            int done = 0;
            await Parallel.ForEachAsync(
                Enumerable.Range(0, corpus.Count),
                new ParallelOptions { MaxDegreeOfParallelism = options.Parallel, CancellationToken = cancellationToken },
                async (i, ct) =>
                {
                    var query = corpus[i];
                    var results = await Task.WhenAll(
                        DiffCollector.CollectAsync(baseline, query, options.MaxPages, ct),
                        DiffCollector.CollectAsync(sharded, query, options.MaxPages, ct));
                    outcomes[i] = DiffComparer.Compare(query, results[0], results[1]);
                    if (options.CompleteMaxPages > 0 && DiffComparer.NeedsCompletion(query, outcomes[i]))
                    {
                        var completion = query.ToCompletion();
                        var complete = await Task.WhenAll(
                            DiffCollector.CollectAsync(baseline, completion, options.CompleteMaxPages, ct),
                            DiffCollector.CollectAsync(sharded, completion, options.CompleteMaxPages, ct));
                        outcomes[i] = DiffComparer.Complete(outcomes[i], completion, complete[0], complete[1]);
                    }

                    if (DiffReconciler.NeedsReconcile(query, outcomes[i]))
                    {
                        outcomes[i] = await DiffReconciler.ReconcileAsync(query, outcomes[i], Reader(baseline), Reader(sharded), ct);
                    }

                    int count = Interlocked.Increment(ref done);
                    if (count % 50 == 0 || count == corpus.Count)
                    {
                        log.WriteLine($"  {count}/{corpus.Count} queries compared");
                    }
                });

            var report = new DiffReport
            {
                GeneratedUtc = DateTimeOffset.UtcNow,
                Baseline = options.Baseline,
                Sharded = options.Sharded,
                MaxPages = options.MaxPages,
                CompleteMaxPages = options.CompleteMaxPages,
            };
            report.Outcomes.AddRange(outcomes);

            if (options.Writes)
            {
                var patients = DiffWriteScenarios.PickPatients(samples?.Patients.Select(p => p.Id) ?? Enumerable.Empty<string>(), options.ShardCount);
                if (patients.Count < 3)
                {
                    log.WriteLine("Skipping write scenarios: they need three sampled patients (pass --samples).");
                }
                else
                {
                    // The run id differs per side so that one server used as both sides (a self-check) still starts each scenario clean.
                    var runId = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];
                    log.WriteLine($"Running {DiffWriteScenarios.Scenarios.Count} write scenarios (run {runId}) with patients {string.Join(", ", patients.Select(p => $"{p} (shard {ShardPlacement.GetShard(p, options.ShardCount)})"))}.");
                    var baselineFacts = await new DiffWriteScenarios(baseline, runId + "-b", patients).RunAsync(cancellationToken);
                    var shardedFacts = await new DiffWriteScenarios(sharded, runId + "-s", patients).RunAsync(cancellationToken);
                    for (int i = 0; i < baselineFacts.Count; i++)
                    {
                        report.Outcomes.Add(DiffComparer.CompareFacts(WritesCategory, baselineFacts[i], shardedFacts[i]));
                    }
                }
            }

            report.Summary = DiffReport.Summarize(report.Outcomes);
            return report;
        }

        private static DiffReconciler.ResourceReader Reader(FhirJsonClient client)
        {
            return async (key, ct) =>
            {
                try
                {
                    using var response = await client.SendAsync(HttpMethod.Get, key, null, null, ct);
                    return (response.Status, response.IsSuccess && response.Json != null ? response.Json.RootElement.Clone() : null);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    // Unknown: neither absent nor readable, so the key is not paired.
                    return (0, null);
                }
            };
        }
    }
}
