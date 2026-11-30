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
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Json;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Synthea
{
    /// <summary>
    /// Turns Synthea bulk NDJSON output into an importable seed dataset:
    /// <list type="bullet">
    /// <item>Conditional references (<c>Practitioner?identifier=system|value</c>) become literal <c>Type/id</c> references.</item>
    /// <item>Medication, which Synthea emits once per order, is de-duplicated by its first code; references are repointed.</item>
    /// <item>Provenance is dropped (one very large resource per patient that FHIRDataSynth also excludes).</item>
    /// <item>Files are merged into one <c>{Type}.ndjson</c> per type.</item>
    /// </list>
    /// </summary>
    internal sealed class SyntheaNormalizer
    {
        private static readonly string[] IdentifierIndexedTypes = ["Organization", "Practitioner", "Location", "PractitionerRole"];
        private static readonly string[] DroppedTypes = ["Provenance"];

        private readonly IFileStore _input;
        private readonly IFileStore _output;
        private readonly TextWriter _log;
        private readonly Dictionary<string, string> _referenceMap = new(StringComparer.Ordinal);
        private readonly HashSet<string> _droppedMedicationIds = new(StringComparer.Ordinal);
        private long _unresolved;
        private long _rewritten;
        private long _transcoded;

        public SyntheaNormalizer(IFileStore input, IFileStore output, TextWriter log)
        {
            _input = input;
            _output = output;
            _log = log ?? TextWriter.Null;
        }

        /// <summary>Gets the resource type from a Synthea file name such as <c>Practitioner.1796075599137.ndjson</c>.</summary>
        public static string TypeFromFileName(string name)
        {
            string file = name[(name.LastIndexOf('/', StringComparison.Ordinal) + 1)..];
            return file[..file.IndexOf('.', StringComparison.Ordinal)];
        }

        public async Task RunAsync(int parallelism, CancellationToken cancellationToken)
        {
            var files = new List<StoredFile>();
            await foreach (StoredFile file in _input.ListAsync(string.Empty, cancellationToken))
            {
                if (file.Name.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase))
                {
                    files.Add(file);
                }
            }

            var byType = files.GroupBy(f => TypeFromFileName(f.Name), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            foreach (string type in IdentifierIndexedTypes.Where(byType.ContainsKey))
            {
                await IndexIdentifiersAsync(type, byType[type], cancellationToken);
            }

            if (byType.TryGetValue("Medication", out List<StoredFile> medicationFiles))
            {
                await IndexMedicationsAsync(medicationFiles, cancellationToken);
            }

            _log.WriteLine($"Indexed {_referenceMap.Count:N0} reference rewrites; dropping {_droppedMedicationIds.Count:N0} duplicate Medications.");

            var counts = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            await Parallel.ForEachAsync(
                byType.Where(t => !DroppedTypes.Contains(t.Key, StringComparer.Ordinal)),
                new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
                async (entry, ct) => counts[entry.Key] = await RewriteTypeAsync(entry.Key, entry.Value, ct));

            foreach (KeyValuePair<string, long> count in counts.OrderBy(c => c.Key, StringComparer.Ordinal))
            {
                _log.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {count.Key,-28} {count.Value,12:N0}"));
            }

            _log.WriteLine($"Rewrote {_rewritten:N0} references; {_unresolved:N0} conditional references could not be resolved and were left unchanged.");
            _log.WriteLine($"Re-encoded {_transcoded:N0} lines from Latin-1 to UTF-8.");
        }

        private async Task IndexIdentifiersAsync(string type, List<StoredFile> files, CancellationToken cancellationToken)
        {
            void Index(JsonElement root)
            {
                string id = root.GetProperty("id").GetString();
                if (root.TryGetProperty("identifier", out JsonElement identifiers) && identifiers.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement identifier in identifiers.EnumerateArray())
                    {
                        string system = identifier.TryGetProperty("system", out JsonElement s) ? s.GetString() : string.Empty;
                        if (identifier.TryGetProperty("value", out JsonElement v))
                        {
                            _referenceMap.TryAdd($"{type}?identifier={system}|{v.GetString()}", $"{type}/{id}");
                        }
                    }
                }
            }

            await ForEachResourceAsync(files, Index, cancellationToken);
        }

        private async Task IndexMedicationsAsync(List<StoredFile> files, CancellationToken cancellationToken)
        {
            var canonicalByCode = new Dictionary<string, string>(StringComparer.Ordinal);
            void Index(JsonElement root)
            {
                string id = root.GetProperty("id").GetString();
                string code = root.TryGetProperty("code", out JsonElement c) && c.TryGetProperty("coding", out JsonElement codings) && codings.GetArrayLength() > 0
                    ? $"{(codings[0].TryGetProperty("system", out JsonElement s) ? s.GetString() : null)}|{(codings[0].TryGetProperty("code", out JsonElement v) ? v.GetString() : null)}"
                    : null;
                if (code == null)
                {
                    return;
                }

                if (canonicalByCode.TryGetValue(code, out string canonical))
                {
                    _referenceMap[$"Medication/{id}"] = $"Medication/{canonical}";
                    _droppedMedicationIds.Add(id);
                }
                else
                {
                    canonicalByCode.Add(code, id);
                }
            }

            await ForEachResourceAsync(files, Index, cancellationToken);
        }

        private async Task ForEachResourceAsync(List<StoredFile> files, Action<JsonElement> action, CancellationToken cancellationToken)
        {
            foreach (StoredFile file in files)
            {
                await using Stream stream = await _input.OpenReadAsync(file.Name, cancellationToken);
                var reader = new NdjsonLineReader(stream);
                for (ReadOnlyMemory<byte> line = await reader.ReadLineAsync(cancellationToken); !line.IsEmpty; line = await reader.ReadLineAsync(cancellationToken))
                {
                    using JsonDocument document = JsonDocument.Parse(EnsureUtf8(line, out _));
                    action(document.RootElement);
                }
            }
        }

        /// <summary>
        /// Returns <paramref name="line"/> unchanged if it is valid UTF-8; otherwise re-encodes it from Latin-1, which is what
        /// Synthea writes when the JVM's default charset is not UTF-8. <c>$import</c> counts bytes on decoded text, so invalid
        /// UTF-8 shifts its range boundaries and silently drops the line that straddles the next boundary.
        /// </summary>
        public static ReadOnlyMemory<byte> EnsureUtf8(ReadOnlyMemory<byte> line, out bool transcoded)
        {
            transcoded = !Utf8.IsValid(line.Span);
            return transcoded ? Encoding.UTF8.GetBytes(Encoding.Latin1.GetString(line.Span)) : line;
        }

        private async Task<long> RewriteTypeAsync(string type, List<StoredFile> files, CancellationToken cancellationToken)
        {
            var rewriter = new MapRewriter(_referenceMap);
            var buffer = new ArrayBufferWriter<byte>(1 << 20);
            long written = 0;
            bool isMedication = string.Equals(type, "Medication", StringComparison.Ordinal);

            await using Stream output = await _output.OpenWriteAsync($"{type}.ndjson", cancellationToken);
            foreach (StoredFile file in files)
            {
                await using Stream stream = await _input.OpenReadAsync(file.Name, cancellationToken);
                var reader = new NdjsonLineReader(stream);
                for (ReadOnlyMemory<byte> raw = await reader.ReadLineAsync(cancellationToken); !raw.IsEmpty; raw = await reader.ReadLineAsync(cancellationToken))
                {
                    ReadOnlyMemory<byte> line = EnsureUtf8(raw, out bool transcoded);
                    if (transcoded)
                    {
                        Interlocked.Increment(ref _transcoded);
                    }

                    if (isMedication && JsonStringRewriter.TryGetTypeAndId(line.Span, out _, out string id) && _droppedMedicationIds.Contains(id))
                    {
                        continue;
                    }

                    JsonStringRewriter.Rewrite(line.Span, rewriter, buffer);
                    buffer.Write("\n"u8);
                    written++;
                    if (buffer.WrittenCount >= 1 << 20)
                    {
                        await output.WriteAsync(buffer.WrittenMemory, cancellationToken);
                        buffer.ResetWrittenCount();
                    }
                }
            }

            await output.WriteAsync(buffer.WrittenMemory, cancellationToken);
            Interlocked.Add(ref _rewritten, rewriter.Rewritten);
            Interlocked.Add(ref _unresolved, rewriter.Unresolved);
            return written;
        }

        private sealed class MapRewriter : IJsonStringRewriter
        {
            private readonly Dictionary<string, string> _map;

            public MapRewriter(Dictionary<string, string> map)
            {
                _map = map;
            }

            public long Rewritten { get; private set; }

            public long Unresolved { get; private set; }

            public bool TryRewriteRootId(string id, out string replacement)
            {
                replacement = null;
                return false;
            }

            public bool TryRewriteReference(string reference, out string replacement)
            {
                if (_map.TryGetValue(reference, out replacement))
                {
                    Rewritten++;
                    return true;
                }

                if (reference.Contains('?', StringComparison.Ordinal))
                {
                    Unresolved++;
                }

                return false;
            }

            public bool TryRewriteOther(ReadOnlySpan<byte> utf8Value, out string replacement)
            {
                replacement = null;
                return false;
            }
        }
    }
}
