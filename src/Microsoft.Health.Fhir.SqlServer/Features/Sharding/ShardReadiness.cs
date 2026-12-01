// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Medino;
using Microsoft.Health.Abstractions.Exceptions;
using Microsoft.Health.Fhir.Core.Messages.Storage;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// Tracks sharding startup: the catalog's model is initialized, then the shard schemas, shard map and dictionaries are ready.
    /// </summary>
    public sealed class ShardReadiness : INotificationHandler<StorageInitializedNotification>
    {
        /// <summary>
        /// How long a request waits for sharding to become ready before it fails with 503.
        /// </summary>
        public static readonly TimeSpan DefaultRequestWait = TimeSpan.FromSeconds(30);

        private readonly TaskCompletionSource _catalogInitialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Gets a task that completes when the catalog's model is initialized.
        /// </summary>
        public Task CatalogInitialized => _catalogInitialized.Task;

        /// <summary>
        /// Gets a value indicating whether sharding is ready to serve requests.
        /// </summary>
        public bool IsReady => _ready.Task.IsCompletedSuccessfully;

        /// <inheritdoc />
        public Task HandleAsync(StorageInitializedNotification notification, CancellationToken cancellationToken)
        {
            _catalogInitialized.TrySetResult();
            return Task.CompletedTask;
        }

        /// <summary>
        /// Marks sharding as ready.
        /// </summary>
        public void SetReady() => _ready.TrySetResult();

        /// <summary>
        /// Waits until sharding is ready.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task.</returns>
        /// <exception cref="ServiceUnavailableException">Sharding didn't become ready in time.</exception>
        public Task EnsureReadyAsync(CancellationToken cancellationToken) => EnsureReadyAsync(DefaultRequestWait, cancellationToken);

        /// <summary>
        /// Waits until sharding is ready.
        /// </summary>
        /// <param name="timeout">The maximum wait.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task.</returns>
        /// <exception cref="ServiceUnavailableException">Sharding didn't become ready in time.</exception>
        public async Task EnsureReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (IsReady)
            {
                return;
            }

            try
            {
                await _ready.Task.WaitAsync(timeout, cancellationToken);
            }
            catch (TimeoutException ex)
            {
                throw new ServiceUnavailableException("The shard databases aren't ready yet.", ex);
            }
        }
    }
}
