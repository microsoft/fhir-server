// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.IO;
using Polly;

namespace Microsoft.Health.Fhir.Azure.IntegrationDataStore
{
    public class AzureBlobSourceStream : Stream
    {
        private const int BlobSizeThresholdWarningInBytes = 1000000; // 1MB threshold.
        private const int DefaultConcurrentCount = 3;
        public const int DefaultBlockBufferSize = 8 * 1024 * 1024;

        private readonly Func<Task<BlobClient>> _blobClientFactory;
        private readonly ILogger _logger;
        private readonly RecyclableMemoryStreamManager _recyclableMemoryStreamManager;
        private readonly CancellationToken _cancellationToken;
        private readonly Queue<Task<Stream>> _downloadTasks = new Queue<Task<Stream>>();

        private long _startOffset;
        private long _position;
        private BlobClient _blobClient;
        private long? _totalLength;

        public AzureBlobSourceStream(Func<Task<BlobClient>> blobClientFactory, long? startOffset, ILogger logger)
            : this(blobClientFactory, startOffset, logger, CancellationToken.None)
        {
        }

        public AzureBlobSourceStream(Func<Task<BlobClient>> blobClientFactory, long? startOffset, ILogger logger, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(blobClientFactory, nameof(blobClientFactory));
            EnsureArg.IsNotNull(logger, nameof(logger));

            _blobClientFactory = blobClientFactory;
            _startOffset = startOffset ?? 0;
            _position = _startOffset;
            _logger = logger;
            _cancellationToken = cancellationToken;

            _recyclableMemoryStreamManager = new RecyclableMemoryStreamManager();
        }

        public int ConcurrentCount
        {
            get;
            set;
        }

        = DefaultConcurrentCount;

        public int BlockBufferSize
        {
            get;
            set;
        }

        = DefaultBlockBufferSize;

        public override bool CanRead => true;

        public override long Position
        {
            get
            {
                return _position;
            }

            set => throw new NotImplementedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _cancellationToken.ThrowIfCancellationRequested();

            if (_blobClient == null || !_totalLength.HasValue)
            {
                InitializeBlobClientAsync(_cancellationToken).GetAwaiter().GetResult();
            }

            int totalBytesRead = 0;

            while (count > 0)
            {
                TryStartNewDownloadTask();

                if (_downloadTasks.Count > 0)
                {
                    Task<Stream> downloadTask = _downloadTasks.Peek();
                    Stream contentStream = downloadTask.GetAwaiter().GetResult();
                    int bytesRead = contentStream.Read(buffer, offset, count);
                    if (bytesRead == 0)
                    {
                        contentStream.Dispose();
                        _ = _downloadTasks.Dequeue();
                        continue;
                    }

                    totalBytesRead += bytesRead;
                    offset += bytesRead;
                    count -= bytesRead;
                }
                else
                {
                    break;
                }
            }

            _position += totalBytesRead;
            return totalBytesRead;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using CancellationTokenSource linkedCts = cancellationToken.CanBeCanceled && _cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken, cancellationToken)
                : null;
            CancellationToken effectiveToken = linkedCts?.Token ?? (cancellationToken.CanBeCanceled ? cancellationToken : _cancellationToken);
            effectiveToken.ThrowIfCancellationRequested();

            if (_blobClient == null || !_totalLength.HasValue)
            {
                await InitializeBlobClientAsync(effectiveToken).ConfigureAwait(false);
            }

            int totalBytesRead = 0;

            while (!buffer.IsEmpty)
            {
                TryStartNewDownloadTask();

                if (_downloadTasks.Count > 0)
                {
                    Task<Stream> downloadTask = _downloadTasks.Peek();
                    Stream contentStream = await downloadTask.WaitAsync(effectiveToken).ConfigureAwait(false);
                    int bytesRead = await contentStream.ReadAsync(buffer, effectiveToken).ConfigureAwait(false);
                    if (bytesRead == 0)
                    {
                        await contentStream.DisposeAsync().ConfigureAwait(false);
                        _ = _downloadTasks.Dequeue();
                        continue;
                    }

                    totalBytesRead += bytesRead;
                    buffer = buffer.Slice(bytesRead);
                }
                else
                {
                    break;
                }
            }

            _position += totalBytesRead;
            return totalBytesRead;
        }

