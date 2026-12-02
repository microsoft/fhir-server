// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Health.Fhir.Core.Features.Caching
{
    /// <summary>
    /// A cache that <see cref="CacheInitializer"/> loads at startup.
    /// </summary>
    /// <param name="CacheType">The cache class, used to avoid registering it twice and as its name in logs.</param>
    /// <param name="IsPartitioned">
    /// Whether the cache is loaded once per partition, through <see cref="ScopedCache{T}"/> in a scope whose request
    /// context holds that partition, rather than once per app through <see cref="GlobalCache{T}"/>.
    /// </param>
    /// <param name="LoadAsync">Loads the cache from the given service provider.</param>
    /// <param name="IsRequired">
    /// Whether the cache is loaded during startup, so a failure stops the app, instead of in the background after startup.
    /// Required caches load before schema initialization and outside any partition, so only app-wide caches that don't
    /// need the database can be required.
    /// </param>
    internal sealed record CachePreload(Type CacheType, bool IsPartitioned, Func<IServiceProvider, CancellationToken, Task> LoadAsync, bool IsRequired = false)
    {
        public string Name => CacheType.Name;
    }
}
