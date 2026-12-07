// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Options;

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage.Sharding
{
    /// <summary>
    /// Caches the Control DB global transaction visibility watermark for a short configurable TTL
    /// so high-rate FHIR search traffic does not query the Control DB on every request.
    /// </summary>
    public sealed class CachedGlobalTransactionVisibilityProvider : IGlobalTransactionVisibilityProvider, IDisposable
    {
        private readonly IGlobalTransactionStore _store;
        private readonly SqlServerShardingConfiguration _configuration;
        private readonly TimeProvider _timeProvider;
        private readonly SemaphoreSlim _refreshLock = new SemaphoreSlim(1, 1);

        private GlobalTransactionVisibilitySnapshot _cachedSnapshot;
        private DateTimeOffset _expiresAtUtc = DateTimeOffset.MinValue;

        /// <summary>
        /// Initializes a new instance of the <see cref="CachedGlobalTransactionVisibilityProvider"/> class.
        /// </summary>
        /// <param name="store">The Control DB global transaction store.</param>
        /// <param name="shardingConfiguration">The sharding configuration.</param>
        /// <param name="timeProvider">Optional time provider for deterministic testing.</param>
        public CachedGlobalTransactionVisibilityProvider(
            IGlobalTransactionStore store,
            IOptions<SqlServerShardingConfiguration> shardingConfiguration,
            TimeProvider timeProvider = null)
        {
            _store = EnsureArg.IsNotNull(store, nameof(store));
            _configuration = EnsureArg.IsNotNull(shardingConfiguration?.Value, nameof(shardingConfiguration));
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        /// <inheritdoc />
        public async Task<GlobalTransactionVisibilitySnapshot> GetVisibilityAsync(CancellationToken cancellationToken)
        {
            if (_configuration.StaticVisibilityBoundary.HasValue)
            {
                return new GlobalTransactionVisibilitySnapshot(_configuration.StaticVisibilityBoundary.Value);
            }

            TimeSpan ttl = TimeSpan.FromMilliseconds(_configuration.VisibilityBoundaryCacheTtlMs);
            if (ttl <= TimeSpan.Zero)
            {
                return await _store.GetVisibilityAsync(cancellationToken);
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            GlobalTransactionVisibilitySnapshot snapshot = _cachedSnapshot;
            if (snapshot != null && now < _expiresAtUtc)
            {
                return snapshot;
            }

            await _refreshLock.WaitAsync(cancellationToken);
            try
            {
                now = _timeProvider.GetUtcNow();
                if (_cachedSnapshot != null && now < _expiresAtUtc)
                {
                    return _cachedSnapshot;
                }

                GlobalTransactionVisibilitySnapshot refreshed = await _store.GetVisibilityAsync(cancellationToken);
                _cachedSnapshot = refreshed;
                _expiresAtUtc = _timeProvider.GetUtcNow() + ttl;
                return refreshed;
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _refreshLock.Dispose();
        }
    }
}
