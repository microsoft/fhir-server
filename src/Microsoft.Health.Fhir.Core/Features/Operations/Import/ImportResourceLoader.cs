// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Microsoft.Health.Fhir.Core.Features.Operations.Import
{
    public class ImportResourceLoader : IImportResourceLoader
    {
        private const int DefaultChannelMaxCapacity = 500;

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

        public (Channel<ImportResource> resourceChannel, Task loadTask) LoadResources(string resourceLocation, long offset, int bytesToRead, string resourceType, ImportMode importMode, CancellationToken cancellationToken, Func<string, string> selectResourceId = null, string resourceIdSuffix = null, Uri targetBaseUri = null)
        {
            EnsureArg.IsNotEmptyOrWhiteSpace(resourceLocation, nameof(resourceLocation));

            var outputChannel = Channel.CreateBounded<ImportResource>(ChannelMaxCapacity);

            var loadTask = Task.Run(async () => await LoadResourcesInternalAsync(outputChannel, resourceLocation, offset, bytesToRead, resourceType, importMode, selectResourceId, resourceIdSuffix, targetBaseUri, cancellationToken), cancellationToken);

            return (outputChannel, loadTask);
        }

        private async Task LoadResourcesInternalAsync(Channel<ImportResource> outputChannel, string resourceLocation, long offset, int bytesToRead, string resourceType, ImportMode importMode, Func<string, string> selectResourceId, string resourceIdSuffix, Uri targetBaseUri, CancellationToken cancellationToken)
        {
            string leaseId = null;
            long currentIndex = 0;

            try
            {
                _logger.LogInformation("Start to load resource from store: {ResourceLocation}.", resourceLocation);

                // Try to acquire lease to block change on the blob.
                leaseId = await _integrationDataStoreClient.TryAcquireLeaseAsync(new Uri(resourceLocation), Guid.NewGuid().ToString("N"), cancellationToken);

                using var stream = await _integrationDataStoreClient.DownloadResourceAsync(new Uri(resourceLocation), offset, cancellationToken);
                using var reader = new StreamReader(stream);

                foreach (var item in ReadLines(offset, bytesToRead, reader))
                {
                    currentIndex++;
                    var resource = ParseImportRawContent(resourceType, (item.Line, currentIndex, item.Length), offset, importMode, selectResourceId, resourceIdSuffix, targetBaseUri);
                    if (resource != null)
                    {
                        await outputChannel.Writer.WriteAsync(resource, cancellationToken);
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
            var skipFirstLine = true;
            while ((currentBytesRead <= bytesToRead) && !reader.EndOfStream)
            {
                var (line, endOfLineLength) = ReadLine(reader);

                var length = Encoding.UTF8.GetByteCount(line) + endOfLineLength;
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

        private ImportResource ParseImportRawContent(string resourceType, (string Content, long Index, int Length) rawContent, long offset, ImportMode importMode, Func<string, string> selectResourceId, string resourceIdSuffix, Uri targetBaseUri)
        {
            ImportResource importResource;
            try
            {
                string content = string.IsNullOrEmpty(resourceIdSuffix)
                    ? rawContent.Content
                    : AppendResourceIdSuffix(rawContent.Content, resourceIdSuffix, targetBaseUri);
                string selectedId = selectResourceId?.Invoke(content);
                if (selectResourceId != null && selectedId == null)
                {
                    return null;
                }

                importResource = _importResourceParser.Parse(rawContent.Index, offset, rawContent.Length, content, importMode);

                if (selectResourceId != null && !string.Equals(selectedId, importResource.ResourceWrapper?.ResourceId, StringComparison.Ordinal))
                {
                    throw new FormatException("Resource id does not match the id found by the string parser.");
                }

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

        private static string AppendResourceIdSuffix(string rawResource, string suffix, Uri targetBaseUri)
        {
            JObject resource = JObject.Parse(rawResource);
            JProperty idProperty = resource.Property("id", StringComparison.Ordinal);
            if (idProperty?.Value.Type == JTokenType.String)
            {
                idProperty.Value = string.Concat(idProperty.Value.Value<string>(), suffix);
            }

            foreach (JObject element in resource.DescendantsAndSelf().OfType<JObject>())
            {
                JProperty referenceProperty = element.Property("reference", StringComparison.Ordinal);
                if (referenceProperty?.Value.Type == JTokenType.String)
                {
                    referenceProperty.Value = AppendReferenceIdSuffix(referenceProperty.Value.Value<string>(), suffix, targetBaseUri);
                }
            }

            return resource.ToString(Formatting.None);
        }

        private static string AppendReferenceIdSuffix(string reference, string suffix, Uri targetBaseUri)
        {
            if (Uri.TryCreate(reference, UriKind.Absolute, out Uri referenceUri))
            {
                if (targetBaseUri == null
                    || !string.Equals(referenceUri.Scheme, targetBaseUri.Scheme, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(referenceUri.IdnHost, targetBaseUri.IdnHost, StringComparison.OrdinalIgnoreCase)
                    || referenceUri.Port != targetBaseUri.Port)
                {
                    return reference;
                }

                string basePath = targetBaseUri.AbsolutePath.TrimEnd('/');
                string pathPrefix = basePath + "/";
                if (!referenceUri.AbsolutePath.StartsWith(pathPrefix, StringComparison.Ordinal))
                {
                    return reference;
                }

                string relativeReference = referenceUri.AbsolutePath.Substring(pathPrefix.Length);
                string suffixedRelativeReference = AppendRelativeReferenceIdSuffix(relativeReference, suffix);
                if (string.Equals(relativeReference, suffixedRelativeReference, StringComparison.Ordinal))
                {
                    return reference;
                }

                var uriBuilder = new UriBuilder(referenceUri)
                {
                    Path = pathPrefix + suffixedRelativeReference,
                };
                return uriBuilder.Uri.ToString();
            }

            return AppendRelativeReferenceIdSuffix(reference, suffix);
        }

        private static string AppendRelativeReferenceIdSuffix(string reference, string suffix)
        {
            if (reference.Contains('?', StringComparison.Ordinal) || reference.Contains('#', StringComparison.Ordinal))
            {
                return reference;
            }

            string[] segments = reference.Split('/');
            if ((segments.Length == 2 && !string.IsNullOrEmpty(segments[0]) && !string.IsNullOrEmpty(segments[1]))
                || (segments.Length == 4
                    && !string.IsNullOrEmpty(segments[0])
                    && !string.IsNullOrEmpty(segments[1])
                    && string.Equals(segments[2], "_history", StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(segments[3])))
            {
                segments[1] = string.Concat(segments[1], suffix);
                return string.Join("/", segments);
            }

            return reference;
        }
    }
}
