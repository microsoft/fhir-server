// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
        private readonly IAppLevelTransactionSweeper _sweeper;
        private readonly ILogger<CachedGlobalTransactionVisibilityProvider> _logger;
        private readonly SemaphoreSlim _refreshLock = new SemaphoreSlim(1, 1);

        private GlobalTransactionVisibilitySnapshot _cachedSnapshot;
        private DateTimeOffset _expiresAtUtc = DateTimeOffset.MinValue;
        private int _sweepInProgress;

        /// <summary>
        /// Initializes a new instance of the <see cref="CachedGlobalTransactionVisibilityProvider"/> class.
        /// </summary>
        /// <param name="store">The Control DB global transaction store.</param>
        /// <param name="shardingConfiguration">The sharding configuration.</param>
        /// <param name="timeProvider">Optional time provider for deterministic testing.</param>
        /// <param name="sweeper">Optional sweeper invoked best-effort in the background on cache refresh when AppLevelTx is active.</param>
        /// <param name="logger">Optional logger.</param>
        public CachedGlobalTransactionVisibilityProvider(
            IGlobalTransactionStore store,
            IOptions<SqlServerShardingConfiguration> shardingConfiguration,
            TimeProvider timeProvider = null,
            IAppLevelTransactionSweeper sweeper = null,
            ILogger<CachedGlobalTransactionVisibilityProvider> logger = null)
        {
            _store = EnsureArg.IsNotNull(store, nameof(store));
            _configuration = EnsureArg.IsNotNull(shardingConfiguration?.Value, nameof(shardingConfiguration));
            _timeProvider = timeProvider ?? TimeProvider.System;
            _sweeper = sweeper;
            _logger = logger ?? NullLogger<CachedGlobalTransactionVisibilityProvider>.Instance;
        }

        /// <inheritdoc />
        public async Task<GlobalTransactionVisibilitySnapshot> GetVisibilityAsync(CancellationToken cancellationToken)
        {
            if (_configuration.StaticVisibilityBoundary.HasValue)
            {
                return new GlobalTransactionVisibilitySnapshot(_configuration.StaticVisibilityBoundary.Value);
            }

            if (!_configuration.IsAppLevelTxActive)
            {
                throw new InvalidOperationException(
                    "EnableAppLevelTxSearchRewrite is enabled without AppLevelTx sharding active, and SqlServer:Sharding:StaticVisibilityBoundary is not configured. " +
                    "Set StaticVisibilityBoundary (e.g. 9223372036854775807) for single-shard search plan A/B testing without a patched Control DB, " +
                    "or enable SqlServer:Sharding:Enabled=true with TransactionMode=AppLevelTx to query the Control DB visibility watermark.");
            }

            TimeSpan ttl = TimeSpan.FromMilliseconds(_configuration.VisibilityBoundaryCacheTtlMs);
            if (ttl <= TimeSpan.Zero)
            {
                GlobalTransactionVisibilitySnapshot uncached = await _store.GetVisibilityAsync(cancellationToken);
                TriggerBackgroundSweepIfIdle();
                return uncached;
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
                TriggerBackgroundSweepIfIdle();
                return refreshed;
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        private void TriggerBackgroundSweepIfIdle()
        {
            if (_sweeper == null || !_configuration.IsAppLevelTxActive)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _sweepInProgress, 1, 0) != 0)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await _sweeper.SweepUnfinalizedTransactionsAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Background AppLevelTx unfinalized-transaction sweep failed.");
                }
                finally
                {
                    Volatile.Write(ref _sweepInProgress, 0);
                }
            });
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _refreshLock.Dispose();
        }
    }
}
