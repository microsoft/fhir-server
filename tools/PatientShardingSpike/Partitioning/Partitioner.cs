// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Json;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Placement;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Scaling;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Partitioning
{
    /// <summary>Settings for one partition run.</summary>
    internal sealed record PartitionOptions
    {
        public int ShardCount { get; init; } = 2;

        public int FirstCopy { get; init; }

        public int LastCopy { get; init; }

        public bool ReplicateReferenceTypes { get; init; } = true;

        public long MaxFileBytes { get; init; } = 1L << 30;

        public int Parallelism { get; init; } = Environment.ProcessorCount;

        /// <summary>Gets this server's base URL; absolute Patient references under it are treated as local.</summary>
        public string ServerBaseUrl { get; init; }

        /// <summary>Gets a value indicating whether only routing rows and counts are written (expected routing for an ungrouped load).</summary>
        public bool RoutingOnly { get; init; }

        /// <summary>Gets a tag that keeps file names unique when several machines write different copy ranges.</summary>
        public string Tag => string.Create(CultureInfo.InvariantCulture, $"c{FirstCopy}-{LastCopy}");
    }

    /// <summary>Per-target, per-type counters.</summary>
    internal sealed class TypeCounter
    {
        private long _resources;
        private long _bytes;

        public long Resources => _resources;

        public long Bytes => _bytes;

        public void Add(long resources, long bytes)
        {
            Interlocked.Add(ref _resources, resources);
            Interlocked.Add(ref _bytes, bytes);
        }
    }

    /// <summary>
    /// Streams NDJSON, optionally scales it into copies with unique ids, places every resource per ADR 2611 and writes:
    /// <list type="bullet">
    /// <item><c>shard-NN/{Type}-{tag}-{seq}.ndjson</c>: resources homed on shard NN.</item>
    /// <item><c>shared/{Type}-{tag}-{seq}.ndjson</c>: replicated reference types, imported into every shard.</item>
    /// <item><c>shard-NN/_routing/ResourceLocator-*.tsv</c> (<c>Type, Id, Bucket</c>) and
    /// <c>CompartmentPointer-*.tsv</c> (<c>PatientId, Type, Id, HomeBucket</c>): routing rows owned by shard NN.</item>
    /// <item><c>_manifests/partition-{tag}.json</c>: counts and settings.</item>
    /// </list>
    /// The baseline (single database) loads every <c>shard-*</c> folder plus <c>shared</c>.
    /// </summary>
    internal sealed class Partitioner
    {
        public const string SharedFolder = "shared";
        public const string RoutingFolder = "_routing";
        public const string LocatorTable = "ResourceLocator";
        public const string PointerTable = "CompartmentPointer";

        private const int FlushBytes = 512 * 1024;

        private readonly IFileStore _input;
        private readonly IFileStore _output;
        private readonly PartitionOptions _options;
        private readonly TextWriter _log;
        private readonly ConcurrentDictionary<(string Folder, string Name, string Extension), RollingFileWriter> _writers = new();
        private readonly ConcurrentDictionary<(string Target, string Type), TypeCounter> _counters = new();
        private readonly ConcurrentDictionary<(string Target, string Table), TypeCounter> _routingCounters = new();
        private readonly ConcurrentDictionary<PlacementReason, TypeCounter> _reasons = new();
        private long _skippedShared;
        private long _linesRead;
        private long _bytesRead;

        public Partitioner(IFileStore input, IFileStore output, PartitionOptions options, TextWriter log)
        {
            _input = input ?? throw new ArgumentNullException(nameof(input));
            _output = output ?? throw new ArgumentNullException(nameof(output));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _log = log ?? TextWriter.Null;

            ArgumentOutOfRangeException.ThrowIfLessThan(options.ShardCount, 1);
            ArgumentOutOfRangeException.ThrowIfNegative(options.FirstCopy);
            ArgumentOutOfRangeException.ThrowIfLessThan(options.LastCopy, options.FirstCopy);
        }

        public static string ShardFolder(int shard) => string.Create(CultureInfo.InvariantCulture, $"shard-{shard:D2}");

        /// <summary>Runs the partitioner and returns the manifest that was written.</summary>
        public async Task<PartitionManifest> RunAsync(CancellationToken cancellationToken)
        {
            string manifestName = FileStore.Combine("_manifests", $"partition-{_options.Tag}.json");
            await foreach (StoredFile existing in _output.ListAsync(manifestName, cancellationToken))
            {
                if (existing.Name == manifestName)
                {
                    _log.WriteLine($"{manifestName} exists; copies {_options.FirstCopy}-{_options.LastCopy} are already partitioned.");
                    await using Stream existingStream = await _output.OpenReadAsync(manifestName, cancellationToken);
                    PartitionManifest previous = await JsonSerializer.DeserializeAsync<PartitionManifest>(existingStream, PartitionManifest.SerializerOptions, cancellationToken)
                        ?? throw new InvalidOperationException($"{manifestName} is empty.");
                    if (previous.ShardCount != _options.ShardCount || previous.ReplicateReferenceTypes != _options.ReplicateReferenceTypes)
                    {
                        throw new InvalidOperationException($"{manifestName} was written with different settings ({previous.ShardCount} shards, replicate={previous.ReplicateReferenceTypes}); use a new output location.");
                    }

                    return previous;
                }
            }

            var files = new List<StoredFile>();
            await foreach (StoredFile file in _input.ListAsync(string.Empty, cancellationToken))
            {
                if (file.Name.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase) && !file.Name.Split('/').Any(p => p.StartsWith('_', StringComparison.Ordinal)))
                {
                    files.Add(file);
                }
            }

            if (files.Count == 0)
            {
                throw new InvalidOperationException("No .ndjson input files found.");
            }

            long inputBytes = files.Sum(f => f.Length);
            int copies = _options.LastCopy - _options.FirstCopy + 1;
            _log.WriteLine($"Partitioning {files.Count} files ({inputBytes / 1e9:F2} GB) x {copies} copies into {_options.ShardCount} shards, replicate={_options.ReplicateReferenceTypes}, parallelism={_options.Parallelism}.");

            var work = Enumerable.Range(_options.FirstCopy, copies)
                .SelectMany(copy => files.OrderByDescending(f => f.Length).Select(f => (Copy: copy, File: f)))
                .Where(item => item.Copy == 0 || !IdScaler.IsCopyZeroOnlyFile(item.File.Name))
                .ToList();

            var stopwatch = Stopwatch.StartNew();
            using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task progress = ReportProgressAsync(stopwatch, inputBytes * copies, progressCts.Token);

            try
            {
                await Parallel.ForEachAsync(
                    work,
                    new ParallelOptions { MaxDegreeOfParallelism = _options.Parallelism, CancellationToken = cancellationToken },
                    async (item, ct) => await ProcessFileAsync(item.File, item.Copy, ct));
            }
            finally
            {
                // Parallel.ForEachAsync has drained its workers by now, so the writers can be closed even when a file failed.
                await progressCts.CancelAsync();
                await progress;

                foreach (RollingFileWriter writer in _writers.Values)
                {
                    await writer.DisposeAsync();
                }
            }

            stopwatch.Stop();
            PartitionManifest manifest = BuildManifest(stopwatch.Elapsed, files.Count, inputBytes);
            await using (Stream stream = await _output.OpenWriteAsync(manifestName, cancellationToken))
            {
                await JsonSerializer.SerializeAsync(stream, manifest, PartitionManifest.SerializerOptions, cancellationToken);
            }

            _log.WriteLine($"Done in {stopwatch.Elapsed}: {manifest.TotalResources:N0} resources, {manifest.TotalBytes / 1e9:F2} GB " + (_options.RoutingOnly ? "placed (routing rows only)." : "written."));
            return manifest;
        }

        private async Task ProcessFileAsync(StoredFile file, int copy, CancellationToken cancellationToken)
        {
            var placer = new ResourcePlacer(_options.ReplicateReferenceTypes, _options.ServerBaseUrl);
            var scaler = new IdScaler();
            var rewritten = new ArrayBufferWriter<byte>(64 * 1024);
            var buffers = new Dictionary<(string Folder, string Name, string Extension), ArrayBufferWriter<byte>>();
            var localCounts = new Dictionary<(string Target, string Type), (long Resources, long Bytes)>();
            var localRouting = new Dictionary<(string Target, string Table), long>();
            var localReasons = new Dictionary<PlacementReason, long>();
            long skipped = 0;
            long lines = 0;
            long bytes = 0;

            await using Stream stream = await _input.OpenReadAsync(file.Name, cancellationToken);
            var reader = new NdjsonLineReader(stream);
            while (true)
            {
                ReadOnlyMemory<byte> line = await reader.ReadLineAsync(cancellationToken);
                if (line.IsEmpty)
                {
                    break;
                }

                lines++;
                bytes += line.Length + 1;

                // $import counts bytes on decoded text, so invalid UTF-8 silently drops the line at the next range boundary.
                if (!System.Text.Unicode.Utf8.IsValid(line.Span))
                {
                    throw new InvalidDataException($"{file.Name}: line {lines} is not valid UTF-8. Re-encode the input (normalize-synthea does this for Synthea output).");
                }

                if (!JsonStringRewriter.TryGetTypeAndId(line.Span, out string resourceType, out string originalId))
                {
                    throw new FormatException($"{file.Name}: line {lines} has no resourceType/id.");
                }

                if (copy != 0 && IdScaler.IsSharedType(resourceType))
                {
                    skipped++;
                    continue;
                }

                ReadOnlyMemory<byte> resourceBytes = line;
                if (copy != 0)
                {
                    rewritten.ResetWrittenCount();
                    scaler.Begin(copy, originalId);
                    JsonStringRewriter.Rewrite(line.Span, scaler, rewritten);
                    resourceBytes = rewritten.WrittenMemory;
                }

                ResourcePlacement placement;
                using (JsonDocument document = JsonDocument.Parse(resourceBytes))
                {
                    placement = placer.Place(document.RootElement);
                }

                short homeShard = PlacementHash.ShardForBucket(placement.HomeBucket, _options.ShardCount);
                string target = placement.IsReplicated ? SharedFolder : ShardFolder(homeShard);
                if (!_options.RoutingOnly)
                {
                    await AppendAsync(buffers, (target, placement.ResourceType, ".ndjson"), resourceBytes.Span, cancellationToken);
                }

                Increment(localCounts, (target, placement.ResourceType), resourceBytes.Length + 1);
                localReasons[placement.Reason] = localReasons.GetValueOrDefault(placement.Reason) + 1;

                if (placement.NeedsLocator)
                {
                    short locatorShard = PlacementHash.ShardForBucket(PlacementHash.BucketForResource(placement.ResourceType, placement.ResourceId), _options.ShardCount);
                    string row = string.Create(CultureInfo.InvariantCulture, $"{placement.ResourceType}\t{placement.ResourceId}\t{placement.HomeBucket}");
                    await AppendRoutingAsync(buffers, localRouting, locatorShard, LocatorTable, row, cancellationToken);
                }

                // Pointers live on the shard that owns hash(PatientId); one is skipped only when the patient's bucket is the home bucket.
                foreach (string patientId in placement.PointerPatientIds())
                {
                    short patientBucket = PlacementHash.BucketForPatient(patientId);
                    if (patientBucket != placement.HomeBucket)
                    {
                        short patientShard = PlacementHash.ShardForBucket(patientBucket, _options.ShardCount);
                        string row = string.Create(CultureInfo.InvariantCulture, $"{patientId}\t{placement.ResourceType}\t{placement.ResourceId}\t{placement.HomeBucket}");
                        await AppendRoutingAsync(buffers, localRouting, patientShard, PointerTable, row, cancellationToken);
                    }
                }
            }

            foreach (KeyValuePair<(string Folder, string Name, string Extension), ArrayBufferWriter<byte>> buffer in buffers)
            {
                await FlushAsync(buffer.Key, buffer.Value, cancellationToken);
            }

            foreach (KeyValuePair<(string Target, string Type), (long Resources, long Bytes)> count in localCounts)
            {
                _counters.GetOrAdd(count.Key, _ => new TypeCounter()).Add(count.Value.Resources, count.Value.Bytes);
            }

            foreach (KeyValuePair<(string Target, string Table), long> count in localRouting)
            {
                _routingCounters.GetOrAdd(count.Key, _ => new TypeCounter()).Add(count.Value, 0);
            }

            foreach (KeyValuePair<PlacementReason, long> count in localReasons)
            {
                _reasons.GetOrAdd(count.Key, _ => new TypeCounter()).Add(count.Value, 0);
            }

            Interlocked.Add(ref _skippedShared, skipped);
            Interlocked.Add(ref _linesRead, lines);
            Interlocked.Add(ref _bytesRead, bytes);
        }

        private static void Increment(Dictionary<(string Target, string Type), (long Resources, long Bytes)> counts, (string Target, string Type) key, long bytes)
        {
            (long resources, long total) = counts.GetValueOrDefault(key);
            counts[key] = (resources + 1, total + bytes);
        }

        private async Task AppendRoutingAsync(
            Dictionary<(string Folder, string Name, string Extension), ArrayBufferWriter<byte>> buffers,
            Dictionary<(string Target, string Table), long> counts,
            short shard,
            string table,
            string row,
            CancellationToken cancellationToken)
        {
            string target = ShardFolder(shard);
            await AppendAsync(buffers, (FileStore.Combine(target, RoutingFolder), table, ".tsv"), Encoding.UTF8.GetBytes(row), cancellationToken);
            counts[(target, table)] = counts.GetValueOrDefault((target, table)) + 1;
        }

        private Task AppendAsync(
            Dictionary<(string Folder, string Name, string Extension), ArrayBufferWriter<byte>> buffers,
            (string Folder, string Name, string Extension) key,
            ReadOnlySpan<byte> line,
            CancellationToken cancellationToken)
        {
            if (!buffers.TryGetValue(key, out ArrayBufferWriter<byte> buffer))
            {
                buffer = new ArrayBufferWriter<byte>(FlushBytes + (64 * 1024));
                buffers.Add(key, buffer);
            }

            buffer.Write(line);
            buffer.Write("\n"u8);
            return buffer.WrittenCount >= FlushBytes ? FlushAsync(key, buffer, cancellationToken) : Task.CompletedTask;
        }

        private async Task FlushAsync((string Folder, string Name, string Extension) key, ArrayBufferWriter<byte> buffer, CancellationToken cancellationToken)
        {
            if (buffer.WrittenCount == 0)
            {
                return;
            }

            RollingFileWriter writer = _writers.GetOrAdd(key, k => new RollingFileWriter(_output, k.Folder, k.Name, _options.Tag, k.Extension, _options.MaxFileBytes));
            await writer.WriteAsync(buffer.WrittenMemory, cancellationToken);
            buffer.ResetWrittenCount();
        }

        private async Task ReportProgressAsync(Stopwatch stopwatch, long expectedBytes, CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                    double seconds = stopwatch.Elapsed.TotalSeconds;
                    long read = Interlocked.Read(ref _bytesRead);
                    _log.WriteLine($"[{stopwatch.Elapsed:hh\\:mm\\:ss}] completed files: {Interlocked.Read(ref _linesRead):N0} lines, {read / 1e9:F2}/{expectedBytes / 1e9:F2} GB input-equivalent, {read / 1e6 / seconds:F1} MB/s");
                }
            }
            catch (OperationCanceledException)
            {
                // Progress reporting stops with the run.
            }
        }

        private PartitionManifest BuildManifest(TimeSpan elapsed, int inputFiles, long inputBytes)
        {
            var targets = _counters
                .GroupBy(c => c.Key.Target)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => new TargetManifest
                    {
                        Resources = g.Sum(c => c.Value.Resources),
                        Bytes = g.Sum(c => c.Value.Bytes),
                        Types = g.OrderBy(c => c.Key.Type, StringComparer.Ordinal).ToDictionary(c => c.Key.Type, c => new TypeManifest { Resources = c.Value.Resources, Bytes = c.Value.Bytes }),
                        LocatorRows = _routingCounters.GetValueOrDefault((g.Key, LocatorTable))?.Resources ?? 0,
                        PointerRows = _routingCounters.GetValueOrDefault((g.Key, PointerTable))?.Resources ?? 0,
                    },
                    StringComparer.Ordinal);

            return new PartitionManifest
            {
                ShardCount = _options.ShardCount,
                BucketCount = PlacementHash.BucketCount,
                FirstCopy = _options.FirstCopy,
                LastCopy = _options.LastCopy,
                ReplicateReferenceTypes = _options.ReplicateReferenceTypes,
                InputFiles = inputFiles,
                InputBytes = inputBytes,
                ElapsedSeconds = Math.Round(elapsed.TotalSeconds, 1),
                SkippedSharedInCopies = _skippedShared,
                TotalResources = targets.Values.Sum(t => t.Resources),
                TotalBytes = targets.Values.Sum(t => t.Bytes),
                Reasons = _reasons.OrderBy(r => r.Key).ToDictionary(r => r.Key.ToString(), r => r.Value.Resources, StringComparer.Ordinal),
                Targets = targets,
            };
        }
    }
}
