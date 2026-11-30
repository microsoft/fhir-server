// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace Microsoft.Health.Internal.Fhir.PatientShardingSpike.Storage
{
    /// <summary>A file in a <see cref="IFileStore"/>, named relative to the store root with '/' separators.</summary>
    internal sealed record StoredFile(string Name, long Length);

    /// <summary>A flat file namespace backed by a local folder or a blob container prefix.</summary>
    internal interface IFileStore
    {
        /// <summary>Lists files whose relative name starts with <paramref name="prefix"/>.</summary>
        IAsyncEnumerable<StoredFile> ListAsync(string prefix, CancellationToken cancellationToken);

        Task<Stream> OpenReadAsync(string name, CancellationToken cancellationToken);

        Task<Stream> OpenWriteAsync(string name, CancellationToken cancellationToken);

        /// <summary>Absolute URI of a file (used to build <c>$import</c> requests).</summary>
        Uri GetUri(string name);
    }

    /// <summary>Creates stores from command-line locations.</summary>
    internal static class FileStore
    {
        /// <summary>
        /// Opens a location: <c>https://account.blob.core.windows.net/container[/prefix]</c> (Entra ID via
        /// DefaultAzureCredential), <c>azurite://container[/prefix]</c> (local storage emulator), or a local folder.
        /// </summary>
        public static IFileStore Open(string location)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(location);

            if (location.StartsWith("azurite://", StringComparison.OrdinalIgnoreCase))
            {
                (string container, string prefix) = SplitContainer(location["azurite://".Length..]);
                var service = new BlobServiceClient("UseDevelopmentStorage=true");
                return new BlobFileStore(service.GetBlobContainerClient(container), prefix);
            }

            if (location.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                var uri = new Uri(location);
                (string container, string prefix) = SplitContainer(uri.AbsolutePath.TrimStart('/'));
                var service = new BlobServiceClient(new Uri(uri.GetLeftPart(UriPartial.Authority)), new DefaultAzureCredential());
                return new BlobFileStore(service.GetBlobContainerClient(container), prefix);
            }

            return new LocalFileStore(location);
        }

        /// <summary>Joins relative store names with '/'.</summary>
        public static string Combine(params string[] parts) => string.Join('/', parts.Where(p => !string.IsNullOrEmpty(p)).Select(p => p.Trim('/')));

        private static (string Container, string Prefix) SplitContainer(string path)
        {
            int slash = path.IndexOf('/', StringComparison.Ordinal);
            return slash < 0 ? (path, string.Empty) : (path[..slash], path[(slash + 1)..].TrimEnd('/'));
        }
    }

    internal sealed class LocalFileStore : IFileStore
    {
        private readonly string _root;

        public LocalFileStore(string root)
        {
            _root = Path.GetFullPath(root);
        }

        public async IAsyncEnumerable<StoredFile> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            if (!Directory.Exists(_root))
            {
                yield break;
            }

            foreach (string path in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = Path.GetRelativePath(_root, path).Replace('\\', '/');
                if (name.StartsWith(prefix ?? string.Empty, StringComparison.Ordinal))
                {
                    yield return new StoredFile(name, new FileInfo(path).Length);
                }
            }
        }

        public Task<Stream> OpenReadAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new FileStream(Resolve(name), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan));

        public Task<Stream> OpenWriteAsync(string name, CancellationToken cancellationToken)
        {
            string path = Resolve(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            return Task.FromResult<Stream>(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous));
        }

        public Uri GetUri(string name) => new(Resolve(name));

        private string Resolve(string name) => Path.Combine(_root, name.Replace('/', Path.DirectorySeparatorChar));
    }

    internal sealed class BlobFileStore : IFileStore
    {
        private const int BufferSize = 8 * 1024 * 1024;
        private readonly BlobContainerClient _container;
        private readonly string _prefix;
        private readonly Lazy<Task> _ensureContainer;

        public BlobFileStore(BlobContainerClient container, string prefix)
        {
            _container = container;
            _prefix = prefix ?? string.Empty;
            _ensureContainer = new Lazy<Task>(() => _container.CreateIfNotExistsAsync());
        }

        public async IAsyncEnumerable<StoredFile> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            string fullPrefix = FileStore.Combine(_prefix, prefix);
            if (!string.IsNullOrEmpty(_prefix) && string.IsNullOrEmpty(prefix))
            {
                fullPrefix += "/";
            }

            await foreach (BlobItem blob in _container.GetBlobsAsync(new GetBlobsOptions { Prefix = fullPrefix }, cancellationToken))
            {
                string name = string.IsNullOrEmpty(_prefix) ? blob.Name : blob.Name[(_prefix.Length + 1)..];
                yield return new StoredFile(name, blob.Properties.ContentLength ?? 0);
            }
        }

        public async Task<Stream> OpenReadAsync(string name, CancellationToken cancellationToken) =>
            await _container.GetBlobClient(FileStore.Combine(_prefix, name)).OpenReadAsync(new BlobOpenReadOptions(allowModifications: false) { BufferSize = BufferSize }, cancellationToken);

        public async Task<Stream> OpenWriteAsync(string name, CancellationToken cancellationToken)
        {
            await _ensureContainer.Value.WaitAsync(cancellationToken);

            return await _container.GetBlockBlobClient(FileStore.Combine(_prefix, name)).OpenWriteAsync(true, new BlockBlobOpenWriteOptions { BufferSize = BufferSize }, cancellationToken);
        }

        public Uri GetUri(string name) => _container.GetBlobClient(FileStore.Combine(_prefix, name)).Uri;
    }
}
