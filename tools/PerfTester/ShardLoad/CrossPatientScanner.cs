// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Derives cross-patient samples from a server: multi-patient resources, Patient.link, Observation.performer, unanchored resources,
    /// chain-only resources, and reference types. Each scan is best effort; one the server rejects is logged and skipped.
    /// </summary>
    internal static class CrossPatientScanner
    {
        private static readonly string[] MultiPatientTypes = { "Coverage", "Group", "Appointment", "CareTeam", "Communication" };

        private static readonly string[] ReferenceTypes = { "Practitioner", "Organization", "Location" };

        public static async Task ScanAsync(FhirJsonClient client, CrossPatientCollector collector, IReadOnlyList<SamplePatient> patients, int perType, int parallel, TextWriter log, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(client);
            ArgumentNullException.ThrowIfNull(collector);
            ArgumentNullException.ThrowIfNull(patients);
            ArgumentNullException.ThrowIfNull(log);
            if (perType <= 0)
            {
                return;
            }

            int page = Math.Clamp(perType, 1, 100);
            foreach (var type in MultiPatientTypes)
            {
                // Groups can be large; read fewer per page.
                var count = type == "Group" ? Math.Min(page, 20) : page;
                await ScanPagesAsync(client, $"{type}?_count={count}", perType, log, b => AddAll(collector, FhirBundle.Matches(b)), cancellationToken);
            }

            await ScanPagesAsync(client, $"Patient?link:missing=false&_count={page}&_elements=id,link", perType, log, b => AddAll(collector, FhirBundle.Matches(b)), cancellationToken);

            // Patients that perform Observations of other patients.
            var performers = patients.Take(perType).ToList();
            log.WriteLine($"  scanning Observation?performer for {performers.Count} sampled patients");
            await Parallel.ForEachAsync(
                performers,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallel), CancellationToken = cancellationToken },
                async (patient, ct) =>
                {
                    try
                    {
                        using var bundle = await client.GetJsonAsync($"Observation?performer=Patient/{Uri.EscapeDataString(patient.Id)}&_count=10&_elements=id,subject,performer", ct);
                        lock (collector)
                        {
                            AddAll(collector, FhirBundle.Matches(bundle));
                        }
                    }
                    catch (HttpRequestException ex)
                    {
                        log.WriteLine($"  skipped Observation?performer for {patient.Id}: {ex.Message}");
                    }
                });

            foreach (var type in new[] { "Specimen", "Encounter", "Observation" })
            {
                await ScanPagesAsync(client, $"{type}?subject:missing=true&_count={page}&_elements=id", perType, log, b => AddEach(FhirBundle.Matches(b), collector.AddUnanchored), cancellationToken);
            }

            // Resources reachable from a patient only through another resource; prefer ones with no subject of their own.
            foreach (var element in new[] { "specimen", "encounter" })
            {
                int before = collector.IndirectCount;
                await ScanPagesAsync(client, $"Observation?subject:missing=true&{element}:missing=false&_include=Observation:{element}&_count={page}", perType, log, b => collector.AddIndirect(b, element), cancellationToken);
                if (collector.IndirectCount == before)
                {
                    await ScanPagesAsync(client, $"Observation?{element}:missing=false&_include=Observation:{element}&_count={page}", perType, log, b => collector.AddIndirect(b, element), cancellationToken);
                }
            }

            foreach (var type in ReferenceTypes)
            {
                await ScanPagesAsync(client, $"{type}?_count={page}&_elements=id,name", perType, log, b => AddEach(FhirBundle.Matches(b), collector.AddReferenceType), cancellationToken);
            }

            log.WriteLine($"Cross-patient samples: {collector.Summary()}");
        }

        private static void AddAll(CrossPatientCollector collector, IEnumerable<JsonElement> resources)
        {
            foreach (var resource in resources)
            {
                collector.Add(resource);
            }
        }

        private static void AddEach(IEnumerable<JsonElement> resources, Action<JsonElement> add)
        {
            foreach (var resource in resources)
            {
                add(resource);
            }
        }

        private static async Task ScanPagesAsync(FhirJsonClient client, string query, int maxMatches, TextWriter log, Action<JsonDocument> onPage, CancellationToken cancellationToken)
        {
            int seen = 0;
            string next = query;
            try
            {
                while (next != null && seen < maxMatches)
                {
                    using var bundle = await client.GetJsonAsync(next, cancellationToken);
                    int matches = FhirBundle.Matches(bundle).Count();
                    if (matches == 0)
                    {
                        break;
                    }

                    onPage(bundle);
                    seen += matches;
                    next = FhirBundle.NextLink(bundle.RootElement);
                }

                log.WriteLine($"  {query}: {seen} resources");
            }
            catch (HttpRequestException ex)
            {
                log.WriteLine($"  skipped {query}: {ex.Message}");
            }
        }
    }
}
