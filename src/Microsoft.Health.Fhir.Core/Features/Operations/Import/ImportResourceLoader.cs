// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;

namespace Microsoft.Health.Fhir.Core.Features.Operations.Import
{
    public class ImportResourceLoader : IImportResourceLoader
    {
        private const int DefaultChannelMaxCapacity = 2000;
        private const int LineReadBufferSize = 16384;
        private static readonly int DefaultParseConcurrency = Math.Clamp(Environment.ProcessorCount, 1, 4);

        private IIntegrationDataStoreClient _integrationDataStoreClient;
        private IImportResourceParser _importResourceParser;
        private IImportErrorSerializer _importErrorSerializer;
        private ILogger<ImportResourceLoader> _logger;

        public ImportResourceLoader(
            IIntegrationDataStoreClient integrationDataStoreClient,
            IImportResourceParser importResourceParser,
            IImportErrorSerializer importErrorSerializer,
            ILogger<ImportResourceLoader> logger)
        {
            _integrationDataStoreClient = EnsureArg.IsNotNull(integrationDataStoreClient, nameof(integrationDataStoreClient));
            _importResourceParser = EnsureArg.IsNotNull(importResourceParser, nameof(importResourceParser));
            _importErrorSerializer = EnsureArg.IsNotNull(importErrorSerializer, nameof(importErrorSerializer));
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        }

        public int ChannelMaxCapacity { get; set; } = DefaultChannelMaxCapacity;

        /// <summary>
        /// Maximum number of lines parsed concurrently while preserving input FIFO order.
        /// </summary>
        public int ParseConcurrency { get; set; } = DefaultParseConcurrency;

        public (Channel<ImportResource> resourceChannel, Task loadTask) LoadResources(string resourceLocation, long offset, int bytesToRead, string resourceType, ImportMode importMode, CancellationToken cancellationToken)
        {
            EnsureArg.IsNotEmptyOrWhiteSpace(resourceLocation, nameof(resourceLocation));

            var outputChannel = Channel.CreateBounded<ImportResource>(new BoundedChannelOptions(ChannelMaxCapacity)
            {
                SingleWriter = true,
                SingleReader = true,
            });

            var loadTask = Task.Run(async () => await LoadResourcesInternalAsync(outputChannel, resourceLocation, offset, bytesToRead, resourceType, importMode, cancellationToken), cancellationToken);

            return (outputChannel, loadTask);
        }

        private async Task LoadResourcesInternalAsync(Channel<ImportResource> outputChannel, string resourceLocation, long offset, int bytesToRead, string resourceType, ImportMode importMode, CancellationToken cancellationToken)
        {
            string leaseId = null;
            long currentIndex = 0;

            try
            {
                _logger.LogInformation("Start to load resource from store: {ResourceLocation}.", resourceLocation);

                // Try to acquire lease to block change on the blob.
                leaseId = await _integrationDataStoreClient.TryAcquireLeaseAsync(new Uri(resourceLocation), Guid.NewGuid().ToString("N"), cancellationToken);

                using var stream = _integrationDataStoreClient.DownloadResource(new Uri(resourceLocation), offset, cancellationToken);
                using var reader = new StreamReader(stream);

                int concurrency = Math.Min(Math.Max(1, ParseConcurrency), Math.Max(1, ChannelMaxCapacity));
                if (concurrency == 1)
                {
                    foreach (var item in ReadLines(offset, bytesToRead, reader))
                    {
                        currentIndex++;
                        await outputChannel.Writer.WriteAsync(ParseImportRawContent(resourceType, (item.Line, currentIndex, item.Length), offset, importMode), cancellationToken);
                    }
                }
                else
                {
                    var inputChannel = Channel.CreateBounded<(string Line, long Index, int Length, TaskCompletionSource<ImportResource> Completion)>(new BoundedChannelOptions(ChannelMaxCapacity)
                    {
                        SingleWriter = true,
                        SingleReader = false,
                    });
                    var pendingChannel = Channel.CreateBounded<Task<ImportResource>>(new BoundedChannelOptions(ChannelMaxCapacity)
                    {
                        SingleWriter = true,
                        SingleReader = true,
                    });

                    var workers = new Task[concurrency];
                    for (int w = 0; w < concurrency; w++)
                    {
                        workers[w] = Task.Run(
                            async () =>
                            {
                                await foreach (var work in inputChannel.Reader.ReadAllAsync(CancellationToken.None))
                                {
                                    ImportResource parsed = ParseImportRawContent(resourceType, (work.Line, work.Index, work.Length), offset, importMode);
                                    work.Completion.TrySetResult(parsed);
                                }
                            },
                            CancellationToken.None);
                    }

                    Task drainTask = Task.Run(
                        async () =>
                        {
                            await foreach (Task<ImportResource> parseTask in pendingChannel.Reader.ReadAllAsync(cancellationToken))
                            {
                                ImportResource parsed = await parseTask.WaitAsync(cancellationToken);
                                await outputChannel.Writer.WriteAsync(parsed, cancellationToken);
                            }
                        },
                        CancellationToken.None);

                    try
                    {
                        foreach (var item in ReadLines(offset, bytesToRead, reader))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            currentIndex++;
                            var completion = new TaskCompletionSource<ImportResource>(TaskCreationOptions.RunContinuationsAsynchronously);
                            await pendingChannel.Writer.WriteAsync(completion.Task, cancellationToken);
                            await inputChannel.Writer.WriteAsync((item.Line, currentIndex, item.Length, completion), cancellationToken);
                        }

                        inputChannel.Writer.TryComplete();
                        pendingChannel.Writer.TryComplete();
                        await drainTask;
                        await Task.WhenAll(workers);
                    }
                    catch
                    {
                        inputChannel.Writer.TryComplete();
                        pendingChannel.Writer.TryComplete();
                        try
                        {
                            await drainTask;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                        }

                        throw;
                    }
                }
            }
            finally
            {
                _logger.LogInformation("{CurrentIndex} lines loaded.", currentIndex);

                outputChannel.Writer.Complete();

                if (!string.IsNullOrEmpty(leaseId))
                {
                    await _integrationDataStoreClient.TryReleaseLeaseAsync(new Uri(resourceLocation), leaseId, cancellationToken);
                }

                _logger.LogInformation("Load resource from store complete.");
            }
        }

