// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Json;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

// Seeded System.Random is intentional: the shuffle must be reproducible.
#pragma warning disable CA5394

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Scaling
{
    /// <summary>Settings for <see cref="Shuffler"/>.</summary>
    internal sealed class ShuffleOptions
    {
        public int FirstCopy { get; init; }

        public int LastCopy { get; init; }

        /// <summary>Gets the number of mixed output files per copy range.</summary>
        public int Files { get; init; } = 16;

        /// <summary>Gets a value indicating whether Patients go to separate <c>late-patients-*</c> files, imported after everything that references them.</summary>
        public bool PatientsLast { get; init; }

        public int Seed { get; init; } = 2611;

        /// <summary>Gets a value indicating whether non-ASCII characters are written as JSON <c>\uXXXX</c> escapes (see <see cref="AsciiJsonEscaper"/>).</summary>
        public bool EscapeNonAscii { get; init; } = true;
    }

    /// <summary>
    /// Turns a one-file-per-type data set into customer-shaped, ungrouped input: every type interleaved at random into a few
    /// mixed files, so children routinely arrive before their Patient and nothing is pre-grouped by patient or shard.
    /// Copies are scaled exactly like <c>partition</c> (shared reference types and <c>-copy0</c> files are emitted once).
    /// </summary>
    internal sealed class Shuffler
    {
        public const string MixedPrefix = "mixed-";
        public const string LatePatientsPrefix = "late-patients-";

        private readonly IFileStore _input;
        private readonly IFileStore _output;
        private readonly ShuffleOptions _options;
        private readonly TextWriter _log;

        public Shuffler(IFileStore input, IFileStore output, ShuffleOptions options, TextWriter log)
        {
            _input = input ?? throw new ArgumentNullException(nameof(input));
            _output = output ?? throw new ArgumentNullException(nameof(output));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _log = log ?? TextWriter.Null;
            ArgumentOutOfRangeException.ThrowIfLessThan(options.Files, 1);
            ArgumentOutOfRangeException.ThrowIfNegative(options.FirstCopy);
            ArgumentOutOfRangeException.ThrowIfLessThan(options.LastCopy, options.FirstCopy);
        }

        public long Resources { get; private set; }

        public long LatePatients { get; private set; }

        /// <summary>Gets the number of lines whose non-ASCII characters were escaped.</summary>
        public long Escaped { get; private set; }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            var files = new List<StoredFile>();
            await foreach (StoredFile file in _input.ListAsync(string.Empty, cancellationToken))
            {
                if (file.Name.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase) && file.Length > 0 && !file.Name.Split('/').Any(p => p.StartsWith('_', StringComparison.Ordinal)))
                {
                    files.Add(file);
                }
            }

            files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            if (files.Count == 0)
            {
                throw new InvalidOperationException("No .ndjson input files found.");
            }

            string tag = string.Create(CultureInfo.InvariantCulture, $"c{_options.FirstCopy}-{_options.LastCopy}");
            var random = new Random(HashCode.Combine(_options.Seed, _options.FirstCopy, _options.LastCopy));
            var mixed = new Stream[_options.Files];
            var late = new Stream[_options.PatientsLast ? _options.Files : 0];
            try
            {
                for (int i = 0; i < mixed.Length; i++)
                {
                    mixed[i] = await _output.OpenWriteAsync(string.Create(CultureInfo.InvariantCulture, $"{MixedPrefix}{tag}-{i:D4}.ndjson"), cancellationToken);
                }

                for (int i = 0; i < late.Length; i++)
                {
                    late[i] = await _output.OpenWriteAsync(string.Create(CultureInfo.InvariantCulture, $"{LatePatientsPrefix}{tag}-{i:D4}.ndjson"), cancellationToken);
                }

                for (int copy = _options.FirstCopy; copy <= _options.LastCopy; copy++)
                {
                    await ShuffleCopyAsync(files, copy, random, mixed, late, cancellationToken);
                }
            }
            finally
            {
                foreach (Stream stream in mixed.Concat(late).Where(s => s != null))
                {
                    await stream.DisposeAsync();
                }
            }

            _log.WriteLine($"Shuffled {Resources:N0} resources into {mixed.Length} mixed files" + (late.Length > 0 ? $" ({LatePatients:N0} Patients             into {late.Length} late-patients files)." : ".")
                           + (_options.EscapeNonAscii ? $" {Escaped:N0} lines had non-ASCII characters escaped; every output byte is ASCII." : " Non-ASCII characters were kept."));
        }

        private async Task ShuffleCopyAsync(List<StoredFile> files, int copy, Random random, Stream[] mixed, Stream[] late, CancellationToken cancellationToken)
        {
            var sources = new List<Source>();
            try
            {
                foreach (StoredFile file in files.Where(f => copy == 0 || !IdScaler.IsCopyZeroOnlyFile(f.Name)))
                {
                    Stream stream = await _input.OpenReadAsync(file.Name, cancellationToken);
                    sources.Add(new Source(stream, file.Length));
                }

                var scaler = new IdScaler();
                var rewritten = new ArrayBufferWriter<byte>(64 * 1024);
                var escaped = new ArrayBufferWriter<byte>(64 * 1024);
                long count = 0;
                while (sources.Count > 0)
                {
                    // Pick a source with probability proportional to its remaining bytes, so every type is spread evenly.
                    long total = sources.Sum(s => Math.Max(1, s.Remaining));
                    long draw = random.NextInt64(total);
                    int index = 0;
                    for (; index < sources.Count - 1; index++)
                    {
                        draw -= Math.Max(1, sources[index].Remaining);
                        if (draw < 0)
                        {
                            break;
                        }
                    }

                    Source source = sources[index];
                    ReadOnlyMemory<byte> line = await source.Reader.ReadLineAsync(cancellationToken);
                    if (line.IsEmpty)
                    {
                        await source.Stream.DisposeAsync();
                        sources.RemoveAt(index);
                        continue;
                    }

                    source.Remaining -= line.Length + 1;
                    if (!JsonStringRewriter.TryGetTypeAndId(line.Span, out string type, out string id))
                    {
                        throw new FormatException("A line has no resourceType/id.");
                    }

                    if (copy != 0 && IdScaler.IsSharedType(type))
                    {
                        continue;
                    }

                    ReadOnlyMemory<byte> output = line;
                    if (copy != 0)
                    {
                        rewritten.ResetWrittenCount();
                        scaler.Begin(copy, id);
                        JsonStringRewriter.Rewrite(line.Span, scaler, rewritten);
                        output = rewritten.WrittenMemory;
                    }

                    if (_options.EscapeNonAscii && !AsciiJsonEscaper.IsAscii(output.Span))
                    {
                        escaped.ResetWrittenCount();
                        AsciiJsonEscaper.Escape(output.Span, escaped);
                        output = escaped.WrittenMemory;
                        Escaped++;
                    }

                    bool isLate = late.Length > 0 && string.Equals(type, "Patient", StringComparison.Ordinal);
                    Stream target = isLate ? late[random.Next(late.Length)] : mixed[random.Next(mixed.Length)];
                    await target.WriteAsync(output, cancellationToken);
                    target.WriteByte((byte)'\n');
                    Resources++;
                    LatePatients += isLate ? 1 : 0;
                    if (++count % 1_000_000 == 0)
                    {
                        _log.WriteLine($"  copy {copy}: {count:N0}");
                    }
                }
            }
            finally
            {
                foreach (Source source in sources)
                {
                    await source.Stream.DisposeAsync();
                }
            }
        }

        private sealed class Source(Stream stream, long length)
        {
            public Stream Stream { get; } = stream;

            public NdjsonLineReader Reader { get; } = new(stream);

            public long Remaining { get; set; } = length;
        }
    }
}
