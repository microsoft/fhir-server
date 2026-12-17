// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Microsoft.Health.Fhir.Azure.UnitTests.ExportDestinationClient
{
    /// <summary>
    /// In-memory fake of the Azure Blob Storage REST operations used by export: create container, put blob, stage block,
    /// commit block list, and get blob properties. Like the real service, it enforces If-Match on commits, replaces the
    /// blob content on every commit, and changes the blob ETag on every write, so tests can simulate storage faults.
    /// </summary>
    internal sealed class FakeBlobStorageHandler : HttpMessageHandler
    {
        private const string ContainerPath = "/export/";

        private readonly object _sync = new object();
        private readonly Dictionary<string, byte[]> _uncommittedBlocks = new Dictionary<string, byte[]>();
        private readonly Dictionary<string, BlobState> _blobs = new Dictionary<string, BlobState>();
        private int _etagCounter;

        /// <summary>
        /// Gets the 1-based numbers of commit requests that storage applies but answers with 500 OperationTimedOut,
        /// as if the response was lost while the account was throttling. The SDK then retries the commit.
        /// </summary>
        public ISet<int> CommitsWithLostResponse { get; } = new HashSet<int>();

        /// <summary>
        /// Gets or sets a status code with which storage rejects every commit without applying it.
        /// </summary>
        public HttpStatusCode? RejectCommitsWith { get; set; }

        /// <summary>
        /// Gets or sets a status code with which storage fails every get blob properties request.
        /// </summary>
        public HttpStatusCode? FailGetPropertiesWith { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether every get blob properties request fails at the transport level, as if
        /// the connection failed. The SDK then exhausts its retries and throws an <see cref="AggregateException"/>.
        /// </summary>
        public bool FailGetPropertiesTransport { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether every request fails DNS resolution, as if the storage account does not exist.
        /// </summary>
        public bool FailNameResolution { get; set; }

        /// <summary>
        /// Gets the If-Match header of every commit request, in order, or null when a request had none.
        /// </summary>
        public List<string> CommitIfMatchHeaders { get; } = new List<string>();

        /// <summary>
        /// Gets the status code returned for every commit request, in order.
        /// </summary>
        public List<HttpStatusCode> CommitResponseStatuses { get; } = new List<HttpStatusCode>();

        /// <summary>
        /// Gets the number of get blob properties requests.
        /// </summary>
        public int GetPropertiesRequestCount { get; private set; }

        /// <summary>
        /// Gets the number of stage block requests.
        /// </summary>
        public int StagedBlockCount { get; private set; }

        /// <summary>
        /// Gets the committed content of a blob, or null when the blob doesn't exist.
        /// </summary>
        /// <param name="blobName">The blob name within the container.</param>
        /// <returns>The blob content as UTF-8 text.</returns>
        public string GetBlobContent(string blobName)
        {
            lock (_sync)
            {
                return _blobs.TryGetValue(ContainerPath + blobName, out BlobState blob) ? Encoding.UTF8.GetString(blob.Content) : null;
            }
        }

        /// <summary>
        /// Replaces the content of a blob, as another writer would, which changes its ETag.
        /// </summary>
        /// <param name="blobName">The blob name within the container.</param>
        /// <param name="content">The new content.</param>
        public void OverwriteBlob(string blobName, string content)
        {
            lock (_sync)
            {
                _blobs[ContainerPath + blobName] = new BlobState(Encoding.UTF8.GetBytes(content), NextETag());
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (FailNameResolution)
            {
                throw new HttpRequestException(HttpRequestError.NameResolutionError, "Name or service not known (fakeaccount.blob.core.windows.net:443)");
            }

            return Task.FromResult(Send(request, cancellationToken));
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = request.Content is null ? Array.Empty<byte>() : request.Content.ReadAsByteArrayAsync(cancellationToken).GetAwaiter().GetResult();
            Dictionary<string, string> query = ParseQuery(request.RequestUri.Query);
            string path = request.RequestUri.AbsolutePath;

            lock (_sync)
            {
                if (request.Method == HttpMethod.Head)
                {
                    return GetProperties(path);
                }

                if (request.Method != HttpMethod.Put)
                {
                    return CreateError(HttpStatusCode.NotImplemented, "NotImplemented");
                }

                if (query.TryGetValue("restype", out string restype) && restype == "container")
                {
                    return CreateSuccess(HttpStatusCode.Created, NextETag());
                }

                query.TryGetValue("comp", out string comp);
                switch (comp)
                {
                    case "block":
                        StagedBlockCount++;
                        _uncommittedBlocks[path + "|" + query["blockid"]] = body;
                        return CreateSuccess(HttpStatusCode.Created, etag: null);

                    case "blocklist":
                        HttpResponseMessage commitResponse = CommitBlockList(request, path, body);
                        CommitResponseStatuses.Add(commitResponse.StatusCode);
                        return commitResponse;

                    case null:
                        string etag = NextETag();
                        _blobs[path] = new BlobState(body, etag);
                        return CreateSuccess(HttpStatusCode.Created, etag);

                    default:
                        return CreateError(HttpStatusCode.NotImplemented, "NotImplemented");
                }
            }
        }

        private HttpResponseMessage CommitBlockList(HttpRequestMessage request, string path, byte[] body)
        {
            string ifMatch = request.Headers.IfMatch.Count == 0 ? null : request.Headers.IfMatch.First().Tag;
            CommitIfMatchHeaders.Add(ifMatch);
            int commitNumber = CommitIfMatchHeaders.Count;

            if (RejectCommitsWith is HttpStatusCode rejectStatus)
            {
                return CreateError(rejectStatus, rejectStatus == HttpStatusCode.PreconditionFailed ? "ConditionNotMet" : "AuthorizationFailure");
            }

            if (ifMatch is not null && (!_blobs.TryGetValue(path, out BlobState current) || current.ETag != ifMatch))
            {
                return CreateError(HttpStatusCode.PreconditionFailed, "ConditionNotMet");
            }

            using var bodyStream = new MemoryStream(body);
            List<string> blockIds = XDocument.Load(bodyStream).Root.Elements().Select(e => e.Value).ToList();
            var content = new List<byte>();
            foreach (string blockId in blockIds)
            {
                if (!_uncommittedBlocks.TryGetValue(path + "|" + blockId, out byte[] block))
                {
                    return CreateError(HttpStatusCode.BadRequest, "InvalidBlockList");
                }

                content.AddRange(block);
            }

            // A commit replaces the blob content with the listed blocks; it never appends.
            string etag = NextETag();
            _blobs[path] = new BlobState(content.ToArray(), etag);

            if (CommitsWithLostResponse.Contains(commitNumber))
            {
                return CreateError(HttpStatusCode.InternalServerError, "OperationTimedOut");
            }

            return CreateSuccess(HttpStatusCode.Created, etag);
        }

        private HttpResponseMessage GetProperties(string path)
        {
            GetPropertiesRequestCount++;

            if (FailGetPropertiesTransport)
            {
                throw new HttpRequestException("Simulated transport failure.");
            }

            if (FailGetPropertiesWith is HttpStatusCode failStatus)
            {
                return CreateError(failStatus, "ServerBusy");
            }

            if (!_blobs.TryGetValue(path, out BlobState blob))
            {
                return CreateError(HttpStatusCode.NotFound, "BlobNotFound");
            }

            HttpResponseMessage response = CreateSuccess(HttpStatusCode.OK, blob.ETag);
            response.Content.Headers.ContentLength = blob.Content.Length;
            response.Headers.TryAddWithoutValidation("x-ms-blob-type", "BlockBlob");
            return response;
        }

        private string NextETag()
        {
            return string.Format(CultureInfo.InvariantCulture, "\"0x{0:X16}\"", ++_etagCounter);
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            return query.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('=', 2))
                .ToDictionary(kv => kv[0], kv => kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty);
        }

        private static HttpResponseMessage CreateSuccess(HttpStatusCode statusCode, string etag)
        {
            var response = new HttpResponseMessage(statusCode) { Content = new ByteArrayContent(Array.Empty<byte>()) };
            if (etag is not null)
            {
                response.Headers.TryAddWithoutValidation("ETag", etag);
            }

            response.Content.Headers.TryAddWithoutValidation("Last-Modified", DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture));
            response.Headers.TryAddWithoutValidation("x-ms-request-server-encrypted", "true");
            return response;
        }

        private static HttpResponseMessage CreateError(HttpStatusCode statusCode, string errorCode)
        {
            string xml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><Error><Code>{errorCode}</Code><Message>Simulated {errorCode}.</Message></Error>";
            var response = new HttpResponseMessage(statusCode) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };
            response.Headers.TryAddWithoutValidation("x-ms-error-code", errorCode);
            return response;
        }

        private sealed record BlobState(byte[] Content, string ETag);
    }
}