        internal static IEnumerable<(string Line, int Length)> ReadLines(long offset, long bytesToRead, StreamReader reader)
        {
            long currentBytesRead = 0;
            bool skipFirstLine = true;
            char[] buffer = ArrayPool<char>.Shared.Rent(LineReadBufferSize);
            StringBuilder lineBuilder = null;

            try
            {
                int pos = 0;
                int charsRead = 0;

                while (currentBytesRead <= bytesToRead)
                {
                    if (pos >= charsRead)
                    {
                        charsRead = reader.Read(buffer, 0, buffer.Length);
                        pos = 0;
                        if (charsRead == 0)
                        {
                            if (lineBuilder != null && lineBuilder.Length > 0)
                            {
                                string trailingLine = lineBuilder.ToString();
                                lineBuilder.Clear();
                                int trailingLength = Encoding.UTF8.GetByteCount(trailingLine);
                                currentBytesRead += trailingLength;

                                if (offset > 0 && skipFirstLine)
                                {
                                    skipFirstLine = false;
                                }
                                else if (trailingLine.Length > 0)
                                {
                                    yield return (trailingLine, trailingLength);
                                }
                            }

                            yield break;
                        }
                    }

                    int newlineOffset = buffer.AsSpan(pos, charsRead - pos).IndexOf('\n');
                    if (newlineOffset < 0)
                    {
                        lineBuilder ??= new StringBuilder();
                        lineBuilder.Append(buffer, pos, charsRead - pos);
                        pos = charsRead;
                        continue;
                    }

                    int newlineIndex = pos + newlineOffset;
                    int endOfLineLength = 1;
                    string line;

                    if (lineBuilder == null || lineBuilder.Length == 0)
                    {
                        int lineCharLength = newlineOffset;
                        if (lineCharLength > 0 && buffer[newlineIndex - 1] == '\r')
                        {
                            lineCharLength--;
                            endOfLineLength = 2;
                        }

                        line = lineCharLength == 0 ? string.Empty : new string(buffer, pos, lineCharLength);
                    }
                    else
                    {
                        if (newlineOffset > 0)
                        {
                            int segmentLength = newlineOffset;
                            if (buffer[newlineIndex - 1] == '\r')
                            {
                                segmentLength--;
                                endOfLineLength = 2;
                            }

                            if (segmentLength > 0)
                            {
                                lineBuilder.Append(buffer, pos, segmentLength);
                            }
                        }
                        else if (lineBuilder[^1] == '\r')
                        {
                            lineBuilder.Length--;
                            endOfLineLength = 2;
                        }

                        line = lineBuilder.ToString();
                        lineBuilder.Clear();
                    }

                    pos = newlineIndex + 1;

                    int length = Encoding.UTF8.GetByteCount(line) + endOfLineLength;
                    currentBytesRead += length;

                    if (offset > 0 && skipFirstLine) // skip first line but make sure that its length is counted above to avoid processing same records twice
                    {
                        skipFirstLine = false;
                        continue;
                    }

                    if (line.Length > 0) // skip empty lines
                    {
                        yield return (line, length);
                    }
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer);
            }
        }

        // This handles both \n and \r\n line ends. It does not work with single \r.
        internal static (string line, int endOfLineLength) ReadLine(StreamReader reader)
        {
            var endOfLineLength = 0;
            var line = new StringBuilder();
            var buffer = new char[1];
            while (reader.Read(buffer, 0, 1) > 0)
            {
                var currentChar = buffer[0];
                if (currentChar == '\n')
                {
                    endOfLineLength = 1;
                    break;
                }
                else if (currentChar == '\r')
                {
                    var nextChar = (char)reader.Peek();
                    if (nextChar == '\n')
                    {
                        endOfLineLength = 2;
                        reader.Read(buffer, 0, 1);
                        break;
                    }
                }

                line.Append(currentChar);
            }

            return (line.ToString(), endOfLineLength); // output line is never null
        }

        private ImportResource ParseImportRawContent(string resourceType, (string Content, long Index, int Length) rawContent, long offset, ImportMode importMode)
        {
            ImportResource importResource;
            try
            {
                importResource = _importResourceParser.Parse(rawContent.Index, offset, rawContent.Length, rawContent.Content, importMode);

                if (!string.IsNullOrEmpty(resourceType) && !resourceType.Equals(importResource.ResourceWrapper?.ResourceTypeName, StringComparison.Ordinal))
                {
                    throw new FormatException("Resource type not match.");
                }

                if (importResource.ResourceWrapper != null && importResource.ResourceWrapper.ResourceTypeName.Equals("SearchParameter", StringComparison.Ordinal))
                {
                    throw new ArgumentException("SearchParameter resources cannot be processed by import.");
                }
            }
            catch (Exception ex)
            {
                // May contains customer's data, no error logs here.
                importResource = new ImportResource(rawContent.Index, offset, _importErrorSerializer.Serialize(rawContent.Index, ex, offset));
            }

            return importResource;
        }
    }
}