        private int TryStartNewDownloadTask()
        {
            int newTasksStarted = 0;
            while (_downloadTasks.Count < ConcurrentCount && _startOffset < _totalLength)
            {
                (long position, long? length) nextRange = NextRange();

                // the range is empty => all data downloaded.
                if ((nextRange.length ?? 0) == 0)
                {
                    break;
                }

                _downloadTasks.Enqueue(DownloadBlobAsync(nextRange.position, nextRange.length ?? 0));
                newTasksStarted++;
            }

            return newTasksStarted;
        }

        private async Task<Stream> DownloadBlobAsync(long offset, long length)
        {
            return await Policy.Handle<RequestFailedException>()
                    .WaitAndRetryAsync(
                        retryCount: 3,
                        sleepDurationProvider: (retryCount) => TimeSpan.FromSeconds(5 * (retryCount - 1)),
                        onRetryAsync: async (exception, retryCount) =>
                        {
                            _logger.LogWarning(exception, "Error while download blobs.");

                            await RefreshBlobClientAsync().ConfigureAwait(false);
                        })
                    .ExecuteAsync(() => DownloadDataFunc(offset, length)).ConfigureAwait(false);
        }

        private (long offset, long? length) NextRange()
        {
            long totalLength = _totalLength.Value;
            long? length = null;
            long nextPosition = _startOffset;
            if (totalLength > _startOffset)
            {
                length = Math.Min(totalLength - _startOffset, BlockBufferSize);
            }

            _startOffset += length ?? 0;
            return (nextPosition, length);
        }

        private async Task InitializeBlobClientAsync(CancellationToken cancellationToken)
        {
            if (_blobClient == null)
            {
                _blobClient = await _blobClientFactory().ConfigureAwait(false);
            }

            if (!_totalLength.HasValue)
            {
                _totalLength = await GetBlobLengthAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<long> GetBlobLengthAsync(CancellationToken cancellationToken)
        {
            return await Policy.Handle<RequestFailedException>()
                    .WaitAndRetryAsync(
                        retryCount: 3,
                        sleepDurationProvider: (retryCount) => TimeSpan.FromSeconds(5 * (retryCount - 1)),
                        onRetryAsync: async (exception, retryCount) =>
                        {
                            _logger.LogWarning(exception, "Error while getting blob properties.");

                            await RefreshBlobClientAsync().ConfigureAwait(false);
                        })
                    .ExecuteAsync(async () =>
                    {
                        Response<BlobProperties> response = await _blobClient.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                        return response.Value.ContentLength;
                    }).ConfigureAwait(false);
        }

        private async Task RefreshBlobClientAsync()
        {
            _blobClient = await _blobClientFactory().ConfigureAwait(false);
        }

        private async Task<Stream> DownloadDataFunc(long offset, long length)
        {
            // Stream is returned to the method caller, unable to dispose it under the current scope.
            var stream = new RecyclableMemoryStream(_recyclableMemoryStreamManager, tag: nameof(AzureBlobSourceStream));
            var options = new BlobDownloadOptions { Range = new HttpRange(offset, length) };

            var response = await _blobClient.DownloadStreamingAsync(options, _cancellationToken).ConfigureAwait(false);
            await response.Value.Content.CopyToAsync(stream, _cancellationToken).ConfigureAwait(false);
            response.Value.Dispose();

            stream.Position = 0;

            if (stream.Length >= BlobSizeThresholdWarningInBytes)
            {
                _logger.LogInformation(
                    "{Origin} - MemoryWatch - Heavy blob downloaded. Blob size: {BlobSize}. Current memory in use: {MemoryInUse}.",
                    nameof(AzureBlobSourceStream),
                    stream.Length,
                    GC.GetTotalMemory(forceFullCollection: false));
            }

            return stream;
        }

#pragma warning disable SA1201 // Elements should appear in the correct order
        public override bool CanSeek => false;
#pragma warning restore SA1201 // Elements should appear in the correct order

        public override bool CanWrite => false;

#pragma warning disable CA1065 // Do not raise exceptions in unexpected locations
        public override long Length => throw new NotImplementedException();
#pragma warning restore CA1065 // Do not raise exceptions in unexpected locations

        public override void Flush()
        {
            throw new NotImplementedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotImplementedException();
        }

        public override void SetLength(long value)
        {
            throw new NotImplementedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotImplementedException();
        }
    }
}
