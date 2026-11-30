// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Json
{
    /// <summary>
    /// Reads UTF-8 NDJSON lines from a stream without decoding them. A returned line is valid until the next read.
    /// Empty lines are skipped, and a trailing carriage return is removed.
    /// </summary>
    internal sealed class NdjsonLineReader
    {
        private readonly Stream _stream;
        private byte[] _buffer;
        private int _start;
        private int _end;
        private bool _eof;

        public NdjsonLineReader(Stream stream, int bufferSize = 4 * 1024 * 1024)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _buffer = new byte[bufferSize];
        }

        /// <summary>Reads the next non-empty line, or returns an empty memory at end of stream.</summary>
        public async ValueTask<ReadOnlyMemory<byte>> ReadLineAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                int newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                if (newline >= 0 || (_eof && _end > _start))
                {
                    int lineEnd = newline >= 0 ? newline : _end;
                    var line = new ReadOnlyMemory<byte>(_buffer, _start, lineEnd - _start);
                    _start = newline >= 0 ? newline + 1 : _end;
                    if (!line.IsEmpty && line.Span[^1] == (byte)'\r')
                    {
                        line = line[..^1];
                    }

                    if (line.IsEmpty)
                    {
                        continue;
                    }

                    return line;
                }

                if (_eof)
                {
                    return ReadOnlyMemory<byte>.Empty;
                }

                await FillAsync(cancellationToken);
            }
        }

        private async ValueTask FillAsync(CancellationToken cancellationToken)
        {
            int remaining = _end - _start;
            if (_start > 0)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, remaining);
                _start = 0;
                _end = remaining;
            }

            if (_end == _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }

            int read = await _stream.ReadAsync(_buffer.AsMemory(_end), cancellationToken);
            if (read == 0)
            {
                _eof = true;
            }

            _end += read;
        }
    }
}
