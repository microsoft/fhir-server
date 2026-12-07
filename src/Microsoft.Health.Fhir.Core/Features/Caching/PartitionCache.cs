// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Core.Features.Partitions;

namespace Microsoft.Health.Fhir.Core.Features.Caching
{
    /// <summary>
    /// Holds one value of <typeparamref name="T"/> per partition, keyed by partition ID. Subclasses implement only
    /// how the value is loaded.
    /// </summary>
    /// <remarks>
    /// Callers pass the partition already resolved for the request (or from the partition manager), so loaders don't
    /// look it up again; a <see langword="null"/> partition is the unpartitioned value. Each partition loads at most once at a time;
    /// other callers wait for that load. When a refresh fails, the previous value is returned and the next read tries
    /// again. A failed first load is not cached. A cache whose load is slow can refresh in the background instead (see the
    /// constructor).
    /// </remarks>
    /// <typeparam name="T">The cached value type. Each cache uses its own type, which is also its DI key.</typeparam>
    public abstract class PartitionCache<T>
    {
        private readonly ConcurrentDictionary<string, CacheSlot<T>> _slots = new(StringComparer.Ordinal);
        private readonly ILogger _logger;
        private readonly TimeSpan? _expiry;
        private readonly TimeProvider _timeProvider;
        private readonly bool _refreshInBackground;

        /// <summary>
        /// Initializes a new instance of the <see cref="PartitionCache{T}"/> class.
        /// </summary>
        /// <param name="logger">The logger used to report failed refreshes.</param>
        /// <param name="expiry">How long a loaded value is used before it is reloaded, or <see langword="null"/> to keep it until the process ends.</param>
        /// <param name="timeProvider">The time provider; defaults to <see cref="TimeProvider.System"/>.</param>
        /// <param name="refreshInBackground">
        /// Whether reads after a partition's first never wait for a load: an expired value is returned while one
        /// background load replaces it. A failed load keeps the current value (the type's default if nothing has loaded)
        /// and is tried again after 5 minutes, or after the expiry if that is shorter. Requires an expiry.
        /// </param>
        protected PartitionCache(ILogger logger, TimeSpan? expiry = null, TimeProvider timeProvider = null, bool refreshInBackground = false)
        {
            _logger = EnsureArg.IsNotNull(logger, nameof(logger));
            if (expiry.HasValue)
            {
                EnsureArg.IsGt(expiry.Value, TimeSpan.Zero, nameof(expiry));
            }
            else if (refreshInBackground)
            {
                throw new ArgumentException("A background refresh needs an expiry.", nameof(refreshInBackground));
            }

            _expiry = expiry;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _refreshInBackground = refreshInBackground;
        }

        /// <summary>
        /// Gets the value for a partition, loading it with synchronous calls if it is missing or expired.
        /// </summary>
        /// <param name="partition">The partition, or <see langword="null"/> for the unpartitioned value.</param>
        /// <returns>The cached value.</returns>
        public T Get(IPartitionInfo partition) => GetSlot(partition).GetOrUpdate();

        /// <summary>
        /// Gets the value for a partition, loading it asynchronously if it is missing or expired.
        /// </summary>
        /// <param name="partition">The partition, or <see langword="null"/> for the unpartitioned value.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The cached value.</returns>
        public ValueTask<T> GetAsync(IPartitionInfo partition, CancellationToken cancellationToken = default) =>
            GetSlot(partition).GetOrUpdateAsync(cancellationToken);

        /// <summary>
        /// Loads the value for a partition from its source.
        /// </summary>
        /// <remarks>
        /// When <paramref name="async"/> is <see langword="false"/>, the implementation must use only synchronous
        /// calls so the returned task is already complete; <see cref="Get"/> never blocks on an incomplete task.
        /// </remarks>
        /// <param name="partition">The partition, or <see langword="null"/> for the unpartitioned value.</param>
        /// <param name="async">Whether to use asynchronous calls.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The loaded value.</returns>
        protected abstract ValueTask<T> GetRemoteDataAsync(IPartitionInfo partition, bool async, CancellationToken cancellationToken);

        private CacheSlot<T> GetSlot(IPartitionInfo partition) =>
            _slots.GetOrAdd(partition?.Id ?? string.Empty, static (_, state) => state.Cache.CreateSlot(state.Partition), (Cache: this, Partition: partition));

        private CacheSlot<T> CreateSlot(IPartitionInfo partition) =>
            new(
                (async, cancellationToken) => GetRemoteDataAsync(partition, async, cancellationToken),
                ex => LogRefreshFailed(ex, partition?.Id),
                _expiry,
                _timeProvider,
                _refreshInBackground);

        // The logger's category is the cache type, so the message doesn't repeat it.
        private void LogRefreshFailed(Exception exception, string partitionId) =>
            _logger.LogWarning(exception, "Loading partition '{PartitionId}' failed. Using the previous value until the next load.", partitionId);
    }
}
