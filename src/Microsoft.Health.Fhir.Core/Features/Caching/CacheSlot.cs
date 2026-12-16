// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Health.Fhir.Core.Extensions;

namespace Microsoft.Health.Fhir.Core.Features.Caching
{
    /// <summary>
    /// One cached value with its loader, load lock, expiry, and refresh-failure handling. Shared by
    /// <see cref="GlobalCache{T}"/> (one slot) and <see cref="PartitionCache{T}"/> (one slot per partition).
    /// </summary>
    /// <typeparam name="T">The cached value type.</typeparam>
    [SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "SemaphoreSlim needs disposal only when AvailableWaitHandle is used, which it never is here.")]
    internal sealed class CacheSlot<T>
    {
        /// <summary>
        /// In background mode, the longest a failed load waits before it is tried again (the expiry, if that is shorter).
        /// </summary>
        internal static readonly TimeSpan FailedLoadRetryDelay = TimeSpan.FromMinutes(5);

        private readonly SemaphoreSlim _loadLock = new(1, 1);
        private readonly Func<bool, CancellationToken, ValueTask<T>> _load;
        private readonly Action<Exception> _onRefreshFailed;
        private readonly TimeSpan? _expiry;
        private readonly TimeProvider _timeProvider;
        private readonly bool _refreshInBackground;
        private Entry _entry;
        private int _backgroundLoadRunning;

        /// <summary>
        /// Initializes a new instance of the <see cref="CacheSlot{T}"/> class.
        /// </summary>
        /// <param name="load">Loads the value; the first argument is whether to use asynchronous calls.</param>
        /// <param name="onRefreshFailed">Called when a refresh fails and the previous value is returned instead.</param>
        /// <param name="expiry">How long a loaded value is used, or <see langword="null"/> to keep it.</param>
        /// <param name="timeProvider">The time provider.</param>
        /// <param name="refreshInBackground">
        /// Whether reads after the first never wait for a load: an expired value is returned while one background load
        /// replaces it. A failed load keeps the current value (the type's default if nothing has loaded) and is tried again
        /// after <see cref="FailedLoadRetryDelay"/> or the expiry, whichever is shorter. Requires an expiry.
        /// </param>
        public CacheSlot(Func<bool, CancellationToken, ValueTask<T>> load, Action<Exception> onRefreshFailed, TimeSpan? expiry, TimeProvider timeProvider, bool refreshInBackground = false)
        {
            if (expiry.HasValue)
            {
                EnsureArg.IsGt(expiry.Value, TimeSpan.Zero, nameof(expiry));
            }
            else if (refreshInBackground)
            {
                throw new ArgumentException("A background refresh needs an expiry.", nameof(refreshInBackground));
            }

            _load = EnsureArg.IsNotNull(load, nameof(load));
            _onRefreshFailed = EnsureArg.IsNotNull(onRefreshFailed, nameof(onRefreshFailed));
            _expiry = expiry;
            _timeProvider = EnsureArg.IsNotNull(timeProvider, nameof(timeProvider));
            _refreshInBackground = refreshInBackground;
        }

        /// <summary>
        /// Gets the current value, or loads it with synchronous calls if it is missing or expired.
        /// </summary>
        public T GetOrUpdate()
        {
            if (TryGetCurrent(out T value))
            {
                return value;
            }

            _loadLock.Wait();
            try
            {
                return TryGetCurrent(out value)
                    ? value
                    : UpdateAsync(async: false, CancellationToken.None).EnsureCompleted();
            }
            finally
            {
                _loadLock.Release();
            }
        }

        /// <summary>
        /// Gets the current value, or loads it asynchronously if it is missing or expired.
        /// </summary>
        public ValueTask<T> GetOrUpdateAsync(CancellationToken cancellationToken) =>
            TryGetCurrent(out T value) ? new ValueTask<T>(value) : LockAndUpdateAsync(cancellationToken);

        private async ValueTask<T> LockAndUpdateAsync(CancellationToken cancellationToken)
        {
            await _loadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return TryGetCurrent(out T value)
                    ? value
                    : await UpdateAsync(async: true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _loadLock.Release();
            }
        }

        private bool TryGetCurrent(out T value)
        {
            Entry entry = Volatile.Read(ref _entry);
            if (entry != null && (!IsExpired(entry) || TryStartBackgroundLoad(entry)))
            {
                value = entry.Value;
                return true;
            }

            value = default;
            return false;
        }

        // Backdates a failed load so it expires after the retry delay rather than after the full expiry.
        private DateTimeOffset GetFailedLoadTime() =>
            _timeProvider.GetUtcNow() - (_expiry.Value > FailedLoadRetryDelay ? _expiry.Value - FailedLoadRetryDelay : TimeSpan.Zero);

        private bool IsExpired(Entry entry) => _expiry.HasValue && _timeProvider.GetUtcNow() - entry.LoadedAt >= _expiry.Value;

        // Returns whether the caller can use the expired entry: true in background mode, where at most one load runs.
        private bool TryStartBackgroundLoad(Entry current)
        {
            if (!_refreshInBackground)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _backgroundLoadRunning, 1, 0) == 0)
            {
                // A reader can pause after seeing the entry expire while another load replaces it. Loading from the replaced
                // entry could put its value back if that load failed, so only the current entry is reloaded.
                if (ReferenceEquals(Volatile.Read(ref _entry), current))
                {
                    _ = Task.Run(() => LoadInBackgroundAsync(current));
                }
                else
                {
                    Volatile.Write(ref _backgroundLoadRunning, 0);
                }
            }

            return true;
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed background load must keep the current value, not crash the process.")]
        private async Task LoadInBackgroundAsync(Entry current)
        {
            try
            {
                // Not tied to the reader that noticed the expiry, so a cancelled request doesn't discard the load.
                T value = await _load(true, CancellationToken.None).ConfigureAwait(false);
                Volatile.Write(ref _entry, new Entry(value, _timeProvider.GetUtcNow()));
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _entry, current with { LoadedAt = GetFailedLoadTime() });
                _onRefreshFailed(ex);
            }
            finally
            {
                Volatile.Write(ref _backgroundLoadRunning, 0);
            }
        }

        private async ValueTask<T> UpdateAsync(bool async, CancellationToken cancellationToken)
        {
            Entry previous = Volatile.Read(ref _entry);
            try
            {
                ValueTask<T> pending = _load(async, cancellationToken);
                if (async || pending.IsCompleted)
                {
                    T value = await pending.ConfigureAwait(false);
                    Volatile.Write(ref _entry, new Entry(value, _timeProvider.GetUtcNow()));
                    return value;
                }
            }
            catch (Exception ex) when (previous != null && !cancellationToken.IsCancellationRequested)
            {
                // Keep serving the previous value; it stays expired, so the next read tries the load again.
                _onRefreshFailed(ex);
                return previous.Value;
            }
            catch (Exception ex) when (_refreshInBackground && !cancellationToken.IsCancellationRequested)
            {
                // Nothing loaded yet: readers get the default until the next attempt, which runs in the background.
                Volatile.Write(ref _entry, new Entry(default, GetFailedLoadTime()));
                _onRefreshFailed(ex);
                return default;
            }

            // Not awaited, so the rejected load can never publish its value later, outside the lock.
            throw new InvalidOperationException("A synchronous load returned an incomplete task. Loaders must not await when async is false.");
        }

        private sealed record Entry(T Value, DateTimeOffset LoadedAt);
    }
}
