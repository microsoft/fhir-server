// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using EnsureThat;
using Microsoft.Extensions.Logging;

namespace Microsoft.Health.Fhir.Azure.IntegrationDataStore
{
    public class AzureBlobSourceStream : Stream
    {
        private readonly Lazy<Stream> _stream;
        private bool _disposed;

        public AzureBlobSourceStream(Func<Task<BlobClient>> blobClientFactory, long? startOffset, ILogger logger, CancellationToken cancellationToken = default)
        {
            EnsureArg.IsNotNull(blobClientFactory, nameof(blobClientFactory));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _stream = new Lazy<Stream>(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                BlobClient client = blobClientFactory().GetAwaiter().GetResult();
                var options = new BlobOpenReadOptions(allowModifications: true) { Position = startOffset ?? 0 };
                return client.OpenRead(options, cancellationToken);
            });
        }

        public override bool CanRead => !_disposed;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

#pragma warning disable CA1065
        public override long Length => throw new NotSupportedException();
#pragma warning restore CA1065

        public override long Position
        {
            get => GetStream().Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => GetStream().Read(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => GetStream().ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => GetStream().ReadAsync(buffer, cancellationToken);

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                if (_stream.IsValueCreated)
                {
                    _stream.Value.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        private Stream GetStream()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _stream.Value;
        }
    }
}
