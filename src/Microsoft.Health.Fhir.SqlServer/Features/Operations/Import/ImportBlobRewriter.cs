// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features.Operations;
using Microsoft.Health.Fhir.Core.Features.Operations.Import;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Microsoft.Health.Fhir.SqlServer.Features.Operations.Import
{
    internal static class ImportBlobRewriter
    {
        private const int BlockSize = 8 * 1024 * 1024;

        public static async Task<ImportProcessingJobResult> RewriteAsync(IIntegrationDataStoreClient store, ImportProcessingJobDefinition definition, ILogger logger, CancellationToken cancellationToken)
        {
            var source = new Uri(definition.ResourceLocation);
            var sourceBlob = new BlobUriBuilder(source);
            if (string.IsNullOrEmpty(sourceBlob.BlobName) || definition.ResourceIdSuffixes == null || definition.ResourceIdSuffixes.Count == 0)
            {
                throw new FormatException("Rewrite requires an input blob and suffixes.");
            }

            int attempt = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var destinations = new List<Uri>();
                    foreach (int suffix in definition.ResourceIdSuffixes)
                    {
                        string directory = suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        Uri destination = await store.PrepareResourceAsync(definition.RewriteContainerName, directory + "/" + sourceBlob.BlobName, cancellationToken);
                        if (source == destination)
                        {
                            throw new InvalidOperationException("Rewrite output must not overwrite an input blob.");
                        }

                        destinations.Add(destination);
                    }

                    return await RewriteOnceAsync(store, source, destinations, definition, cancellationToken);
                }
                catch (RequestFailedException ex) when (IsTransient(ex.Status))
                {
                    logger.LogWarning(ex, "Transient blob rewrite failure; retrying.");
                }
                catch (IntegrationDataStoreException ex) when (IsTransient((int)ex.StatusCode))
                {
                    logger.LogWarning(ex, "Transient blob rewrite failure; retrying.");
                }
                catch (IOException ex)
                {
                    logger.LogWarning(ex, "Blob rewrite I/O failure; retrying.");
                }

                int maxDelayMilliseconds = Math.Min(60000, 1000 * (1 << Math.Min(attempt++, 6)));
                int delayMilliseconds = System.Security.Cryptography.RandomNumberGenerator.GetInt32(maxDelayMilliseconds / 2, maxDelayMilliseconds + 1);
                await Task.Delay(TimeSpan.FromMilliseconds(delayMilliseconds), cancellationToken);
            }
        }

        private static bool IsTransient(int status) => status == 0 || status == 408 || status == 429 || status == 500 || status == 502 || status == 503 || status == 504;

        private static async Task<ImportProcessingJobResult> RewriteOnceAsync(IIntegrationDataStoreClient store, Uri source, List<Uri> destinations, ImportProcessingJobDefinition definition, CancellationToken cancellationToken)
        {
            var properties = await store.GetPropertiesAsync(source, cancellationToken);
            using var input = await store.DownloadResourceAsync(source, 0, cancellationToken);
            using var reader = new StreamReader(input, new UTF8Encoding(false, true));
            var buffers = destinations.Select(_ => new MemoryStream()).ToList();
            var blocks = destinations.Select(_ => new List<string>()).ToList();
            var attempt = Guid.NewGuid().ToString("N");
            var result = new ImportProcessingJobResult { ProcessedBytes = (long)properties[IntegrationDataStoreClientConstants.BlobPropertyLength] };
            var baseUri = new Uri(definition.BaseUriString);

            try
            {
                string line;
                while ((line = await reader.ReadLineAsync(cancellationToken)) != null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    for (int i = 0; i < buffers.Count; i++)
                    {
                        string suffix = "-" + definition.ResourceIdSuffixes[i].ToString(System.Globalization.CultureInfo.InvariantCulture);
                        byte[] bytes = Encoding.UTF8.GetBytes(Transform(line, suffix, baseUri) + "\n");
                        await buffers[i].WriteAsync(bytes, cancellationToken);
                        result.SucceededResources++;
                        if (buffers[i].Length >= BlockSize)
                        {
                            await StageAsync(i);
                        }
                    }
                }

                for (int i = 0; i < buffers.Count; i++)
                {
                    if (buffers[i].Length > 0)
                    {
                        await StageAsync(i);
                    }
                }

                for (int i = 0; i < buffers.Count; i++)
                {
                    await store.CommitAsync(destinations[i], blocks[i].ToArray(), cancellationToken);
                }

                return result;
            }
            finally
            {
                foreach (var buffer in buffers)
                {
                    await buffer.DisposeAsync();
                }
            }

            async Task StageAsync(int index)
            {
                string blockId = Convert.ToBase64String(Encoding.ASCII.GetBytes(attempt + blocks[index].Count.ToString("D8", System.Globalization.CultureInfo.InvariantCulture)));
                buffers[index].Position = 0;
                await store.UploadBlockAsync(destinations[index], buffers[index], blockId, cancellationToken);
                blocks[index].Add(blockId);
                buffers[index].SetLength(0);
                buffers[index].Position = 0;
            }
        }

        internal static string Transform(string line, string suffix, Uri baseUri)
        {
            JObject resource = JObject.Parse(line);
            JProperty id = resource.Property("id", StringComparison.Ordinal);
            if (id?.Value.Type != JTokenType.String || string.IsNullOrEmpty(id.Value.Value<string>()))
            {
                throw new FormatException("Rewrite input resource must have a string id.");
            }

            id.Value = string.Concat(id.Value.Value<string>(), suffix);
            foreach (JObject element in resource.DescendantsAndSelf().OfType<JObject>())
            {
                JProperty reference = element.Property("reference", StringComparison.Ordinal);
                if (reference?.Value.Type == JTokenType.String)
                {
                    reference.Value = RewriteReference(reference.Value.Value<string>(), suffix, baseUri);
                }
            }

            return resource.ToString(Formatting.None);
        }

        private static string RewriteReference(string reference, string suffix, Uri baseUri)
        {
            if (Uri.TryCreate(reference, UriKind.Absolute, out Uri uri))
            {
                if (!string.Equals(uri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(uri.IdnHost, baseUri.IdnHost, StringComparison.OrdinalIgnoreCase)
                    || uri.Port != baseUri.Port)
                {
                    return reference;
                }

                string prefix = baseUri.AbsolutePath.TrimEnd('/') + "/";
                if (!uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return reference;
                }

                string relative = uri.AbsolutePath.Substring(prefix.Length);
                string rewritten = RewriteRelativeReference(relative, suffix);
                return rewritten == relative ? reference : new UriBuilder(uri) { Path = prefix + rewritten }.Uri.ToString();
            }

            return RewriteRelativeReference(reference, suffix);
        }

        private static string RewriteRelativeReference(string reference, string suffix)
        {
            if (reference.Contains('?', StringComparison.Ordinal) || reference.Contains('#', StringComparison.Ordinal))
            {
                return reference;
            }

            string[] segments = reference.Split('/');
            if ((segments.Length == 2 && !string.IsNullOrEmpty(segments[0]) && !string.IsNullOrEmpty(segments[1]))
                || (segments.Length == 4 && !string.IsNullOrEmpty(segments[0]) && !string.IsNullOrEmpty(segments[1]) && segments[2] == "_history" && !string.IsNullOrEmpty(segments[3])))
            {
                segments[1] += suffix;
                return string.Join("/", segments);
            }

            return reference;
        }
    }
}
