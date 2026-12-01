// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Partitioning
{
    /// <summary>
    /// Thread-safe append-only writer that rolls to a new file once the current one exceeds a size limit.
    /// Files are named <c>{folder}/{name}-{tag}-{seq:D4}{extension}</c>.
    /// </summary>
    internal sealed class RollingFileWriter : IAsyncDisposable
    {
        private readonly IFileStore _store;
        private readonly string _folder;
        private readonly string _name;
        private readonly string _tag;
        private readonly string _extension;
        private readonly long _maxBytes;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private Stream _current;
        private long _currentBytes;
        private int _sequence;

        public RollingFileWriter(IFileStore store, string folder, string name, string tag, string extension, long maxBytes)
        {
            _store = store;
            _folder = folder;
            _name = name;
            _tag = tag;
            _extension = extension;
            _maxBytes = maxBytes;
        }

        /// <summary>Gets the number of files started.</summary>
        public int FileCount => _sequence;

        /// <summary>Appends complete lines (the batch must end with a newline).</summary>
        public async Task WriteAsync(ReadOnlyMemory<byte> lines, CancellationToken cancellationToken)
        {
            await _lock.WaitAsync(cancellationToken);
            try
            {
                if (_current == null || _currentBytes >= _maxBytes)
                {
                    await CloseCurrentAsync();
                    _sequence++;
                    string file = FileStore.Combine(_folder, string.Create(CultureInfo.InvariantCulture, $"{_name}-{_tag}-{_sequence:D4}{_extension}"));
                    _current = await _store.OpenWriteAsync(file, cancellationToken);
                    _currentBytes = 0;
                }

                await _current.WriteAsync(lines, cancellationToken);
                _currentBytes += lines.Length;
            }
            finally
            {
                _lock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await CloseCurrentAsync();
            _lock.Dispose();
        }

        private async Task CloseCurrentAsync()
        {
            if (_current != null)
            {
                await _current.FlushAsync();
                await _current.DisposeAsync();
                _current = null;
            }
        }
    }
}
