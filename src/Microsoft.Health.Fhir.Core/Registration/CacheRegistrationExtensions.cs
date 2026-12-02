// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Linq;
using EnsureThat;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Health.Fhir.Core.Features.Caching;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// Registers caches built on <see cref="GlobalCache{T}"/> and <see cref="PartitionCache{T}"/>.
    /// </summary>
    /// <remarks>
    /// Each call also adds the cache to the startup preload, which runs after all hosted services have started,
    /// so registration order doesn't matter. A required app-wide cache is instead loaded while the app starts.
    /// </remarks>
    public static class CacheRegistrationExtensions
    {
        /// <summary>
        /// Registers <typeparamref name="TCache"/> as a singleton and preloads it once at startup.
        /// </summary>
        /// <remarks>
        /// Callers inject <typeparamref name="TCache"/> itself, so the cached value type doesn't need to be unique.
        /// </remarks>
        /// <typeparam name="TCache">The cache type.</typeparam>
        /// <typeparam name="T">The cached value type.</typeparam>
        /// <param name="services">The service collection.</param>
        /// <param name="required">
        /// Whether to load the cache while the app starts, so a load failure (for example, invalid configuration) stops
        /// the app. Otherwise it is preloaded in the background after startup, and a failure is logged. Required caches load
        /// before the database schema is initialized and outside any partition, so use this only for app-wide data that
        /// doesn't need the database (for example, <c>roles.json</c>).
        /// </param>
        /// <returns>The same service collection, for chaining.</returns>
        public static IServiceCollection AddGlobalCache<TCache, T>(this IServiceCollection services, bool required = false)
            where TCache : GlobalCache<T>
        {
            EnsureArg.IsNotNull(services, nameof(services));

            if (IsRegistered<TCache>(services))
            {
                return services;
            }

            services.TryAddSingleton<TCache>();

            return services.AddPreload(new CachePreload(
                typeof(TCache),
                IsPartitioned: false,
                async (sp, cancellationToken) => await sp.GetRequiredService<TCache>().GetAsync(cancellationToken),
                IsRequired: required));
        }

        /// <summary>
        /// Registers <typeparamref name="TCache"/> as a singleton, available as itself, as <see cref="PartitionCache{T}"/>
        /// and through <see cref="ScopedCache{T}"/>, and preloads it for every partition at startup.
        /// </summary>
        /// <typeparam name="TCache">The cache type.</typeparam>
        /// <typeparam name="T">The cached value type.</typeparam>
        /// <param name="services">The service collection.</param>
        /// <returns>The same service collection, for chaining.</returns>
        public static IServiceCollection AddPartitionCache<TCache, T>(this IServiceCollection services)
            where TCache : PartitionCache<T>
        {
            EnsureArg.IsNotNull(services, nameof(services));

            // ScopedCache<T> finds its cache by value type, so each partition cache needs its own value type.
            if (IsRegistered<TCache>(services) || services.Any(descriptor => descriptor.ServiceType == typeof(PartitionCache<T>)))
            {
                return services;
            }

            services.TryAddSingleton<TCache>();
            services.AddSingleton<PartitionCache<T>>(sp => sp.GetRequiredService<TCache>());
            services.TryAddScoped(typeof(ScopedCache<>));

            return services.AddPreload(new CachePreload(
                typeof(TCache),
                IsPartitioned: true,
                async (scopedProvider, cancellationToken) => await scopedProvider.GetRequiredService<ScopedCache<T>>().GetAsync(cancellationToken)));
        }

        private static bool IsRegistered<TCache>(IServiceCollection services) =>
            services.Any(descriptor => descriptor.ImplementationInstance is CachePreload preload && preload.CacheType == typeof(TCache));

        private static IServiceCollection AddPreload(this IServiceCollection services, CachePreload preload)
        {
            services.AddSingleton(preload);
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, CacheInitializer>());
            return services;
        }
    }
}
