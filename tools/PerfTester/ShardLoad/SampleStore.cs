// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Identity;
using Azure.Storage.Blobs;

#pragma warning disable CA1812 // Instantiated by System.Text.Json.

namespace Microsoft.Health.Internal.Fhir.PerfTester.ShardLoad
{
    /// <summary>
    /// Reads and writes <see cref="SampleSet"/> files. A location is a local path or an https blob URL
    /// (with a SAS token, or authorized with <see cref="DefaultAzureCredential"/>).
    /// </summary>
    internal static class SampleStore
    {
        internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public static async Task<SampleSet> LoadAsync(string location, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrEmpty(location);
            if (IsBlobUrl(location))
            {
                var blob = GetBlobClient(location);
                var content = await blob.DownloadContentAsync(cancellationToken);
                return Validate(content.Value.Content.ToObjectFromJson<SampleSet>(JsonOptions), location);
            }

            await using var stream = File.OpenRead(location);
            return Validate(await JsonSerializer.DeserializeAsync<SampleSet>(stream, JsonOptions, cancellationToken), location);
        }

        /// <summary>
        /// Loads the sample file and merges the optional cross-patient-samples.json and placement-report.json files into
        /// <see cref="SampleSet.CrossPatient"/>.
        /// </summary>
        public static async Task<SampleSet> LoadAllAsync(string location, IEnumerable<string> crossPatientLocations, CancellationToken cancellationToken)
        {
            var samples = await LoadAsync(location, cancellationToken);
            foreach (var extra in crossPatientLocations?.Where(l => !string.IsNullOrWhiteSpace(l)) ?? Enumerable.Empty<string>())
            {
                samples.CrossPatient ??= new CrossPatientSamples();
                samples.CrossPatient.Merge(await LoadJsonAsync<CrossPatientSamples>(extra, cancellationToken));
            }

            samples.RemoveDeletedPatients();
            return Validate(samples, location);
        }

        public static async Task<T> LoadJsonAsync<T>(string location, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrEmpty(location);
            if (IsBlobUrl(location))
            {
                var content = await GetBlobClient(location).DownloadContentAsync(cancellationToken);
                return content.Value.Content.ToObjectFromJson<T>(JsonOptions) ?? throw new InvalidOperationException($"'{location}' is empty.");
            }

            await using var stream = File.OpenRead(location);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken) ?? throw new InvalidOperationException($"'{location}' is empty.");
        }

        public static Task SaveAsync(SampleSet samples, string location, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(samples);
            return SaveJsonAsync(samples, location, cancellationToken);
        }

        public static async Task SaveJsonAsync<T>(T value, string location, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrEmpty(location);
            var data = BinaryData.FromObjectAsJson(value, JsonOptions);
            if (IsBlobUrl(location))
            {
                await GetBlobClient(location).UploadAsync(data, overwrite: true, cancellationToken);
                return;
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(location));
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(location, data.ToArray(), cancellationToken);
        }

        private static bool IsBlobUrl(string location)
        {
            return location.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || location.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        }

        private static BlobClient GetBlobClient(string location)
        {
            var uri = new Uri(location);
            return uri.Query.Contains("sig=", StringComparison.OrdinalIgnoreCase) ? new BlobClient(uri) : new BlobClient(uri, new DefaultAzureCredential());
        }

        private static SampleSet Validate(SampleSet samples, string location)
        {
            if (samples?.Patients == null || samples.Patients.Count == 0)
            {
                throw new InvalidOperationException($"Sample file '{location}' contains no patients.");
            }

            return samples;
        }
    }
}
