// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Azure.IntegrationDataStore;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.Health.Fhir.Azure.UnitTests.IntegrationDataStore
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Operations)]
    public class AzureBlobSourceStreamTests
    {
        private readonly BlobClient _blobClient = Substitute.For<BlobClient>();
        private readonly NullLogger<AzureBlobSourceStreamTests> _logger = new NullLogger<AzureBlobSourceStreamTests>();

        [Fact]
        public void GivenNullBlobClientFactory_WhenCreatingStream_ThenThrowsArgumentNullException()
        {
            // Arrange & Act & Assert
            Assert.Throws<ArgumentNullException>(() => new AzureBlobSourceStream(null, 0, _logger));
        }

        [Fact]
        public void GivenNullLogger_WhenCreatingStream_ThenThrowsArgumentNullException()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);

            // Act & Assert
            Assert.Throws<ArgumentNullException>(() => new AzureBlobSourceStream(blobClientFactory, 0, null));
        }

        [Fact]
        public void GivenValidParameters_WhenCreatingStream_ThenStreamIsCreated()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);

            // Act
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);

            // Assert
            Assert.NotNull(stream);
            Assert.True(stream.CanRead);
            Assert.False(stream.CanWrite);
            Assert.False(stream.CanSeek);
        }

        [Fact]
        public void GivenStartOffsetProvided_WhenCreatingStream_ThenPositionIsSet()
        {
            // Arrange
            long startOffset = 100;
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);

            // Act
            using var stream = new AzureBlobSourceStream(blobClientFactory, startOffset, _logger);

            // Assert
            Assert.Equal(startOffset, stream.Position);
        }

        [Fact]
        public void GivenNullStartOffset_WhenCreatingStream_ThenPositionIsZero()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);

            // Act
            using var stream = new AzureBlobSourceStream(blobClientFactory, null, _logger);

            // Assert
            Assert.Equal(0, stream.Position);
        }

        [Fact]
        public void GivenStream_WhenGettingConcurrentCount_ThenReturnsDefaultValue()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);

            // Act
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);

            // Assert
            Assert.Equal(3, stream.ConcurrentCount);
        }

        [Fact]
        public void GivenStream_WhenSettingConcurrentCount_ThenValueIsSet()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);

            // Act
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);
            stream.ConcurrentCount = 5;

            // Assert
            Assert.Equal(5, stream.ConcurrentCount);
        }

        [Fact]
        public void GivenStream_WhenGettingBlockBufferSize_ThenReturnsDefaultValue()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);

            // Act
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);

            // Assert
            Assert.Equal(8 * 1024 * 1024, stream.BlockBufferSize);
        }

        [Fact]
        public void GivenStream_WhenSettingBlockBufferSize_ThenValueIsSet()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);

            // Act
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);
            stream.BlockBufferSize = 1024;

            // Assert
            Assert.Equal(1024, stream.BlockBufferSize);
        }

        [Fact]
        public void GivenStream_WhenAccessingLength_ThenThrowsNotImplementedException()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);

            // Act & Assert
            Assert.Throws<NotImplementedException>(() => stream.Length);
        }

        [Fact]
        public void GivenStream_WhenSettingPosition_ThenThrowsNotImplementedException()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);

            // Act & Assert
            Assert.Throws<NotImplementedException>(() => stream.Position = 100);
        }

        [Fact]
        public void GivenStream_WhenCallingFlush_ThenThrowsNotImplementedException()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);

            // Act & Assert
            Assert.Throws<NotImplementedException>(() => stream.Flush());
        }

        [Fact]
        public void GivenStream_WhenCallingSeek_ThenThrowsNotImplementedException()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);

            // Act & Assert
            Assert.Throws<NotImplementedException>(() => stream.Seek(0, SeekOrigin.Begin));
        }

        [Fact]
        public void GivenStream_WhenCallingSetLength_ThenThrowsNotImplementedException()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);

            // Act & Assert
            Assert.Throws<NotImplementedException>(() => stream.SetLength(100));
        }

        [Fact]
        public void GivenStream_WhenCallingWrite_ThenThrowsNotImplementedException()
        {
            // Arrange
            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);
            byte[] buffer = new byte[10];

            // Act & Assert
            Assert.Throws<NotImplementedException>(() => stream.Write(buffer, 0, buffer.Length));
        }

        [Fact]
        public void GivenSmallBlob_WhenReadingData_ThenDataIsRead()
        {
            // Arrange
            byte[] blobData = Encoding.UTF8.GetBytes("Test content");
            SetupBlobClient(blobData);

            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);
            stream.BlockBufferSize = 100;

            byte[] buffer = new byte[blobData.Length];

            // Act
            int bytesRead = stream.Read(buffer, 0, buffer.Length);

            // Assert
            Assert.Equal(blobData.Length, bytesRead);
            Assert.Equal(blobData, buffer);
        }

        [Fact]
        public void GivenEmptyBlob_WhenReadingData_ThenReturnsZero()
        {
            // Arrange
            byte[] blobData = Array.Empty<byte>();
            SetupBlobClient(blobData);

            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);

            byte[] buffer = new byte[100];

            // Act
            int bytesRead = stream.Read(buffer, 0, buffer.Length);

            // Assert
            Assert.Equal(0, bytesRead);
        }

        [Fact]
        public void GivenBlobWithStartOffset_WhenReadingData_ThenReadsFromOffset()
        {
            // Arrange
            byte[] blobData = Encoding.UTF8.GetBytes("Test content for offset reading");
            long startOffset = 5;
            SetupBlobClient(blobData);

            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, startOffset, _logger);
            stream.BlockBufferSize = 100;

            byte[] buffer = new byte[10];

            // Act
            int bytesRead = stream.Read(buffer, 0, buffer.Length);

            // Assert
            Assert.Equal(10, bytesRead);
        }

        [Fact]
        public void GivenMultiBlockBlob_WhenReadingInSmallChunksToEof_ThenGetPropertiesAsyncCalledOnlyOnceAndNeverSync()
        {
            // Arrange
            byte[] blobData = new byte[1024];
            for (int i = 0; i < blobData.Length; i++)
            {
                blobData[i] = (byte)(i % 251);
            }

            SetupBlobClient(blobData);

            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);
            stream.BlockBufferSize = 100;
            stream.ConcurrentCount = 3;

            using var output = new MemoryStream();
            byte[] readBuffer = new byte[16];

            // Act — read in small chunks past the last ConcurrentCount * BlockBufferSize bytes and past EOF
            int bytesRead;
            while ((bytesRead = stream.Read(readBuffer, 0, readBuffer.Length)) > 0)
            {
                output.Write(readBuffer, 0, bytesRead);
            }

            // Additional read after EOF should also make zero network calls
            Assert.Equal(0, stream.Read(readBuffer, 0, readBuffer.Length));

            // Assert
            Assert.Equal(blobData, output.ToArray());
            Assert.Equal(blobData.Length, stream.Position);
            _blobClient.Received(1).GetPropertiesAsync(Arg.Any<BlobRequestConditions>(), Arg.Any<CancellationToken>());
            _blobClient.DidNotReceiveWithAnyArgs().GetProperties(default, default);
        }

        [Fact]
        public async Task GivenMultiBlockBlob_WhenReadingAsyncInSmallChunks_ThenReadsAllDataAndCallsGetPropertiesAsyncOnce()
        {
            // Arrange
            byte[] blobData = Encoding.UTF8.GetBytes(new string('A', 750) + new string('B', 250));
            SetupBlobClient(blobData);

            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);
            stream.BlockBufferSize = 128;
            stream.ConcurrentCount = 2;

            using var output = new MemoryStream();
            byte[] readBuffer = new byte[32];

            // Act
            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(readBuffer, 0, readBuffer.Length, CancellationToken.None)) > 0)
            {
                output.Write(readBuffer, 0, bytesRead);
            }

            // Assert
            Assert.Equal(blobData, output.ToArray());
            Assert.Equal(blobData.Length, stream.Position);
            await _blobClient.Received(1).GetPropertiesAsync(Arg.Any<BlobRequestConditions>(), Arg.Any<CancellationToken>());
            _blobClient.DidNotReceiveWithAnyArgs().GetProperties(default, default);
        }

        [Fact]
        public async Task GivenMultiBlockBlob_WhenReadingAsyncMemoryOverload_ThenReadsAllDataAndAdvancesPosition()
        {
            // Arrange
            byte[] blobData = Encoding.UTF8.GetBytes(new string('X', 300) + new string('Y', 200));
            SetupBlobClient(blobData);

            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);
            stream.BlockBufferSize = 128;
            stream.ConcurrentCount = 2;

            using var output = new MemoryStream();
            byte[] readBuffer = new byte[64];

            // Act
            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(readBuffer.AsMemory(8, 32), CancellationToken.None)) > 0)
            {
                output.Write(readBuffer, 8, bytesRead);
            }

            // Assert
            Assert.Equal(blobData, output.ToArray());
            Assert.Equal(blobData.Length, stream.Position);
        }

        [Fact]
        public void GivenTransientGetPropertiesFailure_WhenReadingData_ThenRefreshesClientAndRetries()
        {
            // Arrange
            byte[] blobData = Encoding.UTF8.GetBytes("Retry content");
            SetupBlobClient(blobData);

            var blobProperties = BlobsModelFactory.BlobProperties(contentLength: blobData.Length);
            var propertiesResponse = Response.FromValue(blobProperties, Substitute.For<Response>());
            int attempts = 0;
            _blobClient.GetPropertiesAsync(Arg.Any<BlobRequestConditions>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    attempts++;
                    if (attempts == 1)
                    {
                        throw new RequestFailedException(503, "Transient failure");
                    }

                    return Task.FromResult(propertiesResponse);
                });

            int factoryCalls = 0;
            Func<Task<BlobClient>> blobClientFactory = () =>
            {
                factoryCalls++;
                return Task.FromResult(_blobClient);
            };

            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);
            byte[] buffer = new byte[blobData.Length];

            // Act
            int bytesRead = stream.Read(buffer, 0, buffer.Length);

            // Assert
            Assert.Equal(blobData.Length, bytesRead);
            Assert.Equal(blobData, buffer);
            Assert.Equal(2, attempts);
            Assert.Equal(2, factoryCalls);
        }

        [Fact]
        public void GivenNonZeroDestinationOffset_WhenReadingData_ThenAdvancesPositionByBytesRead()
        {
            // Arrange
            byte[] blobData = Encoding.UTF8.GetBytes("HelloWorld");
            SetupBlobClient(blobData);

            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);
            byte[] buffer = new byte[20];

            // Act
            int bytesRead = stream.Read(buffer, 10, 5);

            // Assert
            Assert.Equal(5, bytesRead);
            Assert.Equal(5, stream.Position);
            Assert.Equal("Hello", Encoding.UTF8.GetString(buffer, 10, 5));
        }

        [Fact]
        public async Task GivenDisposedStream_WhenReadingSyncOrAsync_ThenThrowsObjectDisposedExceptionAndDisposeIsIdempotent()
        {
            // Arrange
            byte[] blobData = Encoding.UTF8.GetBytes("Disposable content");
            SetupBlobClient(blobData);

            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);
            stream.Dispose();
            stream.Dispose(); // idempotent

            byte[] buffer = new byte[10];

            // Act & Assert
            Assert.Throws<ObjectDisposedException>(() => stream.Read(buffer, 0, buffer.Length));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            {
                int bytesRead = await stream.ReadAsync(buffer.AsMemory(), CancellationToken.None);
                Assert.Equal(0, bytesRead);
            });
        }

        [Fact]
        public async Task GivenCanceledConstructorToken_WhenReading_ThenThrowsOperationCanceledException()
        {
            // Arrange
            byte[] blobData = Encoding.UTF8.GetBytes("Canceled content");
            SetupBlobClient(blobData);

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger, cts.Token);
            byte[] buffer = new byte[10];

            // Act & Assert
            Assert.Throws<OperationCanceledException>(() => stream.Read(buffer, 0, buffer.Length));
            await Assert.ThrowsAsync<OperationCanceledException>(() => stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None));
        }

        [Fact]
        public async Task GivenCanceledReadAsyncToken_WhenReadingAsync_ThenThrowsOperationCanceledException()
        {
            // Arrange
            byte[] blobData = Encoding.UTF8.GetBytes("Canceled read");
            SetupBlobClient(blobData);

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            using var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);
            byte[] buffer = new byte[10];

            // Act & Assert
            await Assert.ThrowsAsync<OperationCanceledException>(() => stream.ReadAsync(buffer, 0, buffer.Length, cts.Token));
        }

        [Fact]
        public async Task GivenInFlightPrefetchTasks_WhenDisposed_ThenCancelsPrefetchTokens()
        {
            // Arrange
            byte[] blobData = new byte[512];
            var blobProperties = BlobsModelFactory.BlobProperties(contentLength: blobData.Length);
            var propertiesResponse = Response.FromValue(blobProperties, Substitute.For<Response>());
            _blobClient.GetPropertiesAsync(Arg.Any<BlobRequestConditions>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(propertiesResponse));

            var secondBlockStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondBlockCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int downloadCalls = 0;

            _blobClient.DownloadStreamingAsync(Arg.Any<BlobDownloadOptions>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    int call = Interlocked.Increment(ref downloadCalls);
                    CancellationToken ct = callInfo.ArgAt<CancellationToken>(1);
                    if (call == 1)
                    {
                        var resultStream = new MemoryStream(new byte[100]);
                        var result = BlobsModelFactory.BlobDownloadStreamingResult(content: resultStream);
                        return Task.FromResult(Response.FromValue(result, Substitute.For<Response>()));
                    }

                    secondBlockStarted.TrySetResult();
                    return WaitForCancellationAsync(ct, secondBlockCanceled);
                });

            Func<Task<BlobClient>> blobClientFactory = () => Task.FromResult(_blobClient);
            var stream = new AzureBlobSourceStream(blobClientFactory, 0, _logger);
            stream.BlockBufferSize = 100;
            stream.ConcurrentCount = 2;

            byte[] buffer = new byte[10];
            int read = await stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);
            Assert.Equal(10, read);

            await secondBlockStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Act
            stream.Dispose();

            // Assert
            await secondBlockCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private static async Task<Response<BlobDownloadStreamingResult>> WaitForCancellationAsync(CancellationToken ct, TaskCompletionSource canceledSignal)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                canceledSignal.TrySetResult();
                throw;
            }

            throw new InvalidOperationException("Expected cancellation.");
        }

        private void SetupBlobClient(byte[] blobData)
        {
            var blobProperties = BlobsModelFactory.BlobProperties(contentLength: blobData.Length);
            var propertiesResponse = Response.FromValue(blobProperties, Substitute.For<Response>());
            _blobClient.GetPropertiesAsync(Arg.Any<BlobRequestConditions>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(propertiesResponse));

            _blobClient.DownloadStreamingAsync(Arg.Any<BlobDownloadOptions>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var options = callInfo.ArgAt<BlobDownloadOptions>(0);
                    long offset = options?.Range.Offset ?? 0;
                    long? length = options?.Range.Length;

                    var dataToReturn = new byte[length ?? (blobData.Length - offset)];
                    Array.Copy(blobData, offset, dataToReturn, 0, dataToReturn.Length);

                    var resultStream = new MemoryStream(dataToReturn);
                    var result = BlobsModelFactory.BlobDownloadStreamingResult(content: resultStream);
                    return Task.FromResult(Response.FromValue(result, Substitute.For<Response>()));
                });
        }
    }
}
